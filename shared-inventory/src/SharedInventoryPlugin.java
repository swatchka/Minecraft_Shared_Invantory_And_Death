package sharedinv;

import java.io.File;
import java.io.IOException;
import java.util.*;
import io.papermc.paper.datacomponent.DataComponentTypes;
import net.kyori.adventure.text.Component;
import net.kyori.adventure.text.format.NamedTextColor;
import org.bukkit.*;
import org.bukkit.block.ShulkerBox;
import org.bukkit.command.*;
import org.bukkit.configuration.file.YamlConfiguration;
import org.bukkit.entity.Player;
import org.bukkit.event.*;
import org.bukkit.event.block.BlockDamageEvent;
import org.bukkit.event.entity.EntityPickupItemEvent;
import org.bukkit.event.entity.PlayerDeathEvent;
import org.bukkit.event.inventory.*;
import org.bukkit.event.player.*;
import org.bukkit.inventory.CraftingInventory;
import org.bukkit.inventory.Inventory;
import org.bukkit.inventory.ItemStack;
import org.bukkit.inventory.PlayerInventory;
import org.bukkit.inventory.meta.BlockStateMeta;
import org.bukkit.inventory.meta.BundleMeta;
import org.bukkit.inventory.meta.Damageable;
import org.bukkit.inventory.meta.ItemMeta;
import org.bukkit.persistence.PersistentDataContainer;
import org.bukkit.persistence.PersistentDataType;
import org.bukkit.plugin.java.JavaPlugin;

public final class SharedInventoryPlugin extends JavaPlugin implements Listener, TabCompleter {
    private static final int INVENTORY_SIZE = 41; // 0..35 storage, 36..39 armor, 40 offhand
    private static final EnumSet<InventoryType> PURE_STORAGE_TYPES = EnumSet.of(
        InventoryType.CHEST,
        InventoryType.BARREL,
        InventoryType.SHULKER_BOX,
        InventoryType.ENDER_CHEST,
        InventoryType.DISPENSER,
        InventoryType.DROPPER
    );

    private NamespacedKey itemUidKey;
    private boolean enabled;
    private boolean initialized;
    private boolean dirty;
    private ItemStack[] sharedContents = new ItemStack[INVENTORY_SIZE];
    private final Map<UUID, ItemStack[]> lastKnownByPlayer = new HashMap<>();
    private final Set<UUID> mergedPlayers = new HashSet<>();
    private final Set<UUID> pendingJoin = new HashSet<>();

    // Transaction / concurrency guards
    private long serverTick = 0L;
    private long lastGuiActionTick = -10L;
    private UUID lastGuiActor = null;
    private long lastExternalGainTick = -10L;
    private long lastHopperTick = -10L;

    // Track active mining/swinging per player so held-tool durability sync never resets block-breaking progress
    private static final long MINING_DEFER_TICKS = 15L; // 0.75s after last arm swing / block hit
    private final Map<UUID, Long> lastMiningActivityTick = new HashMap<>();
    private final Set<UUID> hasDeferredDurabilitySync = new HashSet<>();

    private File dataFile;

    @Override
    public void onEnable() {
        itemUidKey = new NamespacedKey(this, "item_uid");

        if (!getConfig().contains("enabled")) {
            getConfig().set("enabled", true);
            saveConfig();
        }
        enabled = getConfig().getBoolean("enabled", true);

        World mainWorld = Bukkit.getWorlds().isEmpty() ? null : Bukkit.getWorlds().get(0);
        dataFile = mainWorld != null
            ? new File(mainWorld.getWorldFolder(), "shared-inventory.yml")
            : new File(getDataFolder(), "shared-inventory.yml");
        loadSharedData();

        getServer().getPluginManager().registerEvents(this, this);
        PluginCommand cmd = getCommand("sharedinv");
        if (cmd != null) {
            cmd.setTabCompleter(this);
        }

        // Per-slot delta sync every tick (50ms)
        Bukkit.getScheduler().runTaskTimer(this, () -> {
            serverTick++;
            syncTick();
            if (serverTick % 20L == 0L && enabled && initialized) {
                if (enforceUniqueIdsInShared()) {
                    pushFullToAllParticipants();
                }
            }
        }, 1L, 1L);

        // Save periodically every 10 seconds if modified
        Bukkit.getScheduler().runTaskTimer(this, () -> {
            if (dirty) {
                saveSharedData();
            }
        }, 200L, 200L);

        getLogger().info("SharedInventory v1.3.2 (stack-merge fix + mining-safe + anti-dupe) enabled=" + enabled + ", initialized=" + initialized);
    }

    @Override
    public void onDisable() {
        if (enabled && initialized) {
            syncTick();
            saveSharedData();
        }
    }

    private boolean isParticipant(Player player) {
        if (player == null || !player.isOnline() || player.isDead()) return false;
        GameMode gm = player.getGameMode();
        return gm == GameMode.SURVIVAL || gm == GameMode.ADVENTURE;
    }

    private static ItemStack normalize(ItemStack item) {
        if (item == null || item.getType().isAir() || item.getAmount() <= 0) return null;
        return item;
    }

    private static ItemStack cloneOrNull(ItemStack item) {
        ItemStack norm = normalize(item);
        return norm == null ? null : norm.clone();
    }

    private static ItemStack[] cloneContents(ItemStack[] raw) {
        ItemStack[] copy = new ItemStack[INVENTORY_SIZE];
        if (raw == null) return copy;
        int len = Math.min(raw.length, INVENTORY_SIZE);
        for (int i = 0; i < len; i++) {
            copy[i] = cloneOrNull(raw[i]);
        }
        return copy;
    }

