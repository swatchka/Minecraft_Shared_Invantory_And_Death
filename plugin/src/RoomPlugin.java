package room;

import java.util.*;
import org.bukkit.*;
import org.bukkit.block.*;
import org.bukkit.command.*;
import org.bukkit.configuration.ConfigurationSection;
import org.bukkit.entity.Player;
import org.bukkit.event.*;
import org.bukkit.event.block.*;
import org.bukkit.event.entity.*;
import org.bukkit.event.player.*;
import org.bukkit.event.world.StructureGrowEvent;
import org.bukkit.plugin.java.JavaPlugin;

public final class RoomPlugin extends JavaPlugin implements Listener {
    record Box(UUID world, int minX, int minY, int minZ, int maxX, int maxY, int maxZ) {
        boolean contains(Location p) {
            return world.equals(p.getWorld().getUID())
                && p.getBlockX() >= minX && p.getBlockX() <= maxX
                && p.getBlockY() >= minY && p.getBlockY() <= maxY
                && p.getBlockZ() >= minZ && p.getBlockZ() <= maxZ;
        }

        boolean overlaps(Box b) {
            return world.equals(b.world) && minX <= b.maxX && maxX >= b.minX
                && minY <= b.maxY && maxY >= b.minY && minZ <= b.maxZ && maxZ >= b.minZ;
        }
    }

    record Room(Box box, UUID owner, Set<UUID> members) {
        boolean allows(Player player) {
            return owner.equals(player.getUniqueId()) || members.contains(player.getUniqueId());
        }
    }

    private final Map<String, Room> rooms = new LinkedHashMap<>();
    private final Map<UUID, Location> first = new HashMap<>();
    private final Map<UUID, Location> second = new HashMap<>();

    @Override
    public void onEnable() {
        ConfigurationSection data = getConfig().getConfigurationSection("rooms");
        if (data != null) {
            for (String name : data.getKeys(false)) {
                ConfigurationSection entry = Objects.requireNonNull(data.getConfigurationSection(name));
                List<Integer> bounds = entry.getIntegerList("bounds");
                Box box = new Box(UUID.fromString(entry.getString("world")),
                    bounds.get(0), bounds.get(1), bounds.get(2), bounds.get(3), bounds.get(4), bounds.get(5));
                Set<UUID> members = new HashSet<>();
                entry.getStringList("members").forEach(id -> members.add(UUID.fromString(id)));
                rooms.put(name, new Room(box, UUID.fromString(entry.getString("owner")), members));
            }
        }
        getServer().getPluginManager().registerEvents(this, this);
    }

    private void saveRoom(String name, Room room) {
        String path = "rooms." + name;
        if (room == null) {
            getConfig().set(path, null);
        } else {
            Box b = room.box();
            getConfig().set(path + ".world", b.world().toString());
            getConfig().set(path + ".bounds", List.of(b.minX(), b.minY(), b.minZ(), b.maxX(), b.maxY(), b.maxZ()));
            getConfig().set(path + ".owner", room.owner().toString());
            getConfig().set(path + ".members", room.members().stream().map(UUID::toString).toList());
        }
        saveConfig();
    }

    private Room at(Location location) {
        for (Room room : rooms.values()) {
            if (room.box().contains(location)) return room;
        }
        return null;
    }

    private boolean denied(Player player, Location location) {
        Room room = at(location);
        return room != null && !room.allows(player);
    }

    @Override
    public boolean onCommand(CommandSender sender, Command command, String label, String[] args) {
        if (!(sender instanceof Player player)) {
            sender.sendMessage("Run this command in game.");
            return true;
        }
        if (args.length == 0) return false;
        UUID id = player.getUniqueId();
        Location current = player.getLocation();
        String action = args[0].toLowerCase(Locale.ROOT);
        switch (action) {
            case "pos1", "pos2" -> {
                (action.equals("pos1") ? first : second).put(id, current);
                player.sendMessage(action + " saved at " + current.getBlockX() + ", "
                    + current.getBlockY() + ", " + current.getBlockZ());
            }
            case "list" -> player.sendMessage("Rooms: " + String.join(", ", rooms.keySet()));
            case "chunk", "create" -> {
                if (args.length != 2 || !args[1].matches("[a-zA-Z0-9_-]{1,24}")) return false;
                String name = args[1].toLowerCase(Locale.ROOT);
                World world = current.getWorld();
                Box box;
                if (action.equals("chunk")) {
                    int x = (current.getBlockX() >> 4) << 4;
                    int z = (current.getBlockZ() >> 4) << 4;
                    box = new Box(world.getUID(), x, world.getMinHeight(), z,
                        x + 15, world.getMaxHeight() - 1, z + 15);
                } else {
                    Location a = first.get(id);
                    Location b = second.get(id);
                    if (a == null || b == null || !a.getWorld().equals(b.getWorld())) {
                        player.sendMessage("Set pos1 and pos2 in the same world first.");
                        return true;
                    }
                    box = new Box(a.getWorld().getUID(),
                        Math.min(a.getBlockX(), b.getBlockX()), Math.min(a.getBlockY(), b.getBlockY()),
                        Math.min(a.getBlockZ(), b.getBlockZ()), Math.max(a.getBlockX(), b.getBlockX()),
                        Math.max(a.getBlockY(), b.getBlockY()), Math.max(a.getBlockZ(), b.getBlockZ()));
                }
                if (rooms.containsKey(name) || rooms.values().stream().anyMatch(room -> room.box().overlaps(box))) {
                    player.sendMessage("Room name already exists or area overlaps an existing room.");
                    return true;
                }
                Room room = new Room(box, id, new HashSet<>());
                rooms.put(name, room);
                saveRoom(name, room);
                player.sendMessage("Created room " + name);
            }
            case "trust", "remove" -> {
                if (args.length != (action.equals("trust") ? 3 : 2)) return false;
                String name = args[1].toLowerCase(Locale.ROOT);
                Room room = rooms.get(name);
                if (room == null || !room.owner().equals(id)) {
                    player.sendMessage("Only the room owner can do that.");
                    return true;
                }
                if (action.equals("remove")) {
                    rooms.remove(name);
                    saveRoom(name, null);
                    player.sendMessage("Removed room " + name);
                } else {
                    Player target = Bukkit.getPlayerExact(args[2]);
                    if (target == null) {
                        player.sendMessage("That player must be online.");
                        return true;
                    }
                    room.members().add(target.getUniqueId());
                    saveRoom(name, room);
                    player.sendMessage("Granted access to " + target.getName());
                }
            }
            default -> { return false; }
        }
        return true;
    }

