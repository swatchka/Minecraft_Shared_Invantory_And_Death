using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RoomServerManager;

public sealed class WorldMeta
{
    public string Name { get; set; } = "";
    public string Seed { get; set; } = "";
    public string LevelType { get; set; } = "normal";
    public string Gamemode { get; set; } = "survival";
    public string Difficulty { get; set; } = "easy";
    public bool Hardcore { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public sealed class WorldInfo
{
    public string Name { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public bool IsActive { get; set; }
    public bool IsGenerated { get; set; }
    public long SizeBytes { get; set; }
    public DateTime LastModified { get; set; }
    public WorldMeta Meta { get; set; } = new();

    public string SizeText => IsGenerated
        ? (SizeBytes >= 1024 * 1024 ? $"{SizeBytes / (1024.0 * 1024.0):0.0} MB" : $"{Math.Max(1, SizeBytes / 1024.0):0} KB")
        : "미생성 (첫 시작 시 생성)";

    public string SummaryText
    {
        get
        {
            string typeLabel = Meta.LevelType switch
            {
                "flat" => "완전 평지",
                "large_biomes" => "큰 바이옴",
                "amplified" => "증폭",
                _ => "일반"
            };
            string modeLabel = Meta.Hardcore
                ? "하드코어"
                : Meta.Gamemode switch
                {
                    "creative" => "크리에이티브",
                    "adventure" => "모험",
                    _ => "서바이벌"
                };
            string diffLabel = Meta.Hardcore
                ? "어려움(고정)"
                : Meta.Difficulty switch
                {
                    "peaceful" => "평화로움",
                    "normal" => "보통",
                    "hard" => "어려움",
                    _ => "쉬움"
                };
            return $"{typeLabel} · {modeLabel} · {diffLabel} · {SizeText}";
        }
    }

    public string StatusBadgeText => IsActive ? "현재 선택됨" : (IsGenerated ? "준비됨" : "새 맵");
}

public sealed class WorldManager
{
    private static readonly Regex ValidNameRegex = new(@"^[a-zA-Z0-9_-]{1,32}$", RegexOptions.Compiled);
    private static readonly HashSet<string> ReservedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".paper", "cache", "config", "libraries", "logs", "plugins", "versions", "bundler", "crash-reports"
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string _projectRoot;
    private string ServerDir => Path.Combine(_projectRoot, "server");
    private string PropertiesPath => Path.Combine(ServerDir, "server.properties");
    private string MetaFilePath => Path.Combine(ServerDir, "worlds-meta.json");
    private string BackupsDir => Path.Combine(_projectRoot, "backups");

    public WorldManager(string projectRoot)
    {
        _projectRoot = projectRoot;
    }

    public static bool IsValidWorldName(string name)
    {
        return !string.IsNullOrWhiteSpace(name)
            && ValidNameRegex.IsMatch(name)
            && !ReservedFolders.Contains(name);
    }

    public string GetActiveWorldName()
    {
        var props = ReadProperties();
        if (props.TryGetValue("level-name", out string? val) && !string.IsNullOrWhiteSpace(val))
        {
            return val.Trim();
        }
        return "world";
    }

    public List<WorldInfo> ListWorlds()
    {
        Directory.CreateDirectory(ServerDir);
        string activeName = GetActiveWorldName();
        Dictionary<string, WorldMeta> metaMap = LoadMetaMap();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Discover existing world folders containing level.dat
        foreach (string dir in Directory.EnumerateDirectories(ServerDir))
        {
            string folderName = Path.GetFileName(dir);
            if (ReservedFolders.Contains(folderName)) continue;
            if (File.Exists(Path.Combine(dir, "level.dat")))
            {
                names.Add(folderName);
            }
        }

        // Include newly registered (not yet generated) maps from metadata + active level-name
        foreach (string key in metaMap.Keys)
        {
            if (IsValidWorldName(key)) names.Add(key);
        }
        if (IsValidWorldName(activeName))
        {
            names.Add(activeName);
        }

        var result = new List<WorldInfo>();
        foreach (string name in names)
        {
            string folder = Path.Combine(ServerDir, name);
            bool generated = File.Exists(Path.Combine(folder, "level.dat"));
            if (!metaMap.TryGetValue(name, out WorldMeta? meta))
            {
                meta = new WorldMeta { Name = name };
            }
            else
            {
                meta.Name = name;
            }

            long size = generated ? ComputeDirectorySize(folder) : 0;
            DateTime lastMod = generated
                ? File.GetLastWriteTime(Path.Combine(folder, "level.dat"))
                : meta.CreatedAt;

            result.Add(new WorldInfo
            {
                Name = name,
                FolderPath = folder,
                IsActive = name.Equals(activeName, StringComparison.OrdinalIgnoreCase),
                IsGenerated = generated,
                SizeBytes = size,
                LastModified = lastMod,
                Meta = meta
            });
        }

        return result
            .OrderByDescending(w => w.IsActive)
            .ThenByDescending(w => w.LastModified)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void SelectWorld(string worldName)
    {
        if (!IsValidWorldName(worldName))
            throw new ArgumentException("올바르지 않은 맵 이름입니다.");

        Dictionary<string, WorldMeta> metaMap = LoadMetaMap();
        if (!metaMap.TryGetValue(worldName, out WorldMeta? meta))
        {
            var props = ReadProperties();
            meta = new WorldMeta
            {
                Name = worldName,
                Gamemode = props.GetValueOrDefault("gamemode", "survival"),
                Difficulty = props.GetValueOrDefault("difficulty", "easy"),
                Hardcore = props.GetValueOrDefault("hardcore", "false").Equals("true", StringComparison.OrdinalIgnoreCase),
                LevelType = ExtractLevelType(props.GetValueOrDefault("level-type", @"minecraft\:normal")),
                Seed = props.GetValueOrDefault("level-seed", "")
            };
            metaMap[worldName] = meta;
            SaveMetaMap(metaMap);
        }

        string effectiveGamemode = meta.Hardcore ? "survival" : meta.Gamemode;
        string effectiveDifficulty = meta.Hardcore ? "hard" : meta.Difficulty;

        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["level-name"] = worldName,
            ["gamemode"] = effectiveGamemode,
            ["difficulty"] = effectiveDifficulty,
            ["hardcore"] = meta.Hardcore ? "true" : "false",
            ["level-seed"] = meta.Seed,
            ["level-type"] = FormatLevelTypeProperty(meta.LevelType)
        };

        UpdateProperties(updates);
    }

    public void CreateWorld(WorldMeta meta, bool selectImmediately = true)
    {
        string name = meta.Name.Trim();
        if (!IsValidWorldName(name))
            throw new ArgumentException("맵 이름은 영문, 숫자, 밑줄(_), 하이픈(-)만 1~32자로 입력해 주세요.");

        string folder = Path.Combine(ServerDir, name);
        Dictionary<string, WorldMeta> metaMap = LoadMetaMap();
        if (Directory.Exists(folder) || metaMap.ContainsKey(name))
            throw new InvalidOperationException($"'{name}' 이름의 맵이 이미 존재합니다.");

        meta.Name = name;
        if (meta.Hardcore)
        {
            meta.Gamemode = "survival";
            meta.Difficulty = "hard";
        }
        meta.CreatedAt = DateTime.Now;
        metaMap[name] = meta;
        SaveMetaMap(metaMap);

        if (selectImmediately)
        {
            SelectWorld(name);
        }
    }

    public void ImportWorld(string sourceFolder, string targetName, string gamemode, string difficulty, bool hardcore = false, bool selectImmediately = true)
    {
        string name = targetName.Trim();
        if (!IsValidWorldName(name))
            throw new ArgumentException("맵 이름은 영문, 숫자, 밑줄(_), 하이픈(-)만 1~32자로 입력해 주세요.");

        if (!Directory.Exists(sourceFolder) || !File.Exists(Path.Combine(sourceFolder, "level.dat")))
            throw new InvalidOperationException("선택한 폴더에 level.dat 파일이 없습니다. 올바른 마인크래프트 월드 폴더를 선택해 주세요.");

        string destFolder = Path.Combine(ServerDir, name);
        if (Directory.Exists(destFolder))
            throw new InvalidOperationException($"'{name}' 이름의 맵 폴더가 이미 존재합니다.");

        CopyDirectory(sourceFolder, destFolder);

        Dictionary<string, WorldMeta> metaMap = LoadMetaMap();
        metaMap[name] = new WorldMeta
        {
            Name = name,
            Gamemode = hardcore ? "survival" : gamemode,
            Difficulty = hardcore ? "hard" : difficulty,
            Hardcore = hardcore,
            LevelType = "normal",
            Note = $"가져온 맵 ({Path.GetFileName(sourceFolder)})",
            CreatedAt = DateTime.Now
        };
        SaveMetaMap(metaMap);

        if (selectImmediately)
        {
            SelectWorld(name);
        }
    }

    public string BackupWorld(string worldName)
    {
        string folder = Path.Combine(ServerDir, worldName);
        if (!Directory.Exists(folder) || !File.Exists(Path.Combine(folder, "level.dat")))
            throw new InvalidOperationException("아직 생성되지 않은 맵은 백업할 수 없습니다.");

        Directory.CreateDirectory(BackupsDir);
        string zipName = $"{worldName}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
        string zipPath = Path.Combine(BackupsDir, zipName);

        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                    continue;
                string relPath = Path.GetRelativePath(folder, file);
                archive.CreateEntryFromFile(file, relPath, CompressionLevel.Optimal);
            }
        }

        return zipPath;
    }

    public void DeleteWorld(string worldName)
    {
        if (!IsValidWorldName(worldName))
            throw new ArgumentException("올바르지 않은 맵 이름입니다.");

        string folder = Path.Combine(ServerDir, worldName);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        // Also remove legacy Paper nether/end sibling folders if present
        foreach (string suffix in new[] { "_nether", "_the_end" })
        {
            string sibling = Path.Combine(ServerDir, worldName + suffix);
            if (Directory.Exists(sibling))
            {
                Directory.Delete(sibling, recursive: true);
            }
        }

        Dictionary<string, WorldMeta> metaMap = LoadMetaMap();
        metaMap.Remove(worldName);
        SaveMetaMap(metaMap);

        if (GetActiveWorldName().Equals(worldName, StringComparison.OrdinalIgnoreCase))
        {
            List<WorldInfo> remaining = ListWorlds();
            string fallback = remaining.FirstOrDefault()?.Name ?? "world";
            UpdateProperties(new Dictionary<string, string> { ["level-name"] = fallback });
        }
    }

    public void UpdateWorldSettings(string worldName, string gamemode, string difficulty, bool hardcore)
    {
        Dictionary<string, WorldMeta> metaMap = LoadMetaMap();
        if (!metaMap.TryGetValue(worldName, out WorldMeta? meta))
        {
            meta = new WorldMeta { Name = worldName };
            metaMap[worldName] = meta;
        }
        meta.Hardcore = hardcore;
        meta.Gamemode = hardcore ? "survival" : gamemode;
        meta.Difficulty = hardcore ? "hard" : difficulty;
        SaveMetaMap(metaMap);

        if (GetActiveWorldName().Equals(worldName, StringComparison.OrdinalIgnoreCase))
        {
            UpdateProperties(new Dictionary<string, string>
            {
                ["gamemode"] = meta.Gamemode,
                ["difficulty"] = meta.Difficulty,
                ["hardcore"] = meta.Hardcore ? "true" : "false"
            });
        }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectory(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
        }
    }

    private static long ComputeDirectorySize(string dir)
    {
        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private Dictionary<string, WorldMeta> LoadMetaMap()
    {
        if (!File.Exists(MetaFilePath)) return new Dictionary<string, WorldMeta>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string json = File.ReadAllText(MetaFilePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<WorldMeta>>(json) ?? new List<WorldMeta>();
            var map = new Dictionary<string, WorldMeta>(StringComparer.OrdinalIgnoreCase);
            foreach (WorldMeta m in list)
            {
                if (!string.IsNullOrWhiteSpace(m.Name)) map[m.Name] = m;
            }
            return map;
        }
        catch
        {
            return new Dictionary<string, WorldMeta>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveMetaMap(Dictionary<string, WorldMeta> map)
    {
        Directory.CreateDirectory(ServerDir);
        string json = JsonSerializer.Serialize(map.Values.OrderBy(m => m.Name).ToList(), JsonOpts);
        File.WriteAllText(MetaFilePath, json, new UTF8Encoding(false));
    }

    private Dictionary<string, string> ReadProperties()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(PropertiesPath)) return dict;
        try
        {
            using var fs = new FileStream(PropertiesPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            while (reader.ReadLine() is { } raw)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                dict[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        }
        catch { }
        return dict;
    }

    private void UpdateProperties(Dictionary<string, string> updates)
    {
        if (!File.Exists(PropertiesPath)) return;

        var lines = new List<string>();
        using (var fs = new FileStream(PropertiesPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs, Encoding.UTF8))
        {
            while (reader.ReadLine() is { } line) lines.Add(line);
        }

        var remaining = new Dictionary<string, string>(updates, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            int eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;
            string key = trimmed[..eq].Trim();
            if (remaining.TryGetValue(key, out string? newValue))
            {
                lines[i] = $"{key}={newValue}";
                remaining.Remove(key);
            }
        }

        foreach (var kv in remaining)
        {
            lines.Add($"{kv.Key}={kv.Value}");
        }

        File.WriteAllLines(PropertiesPath, lines, new UTF8Encoding(false));
    }

    private static string FormatLevelTypeProperty(string levelType) => levelType switch
    {
        "flat" => @"minecraft\:flat",
        "large_biomes" => @"minecraft\:large_biomes",
        "amplified" => @"minecraft\:amplified",
        _ => @"minecraft\:normal"
    };

    private static string ExtractLevelType(string propValue)
    {
        string normalized = propValue.Replace("\\:", ":").ToLowerInvariant();
        if (normalized.Contains("flat")) return "flat";
        if (normalized.Contains("large_biomes")) return "large_biomes";
        if (normalized.Contains("amplified")) return "amplified";
        return "normal";
    }
}