    private static ItemStack[] readPlayerSlots(Player player) {
        PlayerInventory inv = player.getInventory();
        ItemStack[] slots = new ItemStack[INVENTORY_SIZE];
        for (int i = 0; i < INVENTORY_SIZE; i++) {
            slots[i] = normalize(inv.getItem(i));
        }
        return slots;
    }

    private static boolean hasItemsInPersonalCraftingGrid(Player player) {
        Inventory top = player.getOpenInventory().getTopInventory();
        if (top instanceof CraftingInventory crafting && top.getType() == InventoryType.CRAFTING) {
            for (ItemStack item : crafting.getMatrix()) {
                if (normalize(item) != null) return true;
            }
        }
        return false;
    }

    /**
     * Blocks concurrent inventory GUI edits when another player:
     * 1. Performed a GUI action on this tick or the previous tick (50ms shift-click/packet safety buffer), OR
     * 2. Currently holds an item on their mouse cursor, OR
     * 3. Currently holds items inside their 2x2 personal crafting grid.
     */
    private boolean isBlockedByOtherActivity(Player actor) {
        UUID actorId = actor.getUniqueId();
        if (serverTick - lastGuiActionTick <= 1L && lastGuiActor != null && !lastGuiActor.equals(actorId)) {
            return true;
        }
        for (Player other : Bukkit.getOnlinePlayers()) {
            if (other.getUniqueId().equals(actorId)) continue;
            if (!isParticipant(other)) continue;
            if (normalize(other.getItemOnCursor()) != null || hasItemsInPersonalCraftingGrid(other)) {
                return true;
            }
        }
        return false;
    }

    private void recordGuiAction(Player actor) {
        lastGuiActionTick = serverTick;
        lastGuiActor = actor.getUniqueId();
    }

    // --- PDC Unique ID tagging & recursive deduplication for non-stackable items (tools, armor, shulkers, bundles) ---

    private boolean ensureUidTag(ItemStack item) {
        ItemStack norm = normalize(item);
        if (norm == null) return false;
        boolean changed = false;

        if (norm.getMaxStackSize() == 1) {
            ItemMeta meta = norm.getItemMeta();
            if (meta != null) {
                PersistentDataContainer pdc = meta.getPersistentDataContainer();
                if (!pdc.has(itemUidKey, PersistentDataType.STRING)) {
                    pdc.set(itemUidKey, PersistentDataType.STRING, UUID.randomUUID().toString());
                    norm.setItemMeta(meta);
                    changed = true;
                }
            }
        }

        // Also tag non-stackable items nested inside Shulker Boxes or Bundles
        ItemMeta meta = norm.getItemMeta();
        if (meta instanceof BlockStateMeta bsm && bsm.getBlockState() instanceof ShulkerBox shulker) {
            Inventory inv = shulker.getInventory();
            boolean innerChanged = false;
            for (int i = 0; i < inv.getSize(); i++) {
                ItemStack inner = inv.getItem(i);
                if (ensureUidTag(inner)) {
                    inv.setItem(i, inner);
                    innerChanged = true;
                }
            }
            if (innerChanged) {
                bsm.setBlockState(shulker);
                norm.setItemMeta(bsm);
                changed = true;
            }
        } else if (meta instanceof BundleMeta bundle) {
            List<ItemStack> items = new ArrayList<>(bundle.getItems());
            boolean innerChanged = false;
            for (ItemStack inner : items) {
                if (ensureUidTag(inner)) innerChanged = true;
            }
            if (innerChanged) {
                bundle.setItems(items);
                norm.setItemMeta(bundle);
                changed = true;
            }
        }

        return changed;
    }

    private String getItemUid(ItemStack item) {
        ItemStack norm = normalize(item);
        if (norm == null || norm.getMaxStackSize() != 1 || !norm.hasItemMeta()) return null;
        ItemMeta meta = norm.getItemMeta();
        if (meta == null) return null;
        return meta.getPersistentDataContainer().get(itemUidKey, PersistentDataType.STRING);
    }

    private void collectUidsRecursive(ItemStack item, Set<String> sink) {
        ItemStack norm = normalize(item);
        if (norm == null) return;
        String uid = getItemUid(norm);
        if (uid != null) sink.add(uid);

        ItemMeta meta = norm.getItemMeta();
        if (meta instanceof BlockStateMeta bsm && bsm.getBlockState() instanceof ShulkerBox shulker) {
            for (ItemStack inner : shulker.getInventory().getContents()) {
                collectUidsRecursive(inner, sink);
            }
        } else if (meta instanceof BundleMeta bundle) {
            for (ItemStack inner : bundle.getItems()) {
                collectUidsRecursive(inner, sink);
            }
        }
    }

    /**
     * Tags all unstackable items in sharedContents and removes any duplicate UUID copies found across slots or nested containers.
     */
    private boolean enforceUniqueIdsInShared() {
        Set<String> seen = new HashSet<>();
        boolean modified = false;

        for (int i = 0; i < INVENTORY_SIZE; i++) {
            ItemStack item = normalize(sharedContents[i]);
            if (item == null) continue;

            if (ensureUidTag(item)) {
                modified = true;
            }

            String uid = getItemUid(item);
            if (uid != null && !seen.add(uid)) {
                getLogger().warning("[Anti-Dupe] Removed duplicated item in shared slot " + i + ": " + item.getType());
                sharedContents[i] = null;
                modified = true;
                continue;
            }

            if (dedupNestedContainers(item, seen)) {
                modified = true;
            }
        }

        if (modified) dirty = true;
        return modified;
    }