    @EventHandler(ignoreCancelled = true)
    public void onMove(PlayerMoveEvent event) {
        Location to = event.getTo();
        Location from = event.getFrom();
        if (to != null && at(to) != at(from) && denied(event.getPlayer(), to)) {
            event.setCancelled(true);
        }
    }

    @EventHandler(ignoreCancelled = true)
    public void onTeleport(PlayerTeleportEvent event) {
        onMove(event);
    }

    @EventHandler(ignoreCancelled = true)
    public void onInteract(PlayerInteractEvent event) {
        Block block = event.getClickedBlock();
        if (block != null && denied(event.getPlayer(), block.getLocation())) event.setCancelled(true);
    }

    @EventHandler(ignoreCancelled = true)
    public void onInteractEntity(PlayerInteractEntityEvent event) {
        if (denied(event.getPlayer(), event.getRightClicked().getLocation())) event.setCancelled(true);
    }

    @EventHandler(ignoreCancelled = true)
    public void onBreak(BlockBreakEvent event) {
        if (denied(event.getPlayer(), event.getBlock().getLocation())) event.setCancelled(true);
    }

    @EventHandler(ignoreCancelled = true)
    public void onPlace(BlockPlaceEvent event) {
        if (denied(event.getPlayer(), event.getBlockPlaced().getLocation())) event.setCancelled(true);
    }

    @EventHandler(ignoreCancelled = true)
    public void onFlow(BlockFromToEvent event) {
        if (at(event.getBlock().getLocation()) != at(event.getToBlock().getLocation())) event.setCancelled(true);
    }

    private boolean pistonCrosses(Block piston, List<Block> blocks, BlockFace direction, Block head) {
        Room origin = at(piston.getLocation());
        return origin != at(head.getLocation()) || blocks.stream().anyMatch(block ->
            origin != at(block.getLocation()) || origin != at(block.getRelative(direction).getLocation()));
    }

    @EventHandler(ignoreCancelled = true)
    public void onExtend(BlockPistonExtendEvent event) {
        BlockFace direction = event.getDirection();
        if (pistonCrosses(event.getBlock(), event.getBlocks(), direction, event.getBlock().getRelative(direction))) {
            event.setCancelled(true);
        }
    }

    @EventHandler(ignoreCancelled = true)
    public void onRetract(BlockPistonRetractEvent event) {
        BlockFace direction = event.getDirection();
        if (pistonCrosses(event.getBlock(), event.getBlocks(), direction.getOppositeFace(),
            event.getBlock().getRelative(direction))) {
            event.setCancelled(true);
        }
    }

    @EventHandler(ignoreCancelled = true)
    public void onFertilize(BlockFertilizeEvent event) {
        Room origin = at(event.getBlock().getLocation());
        event.getBlocks().removeIf(block -> at(block.getLocation()) != origin);
    }

    @EventHandler(ignoreCancelled = true)
    public void onStructureGrow(StructureGrowEvent event) {
        Room origin = at(event.getLocation());
        if (event.getBlocks().stream().anyMatch(block -> at(block.getLocation()) != origin)) {
            event.setCancelled(true);
        }
    }

    @EventHandler(ignoreCancelled = true)
    public void onExplosion(EntityExplodeEvent event) {
        Room origin = at(event.getLocation());
        event.blockList().removeIf(block -> at(block.getLocation()) != origin);
    }

    @EventHandler(ignoreCancelled = true)
    public void onBlockExplosion(BlockExplodeEvent event) {
        Room origin = at(event.getBlock().getLocation());
        event.blockList().removeIf(block -> at(block.getLocation()) != origin);
    }
}

