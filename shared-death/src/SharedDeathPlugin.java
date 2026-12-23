package shareddeath;

import java.util.*;
import net.kyori.adventure.text.Component;
import net.kyori.adventure.text.format.NamedTextColor;
import org.bukkit.*;
import org.bukkit.command.*;
import org.bukkit.entity.Player;
import org.bukkit.event.*;
import org.bukkit.event.entity.PlayerDeathEvent;
import org.bukkit.plugin.java.JavaPlugin;

public final class SharedDeathPlugin extends JavaPlugin implements Listener, TabCompleter {
    private boolean enabled;
    private final Map<UUID, String> linkedCauseByVictim = new HashMap<>();

    @Override
    public void onEnable() {
        if (!getConfig().contains("enabled")) {
            getConfig().set("enabled", true);
            saveConfig();
        }
        enabled = getConfig().getBoolean("enabled", true);
        getServer().getPluginManager().registerEvents(this, this);
        PluginCommand cmd = getCommand("shareddeath");
        if (cmd != null) {
            cmd.setTabCompleter(this);
        }
        getLogger().info("SharedDeath enabled=" + enabled);
    }

    @EventHandler(priority = EventPriority.HIGHEST, ignoreCancelled = true)
    public void onPlayerDeath(PlayerDeathEvent event) {
        if (!enabled) return;

        Player fallen = event.getEntity();
        String triggerName = linkedCauseByVictim.remove(fallen.getUniqueId());
        if (triggerName != null) {
            event.deathMessage(null);
            return;
        }

        List<Player> targets = new ArrayList<>();
        for (Player other : Bukkit.getOnlinePlayers()) {
            if (other.getUniqueId().equals(fallen.getUniqueId())) continue;
            if (other.isDead()) continue;
            GameMode gm = other.getGameMode();
            if (gm == GameMode.SPECTATOR || gm == GameMode.CREATIVE) continue;
            targets.add(other);
        }

        if (targets.isEmpty()) return;

        for (Player target : targets) {
            linkedCauseByVictim.put(target.getUniqueId(), fallen.getName());
            try {
                target.setHealth(0.0);
            } finally {
                linkedCauseByVictim.remove(target.getUniqueId());
            }
        }
    }

    @Override
    public boolean onCommand(CommandSender sender, Command command, String label, String[] args) {
        if (args.length == 0 || args[0].equalsIgnoreCase("status")) {
            sender.sendMessage(Component.text(
                "[목숨 공유] 현재 상태: " + (enabled ? "ON (한 명 죽으면 전원 사망)" : "OFF"),
                enabled ? NamedTextColor.GREEN : NamedTextColor.GRAY
            ));
            return true;
        }

        String action = args[0].toLowerCase(Locale.ROOT);
        if (action.equals("on") || action.equals("off")) {
            enabled = action.equals("on");
            getConfig().set("enabled", enabled);
            saveConfig();
            Bukkit.broadcast(Component.text(
                "[목숨 공유] 기능이 " + (enabled ? "켜졌습니다! (한 명이 죽으면 전원 사망)" : "꺼졌습니다."),
                enabled ? NamedTextColor.RED : NamedTextColor.YELLOW
            ));
            return true;
        }
        return false;
    }

    @Override
    public List<String> onTabComplete(CommandSender sender, Command command, String alias, String[] args) {
        if (args.length == 1) {
            String prefix = args[0].toLowerCase(Locale.ROOT);
            return List.of("on", "off", "status").stream()
                .filter(s -> s.startsWith(prefix))
                .toList();
        }
        return List.of();
    }
}