    private boolean dedupNestedContainers(ItemStack containerItem, Set<String> seen) {
        ItemMeta meta = containerItem.getItemMeta();
        if (meta instanceof BlockStateMeta bsm && bsm.getBlockState() instanceof ShulkerBox shulker) {
            Inventory inv = shulker.getInventory();
            boolean changed = false;
            for (int i = 0; i < inv.getSize(); i++) {
                ItemStack inner = normalize(inv.getItem(i));
                if (inner == null) continue;
                if (ensureUidTag(inner)) {
                    inv.setItem(i, inner);
                    changed = true;
                }
                String uid = getItemUid(inner);
                if (uid != null && !seen.add(uid)) {
                    getLogger().warning("[Anti-Dupe] Removed duplicated nested item in shulker: " + inner.getType());
                    inv.setItem(i, null);
                    changed = true;
                    continue;
                }
                if (dedupNestedContainers(inner, seen)) {
                    inv.setItem(i, inner);
                    changed = true;
                }
            }
            if (changed) {
                bsm.setBlockState(shulker);
                containerItem.setItemMeta(bsm);
            }
            return changed;
        } else if (meta instanceof BundleMeta bundle) {
            List<ItemStack> items = new ArrayList<>(bundle.getItems());
            boolean changed = false;
            Iterator<ItemStack> it = items.iterator();
            while (it.hasNext()) {
                ItemStack inner = normalize(it.next());
                if (inner == null) continue;
                if (ensureUidTag(inner)) changed = true;
                String uid = getItemUid(inner);
                if (uid != null && !seen.add(uid)) {
                    getLogger().warning("[Anti-Dupe] Removed duplicated nested item in bundle: " + inner.getType());
                    it.remove();
                    changed = true;
                    continue;
                }
                if (dedupNestedContainers(inner, seen)) changed = true;
            }
            if (changed) {
                bundle.setItems(items);
                containerItem.setItemMeta(bundle);
            }
            return changed;
        }
        return false;
    }

    /**
     * Checks an external container (Chest/Barrel/etc.) against sharedContents + cursor to ensure no item UUID exists in both places.
     */
    private void deduplicateAgainstExternalContainer(Player actor, Inventory topContainer) {
        if (topContainer == null || !PURE_STORAGE_TYPES.contains(topContainer.getType())) return;

        Set<String> seenInShared = new HashSet<>();
        for (ItemStack item : sharedContents) {
            collectUidsRecursive(item, seenInShared);
        }
        collectUidsRecursive(actor.getItemOnCursor(), seenInShared);

        boolean containerModified = false;
        for (int i = 0; i < topContainer.getSize(); i++) {
            ItemStack item = normalize(topContainer.getItem(i));
            if (item == null) continue;
            if (ensureUidTag(item)) {
                topContainer.setItem(i, item);
            }
            String uid = getItemUid(item);
            if (uid != null && !seenInShared.add(uid)) {
                getLogger().warning("[Anti-Dupe] Removed duplicated item from container (" + topContainer.getType() + "): " + item.getType());
                topContainer.setItem(i, null);
                containerModified = true;
                continue;
            }
            if (dedupNestedContainers(item, seenInShared)) {
                topContainer.setItem(i, item);
                containerModified = true;
            }
        }
        if (containerModified) {
            actor.updateInventory();
        }
    }

    // --- Conservation audit helpers for pure storage containers ---

    private static Map<Material, Integer> countMaterials(ItemStack[] shared, Inventory top, ItemStack cursor) {
        Map<Material, Integer> counts = new EnumMap<>(Material.class);
        for (ItemStack item : shared) addMaterialCountsRecursive(item, counts);
        if (top != null) {
            for (ItemStack item : top.getContents()) addMaterialCountsRecursive(item, counts);
        }
        addMaterialCountsRecursive(cursor, counts);
        return counts;
    }

    private static void addMaterialCountsRecursive(ItemStack item, Map<Material, Integer> counts) {
        ItemStack norm = normalize(item);
        if (norm == null) return;
        counts.merge(norm.getType(), norm.getAmount(), Integer::sum);

        ItemMeta meta = norm.getItemMeta();
        if (meta instanceof BlockStateMeta bsm && bsm.getBlockState() instanceof ShulkerBox shulker) {
            for (ItemStack inner : shulker.getInventory().getContents()) {
                addMaterialCountsRecursive(inner, counts);
            }
        } else if (meta instanceof BundleMeta bundle) {
            for (ItemStack inner : bundle.getItems()) {
                addMaterialCountsRecursive(inner, counts);
            }
        }
    }

    private static ItemStack[] cloneInventoryArray(ItemStack[] raw) {
        ItemStack[] copy = new ItemStack[raw.length];
        for (int i = 0; i < raw.length; i++) {
            copy[i] = cloneOrNull(raw[i]);
        }
        return copy;
    }

    private void applyFullToPlayer(Player player) {
        PlayerInventory inv = player.getInventory();
        for (int i = 0; i < INVENTORY_SIZE; i++) {
            ItemStack desired = cloneOrNull(sharedContents[i]);
            ItemStack current = normalize(inv.getItem(i));
            if (!Objects.equals(current, desired)) {
                inv.setItem(i, desired);
            }
        }
        lastKnownByPlayer.put(player.getUniqueId(), cloneContents(sharedContents));
    }

    private void pushFullToAllParticipants() {
        for (Player p : Bukkit.getOnlinePlayers()) {
            if (isParticipant(p)) {
                applyFullToPlayer(p);
            }
        }
    }

    private static boolean isActuallyDamageable(ItemStack item) {
        return item != null
            && item.getType().getMaxDurability() > 0
            && item.getMaxStackSize() == 1
            && item.getItemMeta() instanceof Damageable;
    }

    /**
     * Cleans any accidental minecraft:damage=0 component from non-damageable items (e.g. planks/coal/blocks)
     * so they stack normally with freshly gathered items.
     */
    private static ItemStack sanitizeStrayDamage(ItemStack item) {
        ItemStack norm = normalize(item);
        if (norm == null || norm.getType().getMaxDurability() > 0) return norm;
        if (norm.hasData(DataComponentTypes.DAMAGE)) {
            ItemStack cleaned = norm.clone();
            cleaned.unsetData(DataComponentTypes.DAMAGE);
            return cleaned;
        }
        return norm;
    }

    private boolean isActivelyMining(Player player) {
        Long last = lastMiningActivityTick.get(player.getUniqueId());
        return last != null && (serverTick - last) <= MINING_DEFER_TICKS;
    }

    private void syncTick() {
        if (!enabled) return;

        List<Player> participants = new ArrayList<>();
        for (Player player : Bukkit.getOnlinePlayers()) {
            UUID id = player.getUniqueId();
            if (pendingJoin.contains(id)) continue;
            if (!isParticipant(player)) {
                lastKnownByPlayer.remove(id);
                hasDeferredDurabilitySync.remove(id);
                continue;
            }
            if (!initialized || !mergedPlayers.contains(id)) {
                handlePlayerEntry(player);
                continue;
            }
            if (!lastKnownByPlayer.containsKey(id)) {
                applyFullToPlayer(player);
            }
            participants.add(player);
        }

        if (participants.isEmpty()) return;

        Map<UUID, ItemStack[]> currentByPlayer = new HashMap<>(participants.size() * 2);
        for (Player p : participants) {
            currentByPlayer.put(p.getUniqueId(), readPlayerSlots(p));
        }

        boolean anyChanged = false;

        for (int slot = 0; slot < INVENTORY_SIZE; slot++) {
            ItemStack base = sharedContents[slot];
            List<SlotChange> changes = null;

            for (Player p : participants) {
                UUID id = p.getUniqueId();
                ItemStack cur = currentByPlayer.get(id)[slot];
                ItemStack prev = lastKnownByPlayer.get(id)[slot];
                if (!Objects.equals(cur, prev)) {
                    if (changes == null) changes = new ArrayList<>(2);
                    changes.add(new SlotChange(p, prev, cur));
                }
            }

            if (changes == null) {
                // Flush deferred durability sync once a player stops swinging or switches away from the slot
                for (Player p : participants) {
                    UUID id = p.getUniqueId();
                    if (!hasDeferredDurabilitySync.contains(id)) continue;
                    ItemStack cur = currentByPlayer.get(id)[slot];
                    if (Objects.equals(cur, base)) continue;
                    boolean deferNow = slot == p.getInventory().getHeldItemSlot()
                        && cur != null && base != null
                        && sameIgnoringDamage(cur, base)
                        && isActivelyMining(p);
                    if (!deferNow) {
                        p.getInventory().setItem(slot, cloneOrNull(base));
                        currentByPlayer.get(id)[slot] = cloneOrNull(base);
                        lastKnownByPlayer.get(id)[slot] = cloneOrNull(base);
                    }
                }
                continue;
            }

            ItemStack resolved;
            UUID singleChangerId = null;

            if (changes.size() == 1) {
                SlotChange ch = changes.get(0);
                // Only use durability-delta merge for genuinely damageable tools/weapons/armor (maxDurability > 0)!
                if (isActuallyDamageable(base) && ch.prev != null && ch.value != null
                    && sameIgnoringDamage(base, ch.prev)
                    && sameIgnoringDamage(base, ch.value)) {
                    resolved = mergeDamageDeltas(base, changes);
                } else if (base != null && ch.prev != null
                    && base.isSimilar(ch.prev)
                    && (ch.value == null || base.isSimilar(ch.value))) {
                    int prevAmt = ch.prev.getAmount();
                    int curAmt = ch.value == null ? 0 : ch.value.getAmount();
                    int finalAmt = base.getAmount() + (curAmt - prevAmt);
                    if (finalAmt <= 0) {
                        resolved = null;
                    } else {
                        resolved = base.clone();
                        resolved.setAmount(Math.min(finalAmt, resolved.getMaxStackSize()));
                    }
                    if (Objects.equals(ch.value, resolved)) {
                        singleChangerId = ch.player.getUniqueId();
                    }
                } else {
                    resolved = cloneOrNull(ch.value);
                    singleChangerId = ch.player.getUniqueId();
                }
            } else {
                resolved = resolveConcurrentSlotNoDupe(base, changes);
            }

            // Clean any stray damage=0 component from non-damageable items & tag unstackable items with PDC UUID
            ItemStack sanitized = sanitizeStrayDamage(resolved);
            boolean sanitizedNow = sanitized != resolved;
            resolved = sanitized;
            boolean taggedNow = ensureUidTag(resolved) || sanitizedNow;

            sharedContents[slot] = resolved;
            dirty = true;
            anyChanged = true;

            for (Player p : participants) {
                UUID id = p.getUniqueId();
                if (id.equals(singleChangerId) && !taggedNow) {
                    lastKnownByPlayer.get(id)[slot] = cloneOrNull(resolved);
                    continue;
                }
                ItemStack cur = currentByPlayer.get(id)[slot];
                if (!Objects.equals(cur, resolved)) {
                    // Never push a durability-only update to a player's held main-hand slot while they are mining,
                    // because Minecraft client resets block-breaking progress on SetSlot for the held item!
                    if (slot == p.getInventory().getHeldItemSlot()
                        && cur != null && resolved != null
                        && sameIgnoringDamage(cur, resolved)
                        && isActivelyMining(p)) {
                        hasDeferredDurabilitySync.add(id);
                        lastKnownByPlayer.get(id)[slot] = cloneOrNull(cur);
                        continue;
                    }
                    p.getInventory().setItem(slot, cloneOrNull(resolved));
                    currentByPlayer.get(id)[slot] = cloneOrNull(resolved);
                }
                lastKnownByPlayer.get(id)[slot] = cloneOrNull(resolved);
            }
        }

        // Clear deferred flag for players whose inventory is now fully caught up with sharedContents
        for (Player p : participants) {
            UUID id = p.getUniqueId();
            if (!hasDeferredDurabilitySync.contains(id)) continue;
            boolean stillDeferred = false;
            ItemStack[] curSlots = currentByPlayer.get(id);
            for (int i = 0; i < INVENTORY_SIZE; i++) {
                if (!Objects.equals(curSlots[i], sharedContents[i])) {
                    stillDeferred = true;
                    break;
                }
            }
            if (!stillDeferred) {
                hasDeferredDurabilitySync.remove(id);
            }
        }

        if (anyChanged && enforceUniqueIdsInShared()) {
            pushFullToAllParticipants();
        }
    }

    private static ItemStack mergeDamageDeltas(ItemStack base, List<SlotChange> changes) {
        if (base == null || !(base.getItemMeta() instanceof Damageable baseDmgMeta)) {
            return cloneOrNull(changes.get(0).value);
        }
        int baseDamage = baseDmgMeta.getDamage();
        int totalDelta = 0;
        for (SlotChange ch : changes) {
            if (ch.value == null) return null;
            int prevDmg = (ch.prev != null && ch.prev.getItemMeta() instanceof Damageable pd) ? pd.getDamage() : baseDamage;
            int curDmg = (ch.value.getItemMeta() instanceof Damageable cd) ? cd.getDamage() : baseDamage;
            totalDelta += (curDmg - prevDmg);
        }

        ItemStack merged = base.clone();
        if (merged.getItemMeta() instanceof Damageable mergedDmg) {
            int nextDamage = Math.max(0, baseDamage + totalDelta);
            int maxDurability = merged.getType().getMaxDurability();
            if (maxDurability > 0 && nextDamage >= maxDurability) {
                return null;
            }
            mergedDmg.setDamage(nextDamage);
            merged.setItemMeta(mergedDmg);
        }
        return merged;
    }

    private static ItemStack resolveConcurrentSlotNoDupe(ItemStack base, List<SlotChange> changes) {
        ItemStack template = base;
        boolean allSimilar = true;
        for (SlotChange ch : changes) {
            if (ch.value == null) continue;
            if (template == null) {
                template = ch.value;
            } else if (!template.isSimilar(ch.value)) {
                allSimilar = false;
                break;
            }
        }

        if (allSimilar && template != null) {
            int baseAmt = base == null ? 0 : base.getAmount();
            int deltaSum = 0;
            for (SlotChange ch : changes) {
                int prevAmt = ch.prev == null ? 0 : ch.prev.getAmount();
                int curAmt = ch.value == null ? 0 : ch.value.getAmount();
                deltaSum += (curAmt - prevAmt);
            }
            int finalAmt = baseAmt + deltaSum;
            if (finalAmt <= 0) return null;

            ItemStack result = template.clone();
            result.setAmount(Math.min(finalAmt, template.getMaxStackSize()));
            return result;
        }

        if (isActuallyDamageable(base)) {
            boolean allSameTool = true;
            for (SlotChange ch : changes) {
                if (ch.value == null) return null;
                if (!sameIgnoringDamage(base, ch.value) || !isActuallyDamageable(ch.value)) {
                    allSameTool = false;
                    break;
                }
            }
            if (allSameTool) {
                return mergeDamageDeltas(base, changes);
            }
        }

        return cloneOrNull(changes.get(0).value);
    }

    private static boolean sameIgnoringDamage(ItemStack a, ItemStack b) {
        if (a == null || b == null || a.getType() != b.getType()) return false;
        if (a.getType().getMaxDurability() <= 0) {
            return a.isSimilar(b);
        }
        ItemStack ca = a.clone();
        ItemStack cb = b.clone();
        ca.setAmount(1);
        cb.setAmount(1);
        ItemMeta ma = ca.getItemMeta();
        ItemMeta mb = cb.getItemMeta();
        if (ma instanceof Damageable da) { da.setDamage(0); ca.setItemMeta(da); }
        if (mb instanceof Damageable db) { db.setDamage(0); cb.setItemMeta(db); }
        return ca.isSimilar(cb);
    }

    private record SlotChange(Player player, ItemStack prev, ItemStack value) {}

    // --- Mining activity tracking (prevents SetSlot durability updates from resetting block-breaking progress) ---

    @EventHandler(priority = EventPriority.MONITOR, ignoreCancelled = true)
    public void onBlockDamage(BlockDamageEvent event) {
        if (!enabled) return;
        lastMiningActivityTick.put(event.getPlayer().getUniqueId(), serverTick);
    }

    @EventHandler(priority = EventPriority.MONITOR, ignoreCancelled = true)
    public void onArmSwing(PlayerAnimationEvent event) {
        if (!enabled || event.getAnimationType() != PlayerAnimationType.ARM_SWING) return;
        lastMiningActivityTick.put(event.getPlayer().getUniqueId(), serverTick);
    }

    @EventHandler(priority = EventPriority.MONITOR, ignoreCancelled = true)
    public void onHeldSlotChange(PlayerItemHeldEvent event) {
        if (!enabled) return;
        UUID id = event.getPlayer().getUniqueId();
        lastMiningActivityTick.remove(id);
        if (hasDeferredDurabilitySync.contains(id)) {
            Bukkit.getScheduler().runTask(this, this::syncTick);
        }
    }

    @EventHandler(priority = EventPriority.LOWEST)
    public void onRightClickFlush(PlayerInteractEvent event) {
        if (!enabled) return;
        org.bukkit.event.block.Action action = event.getAction();
        if (action == org.bukkit.event.block.Action.RIGHT_CLICK_BLOCK || action == org.bukkit.event.block.Action.RIGHT_CLICK_AIR) {
            UUID id = event.getPlayer().getUniqueId();
            lastMiningActivityTick.remove(id);
            if (hasDeferredDurabilitySync.contains(id)) {
                syncTick();
            }
        }
    }

    // --- Anti-dupe event guards ---

    @EventHandler(priority = EventPriority.LOWEST, ignoreCancelled = true)
    public void onInventoryClick(InventoryClickEvent event) {
        if (!enabled || !(event.getWhoClicked() instanceof Player player) || !isParticipant(player)) return;
        lastMiningActivityTick.remove(player.getUniqueId());
        syncTick();
        if (isBlockedByOtherActivity(player)) {
            event.setCancelled(true);
            player.updateInventory();
            return;
        }
        recordGuiAction(player);

        // Schedule post-click conservation audit & cross-container UUID dedup for pure storage containers
        Inventory top = event.getView().getTopInventory();
        if (PURE_STORAGE_TYPES.contains(top.getType())) {
            long clickTick = serverTick;
            ItemStack[] sharedSnapshot = cloneContents(sharedContents);
            ItemStack[] containerSnapshot = cloneInventoryArray(top.getContents());
            ItemStack cursorSnapshot = cloneOrNull(player.getItemOnCursor());
            Map<Material, Integer> beforeCounts = countMaterials(sharedSnapshot, top, cursorSnapshot);
            UUID playerId = player.getUniqueId();

            Bukkit.getScheduler().runTask(this, () -> {
                Player online = Bukkit.getPlayer(playerId);
                if (!enabled || online == null || !isParticipant(online)) return;
                syncTick();

                // Verify conservation only if no external pickup or hopper transfer happened during this tick
                if (lastExternalGainTick < clickTick && lastHopperTick < clickTick) {
                    Map<Material, Integer> afterCounts = countMaterials(sharedContents, top, online.getItemOnCursor());
                    boolean increased = false;
                    for (Map.Entry<Material, Integer> entry : afterCounts.entrySet()) {
                        int before = beforeCounts.getOrDefault(entry.getKey(), 0);
                        if (entry.getValue() > before) {
                            increased = true;
                            getLogger().warning("[Anti-Dupe] Conservation violation (" + entry.getKey()
                                + ": " + before + " -> " + entry.getValue() + ") during " + top.getType() + " click; rolling back.");
                            break;
                        }
                    }
                    if (increased) {
                        sharedContents = cloneContents(sharedSnapshot);
                        top.setContents(cloneInventoryArray(containerSnapshot));
                        online.setItemOnCursor(cloneOrNull(cursorSnapshot));
                        dirty = true;
                        pushFullToAllParticipants();
                        online.updateInventory();
                        return;
                    }
                }

                deduplicateAgainstExternalContainer(online, top);
            });
        }
    }

    @EventHandler(priority = EventPriority.LOWEST, ignoreCancelled = true)
    public void onInventoryDrag(InventoryDragEvent event) {
        if (!enabled || !(event.getWhoClicked() instanceof Player player) || !isParticipant(player)) return;
        lastMiningActivityTick.remove(player.getUniqueId());
        syncTick();
        if (isBlockedByOtherActivity(player)) {
            event.setCancelled(true);
            player.updateInventory();
            return;
        }
        recordGuiAction(player);
    }

    @EventHandler(priority = EventPriority.MONITOR)
    public void onInventoryClose(InventoryCloseEvent event) {
        if (!enabled || !(event.getPlayer() instanceof Player player) || !isParticipant(player)) return;
        Inventory top = event.getInventory();
        UUID playerId = player.getUniqueId();
        Bukkit.getScheduler().runTask(this, () -> {
            Player online = Bukkit.getPlayer(playerId);
            if (!enabled || online == null || !isParticipant(online)) return;
            syncTick();
            deduplicateAgainstExternalContainer(online, top);
        });
    }

    @EventHandler(priority = EventPriority.LOWEST, ignoreCancelled = true)
    public void onDropItem(PlayerDropItemEvent event) {
        if (!enabled || !isParticipant(event.getPlayer())) return;
        syncTick();
        if (isBlockedByOtherActivity(event.getPlayer())) {
            event.setCancelled(true);
            event.getPlayer().updateInventory();
            return;
        }
        recordGuiAction(event.getPlayer());
    }

    @EventHandler(priority = EventPriority.LOWEST, ignoreCancelled = true)
    public void onSwapHand(PlayerSwapHandItemsEvent event) {
        if (!enabled || !isParticipant(event.getPlayer())) return;
        syncTick();
        if (isBlockedByOtherActivity(event.getPlayer())) {
            event.setCancelled(true);
            event.getPlayer().updateInventory();
            return;
        }
        recordGuiAction(event.getPlayer());
    }

    @EventHandler(priority = EventPriority.LOWEST, ignoreCancelled = true)
    public void onPickupItem(EntityPickupItemEvent event) {
        if (!enabled || !(event.getEntity() instanceof Player player) || !isParticipant(player)) return;
        lastExternalGainTick = serverTick;
        syncTick();
    }

    @EventHandler(priority = EventPriority.MONITOR, ignoreCancelled = true)
    public void onWorldItemTransform(PlayerItemConsumeEvent event) {
        lastExternalGainTick = serverTick;
    }

    @EventHandler(priority = EventPriority.MONITOR, ignoreCancelled = true)
    public void onBucketFill(PlayerBucketFillEvent event) {
        lastExternalGainTick = serverTick;
    }

    @EventHandler(priority = EventPriority.MONITOR, ignoreCancelled = true)
    public void onBucketEmpty(PlayerBucketEmptyEvent event) {
        lastExternalGainTick = serverTick;
    }

    @EventHandler(priority = EventPriority.MONITOR, ignoreCancelled = true)
    public void onFish(PlayerFishEvent event) {
        lastExternalGainTick = serverTick;
    }

    @EventHandler(priority = EventPriority.MONITOR, ignoreCancelled = true)
    public void onHopperMove(InventoryMoveItemEvent event) {
        lastHopperTick = serverTick;
    }

    @EventHandler(priority = EventPriority.NORMAL, ignoreCancelled = true)
    public void onDeath(PlayerDeathEvent event) {
        if (!enabled) return;
        Player victim = event.getEntity();
        GameMode gm = victim.getGameMode();
        if (gm != GameMode.SURVIVAL && gm != GameMode.ADVENTURE) return;

        if (isEmpty(sharedContents)) {
            event.getDrops().clear();
            return;
        }
        sharedContents = new ItemStack[INVENTORY_SIZE];
        dirty = true;
        for (Player other : Bukkit.getOnlinePlayers()) {
            if (other.getUniqueId().equals(victim.getUniqueId())) continue;
            if (isParticipant(other)) {
                applyFullToPlayer(other);
            }
        }
        lastKnownByPlayer.remove(victim.getUniqueId());
    }

    private static boolean isEmpty(ItemStack[] items) {
        for (ItemStack item : items) {
            if (normalize(item) != null) return false;
        }
        return true;
    }

    @EventHandler(priority = EventPriority.MONITOR)
    public void onJoin(PlayerJoinEvent event) {
        if (!enabled) return;
        Player player = event.getPlayer();
        UUID id = player.getUniqueId();
        pendingJoin.add(id);
        Bukkit.getScheduler().runTask(this, () -> {
            pendingJoin.remove(id);
            Player online = Bukkit.getPlayer(id);
            if (online != null) {
                handlePlayerEntry(online);
            }
        });
    }

    @EventHandler(priority = EventPriority.MONITOR)
    public void onQuit(PlayerQuitEvent event) {
        Player player = event.getPlayer();
        UUID id = player.getUniqueId();
        if (enabled && initialized && mergedPlayers.contains(id) && isParticipant(player)) {
            // Return cursor item before final sync
            returnOrDrop(player, player.getItemOnCursor());
            player.setItemOnCursor(null);

            // Return any items left inside the 2x2 personal crafting grid before final sync
            Inventory top = player.getOpenInventory().getTopInventory();
            if (top instanceof CraftingInventory crafting && top.getType() == InventoryType.CRAFTING) {
                ItemStack[] matrix = crafting.getMatrix();
                boolean matrixChanged = false;
                for (int i = 0; i < matrix.length; i++) {
                    ItemStack item = normalize(matrix[i]);
                    if (item != null) {
                        returnOrDrop(player, item);
                        matrix[i] = null;
                        matrixChanged = true;
                    }
                }
                if (matrixChanged) crafting.setMatrix(matrix);
            }
            syncTick();
        }
        pendingJoin.remove(id);
        lastKnownByPlayer.remove(id);
        lastMiningActivityTick.remove(id);
        hasDeferredDurabilitySync.remove(id);
    }

    private static void returnOrDrop(Player player, ItemStack item) {
        ItemStack norm = normalize(item);
        if (norm == null) return;
        Map<Integer, ItemStack> left = player.getInventory().addItem(norm.clone());
        for (ItemStack extra : left.values()) {
            player.getWorld().dropItemNaturally(player.getLocation(), extra);
        }
    }

    @EventHandler(priority = EventPriority.MONITOR)
    public void onRespawn(PlayerRespawnEvent event) {
        if (!enabled) return;
        Player player = event.getPlayer();
        UUID id = player.getUniqueId();
        pendingJoin.add(id);
        Bukkit.getScheduler().runTask(this, () -> {
            pendingJoin.remove(id);
            Player online = Bukkit.getPlayer(id);
            if (online != null && isParticipant(online)) {
                applyFullToPlayer(online);
            }
        });
    }

    @EventHandler(priority = EventPriority.MONITOR)
    public void onGameModeChange(PlayerGameModeChangeEvent event) {
        if (!enabled) return;
        UUID id = event.getPlayer().getUniqueId();
        Bukkit.getScheduler().runTask(this, () -> {
            Player online = Bukkit.getPlayer(id);
            if (online == null) return;
            if (isParticipant(online)) {
                handlePlayerEntry(online);
            } else {
                lastKnownByPlayer.remove(id);
            }
        });
    }

    private void handlePlayerEntry(Player player) {
        if (!enabled || !isParticipant(player)) return;
        UUID id = player.getUniqueId();

        if (!initialized) {
            sharedContents = cloneContents(readPlayerSlots(player));
            initialized = true;
            mergedPlayers.add(id);
            enforceUniqueIdsInShared();
            applyFullToPlayer(player);
            dirty = true;
            saveSharedData();
            return;
        }

        if (mergedPlayers.add(id)) {
            ItemStack[] existing = cloneContents(readPlayerSlots(player));
            List<ItemStack> overflow = new ArrayList<>();
            for (ItemStack item : existing) {
                if (item == null) continue;
                mergeIntoShared(item, overflow);
            }
            enforceUniqueIdsInShared();
            dirty = true;
            pushFullToAllParticipants();
            for (ItemStack extra : overflow) {
                player.getWorld().dropItemNaturally(player.getLocation(), extra);
            }
            if (!overflow.isEmpty()) {
                player.sendMessage(Component.text(
                    "[인벤토리 공유] 기존 아이템 중 칸이 부족한 아이템은 발밑에 안전하게 드롭되었습니다.",
                    NamedTextColor.YELLOW
                ));
            }
            saveSharedData();
            return;
        }

        applyFullToPlayer(player);
    }

    private void mergeIntoShared(ItemStack incoming, List<ItemStack> overflow) {
        ItemStack remaining = incoming.clone();
        for (int i = 0; i < 36 && remaining.getAmount() > 0; i++) {
            ItemStack slot = sharedContents[i];
            if (slot != null && slot.isSimilar(remaining)) {
                int space = slot.getMaxStackSize() - slot.getAmount();
                if (space > 0) {
                    int add = Math.min(space, remaining.getAmount());
                    slot.setAmount(slot.getAmount() + add);
                    remaining.setAmount(remaining.getAmount() - add);
                }
            }
        }
        for (int i = 0; i < 36 && remaining.getAmount() > 0; i++) {
            if (sharedContents[i] == null) {
                sharedContents[i] = remaining.clone();
                remaining.setAmount(0);
            }
        }
        if (remaining.getAmount() > 0) {
            overflow.add(remaining);
        }
    }

    private void loadSharedData() {
        if (!dataFile.exists()) return;
        YamlConfiguration yaml = YamlConfiguration.loadConfiguration(dataFile);
        initialized = yaml.getBoolean("initialized", false);
        for (String id : yaml.getStringList("mergedPlayers")) {
            try { mergedPlayers.add(UUID.fromString(id)); } catch (IllegalArgumentException ignored) {}
        }
        ItemStack[] loaded = new ItemStack[INVENTORY_SIZE];
        for (int i = 0; i < INVENTORY_SIZE; i++) {
            loaded[i] = sanitizeStrayDamage(yaml.getItemStack("slots." + i));
        }
        sharedContents = loaded;
        enforceUniqueIdsInShared();
        dirty = true;
    }

    private void saveSharedData() {
        File parent = dataFile.getParentFile();
        if (parent != null && !parent.exists()) {
            parent.mkdirs();
        }
        YamlConfiguration yaml = new YamlConfiguration();
        yaml.set("initialized", initialized);
        yaml.set("mergedPlayers", mergedPlayers.stream().map(UUID::toString).toList());
        for (int i = 0; i < INVENTORY_SIZE; i++) {
            yaml.set("slots." + i, sharedContents[i]);
        }
        try {
            yaml.save(dataFile);
            dirty = false;
        } catch (IOException ex) {
            getLogger().warning("Failed to save inventory data: " + ex.getMessage());
        }
    }

    @Override
    public boolean onCommand(CommandSender sender, Command command, String label, String[] args) {
        if (args.length == 0 || args[0].equalsIgnoreCase("status")) {
            sender.sendMessage(Component.text(
                "[인벤토리 공유] 현재 상태: " + (enabled ? "ON (고도화 복사 방지 v1.3)" : "OFF"),
                enabled ? NamedTextColor.GREEN : NamedTextColor.GRAY
            ));
            return true;
        }

        String action = args[0].toLowerCase(Locale.ROOT);
        if (action.equals("clear")) {
            sharedContents = new ItemStack[INVENTORY_SIZE];
            initialized = true;
            dirty = true;
            for (Player p : Bukkit.getOnlinePlayers()) {
                if (isParticipant(p)) {
                    p.setItemOnCursor(null);
                    applyFullToPlayer(p);
                }
            }
            saveSharedData();
            Bukkit.broadcast(Component.text("[인벤토리 공유] 공유 인벤토리가 초기화되었습니다.", NamedTextColor.YELLOW));
            return true;
        }
        if (action.equals("on") || action.equals("off")) {
            enabled = action.equals("on");
            getConfig().set("enabled", enabled);
            saveConfig();
            if (enabled) {
                lastKnownByPlayer.clear();
                for (Player p : Bukkit.getOnlinePlayers()) {
                    handlePlayerEntry(p);
                }
            } else {
                lastKnownByPlayer.clear();
            }
            Bukkit.broadcast(Component.text(
                "[인벤토리 공유] 기능이 " + (enabled ? "켜졌습니다! (아이템이 실시간 공유됩니다)" : "꺼졌습니다."),
                enabled ? NamedTextColor.AQUA : NamedTextColor.YELLOW
            ));
            return true;
        }
        return false;
    }

    @Override
    public List<String> onTabComplete(CommandSender sender, Command command, String alias, String[] args) {
        if (args.length == 1) {
            String prefix = args[0].toLowerCase(Locale.ROOT);
            return List.of("on", "off", "status", "clear").stream()
                .filter(s -> s.startsWith(prefix))
                .toList();
        }
        return List.of();
    }
}
