using System.Text;

namespace PluginTools;

/// <summary>
/// An MO2 instance and profile as the game sees it: the active plugin load order and, for every
/// plugin, the file that wins in MO2's virtual Data folder (overwrite, then enabled mods from the
/// highest priority down, then the real game Data folder).
/// </summary>
public sealed class Mo2Profile
{
    // The engine loads these before plugins.txt; plugins.txt usually omits them.
    private static readonly string[] ImplicitMasters =
    {
        "Fallout4.esm", "Fallout4_VR.esm", "DLCRobot.esm", "DLCworkshop01.esm", "DLCCoast.esm",
        "DLCworkshop02.esm", "DLCworkshop03.esm", "DLCNukaWorld.esm",
    };

    public required string Root { get; init; }
    public required string ProfileDir { get; init; }
    public required string GameData { get; init; }
    public required IReadOnlyList<string> SearchDirsByPriority { get; init; }
    public required IReadOnlyList<string> LoadOrder { get; init; }

    public static Mo2Profile Load(string root, string? profileName, IReadOnlyCollection<string>? ignore = null)
    {
        var ini = ReadIni(Path.Combine(root, "ModOrganizer.ini"));
        string Get(string key) => ini.TryGetValue(key, out var v) ? v : "";
        var gamePath = Get("General/gamePath");
        if (gamePath.Length == 0)
            throw new InvalidDataException($"ModOrganizer.ini in {root} has no gamePath");
        profileName ??= Get("General/selected_profile");
        var profileDir = Path.Combine(root, "profiles", profileName);
        var modsDir = Get("Settings/mod_directory").Replace("%BASE_DIR%", root);
        if (modsDir.Length == 0)
            modsDir = Path.Combine(root, "mods");
        var overwrite = Get("Settings/overwrite_directory").Replace("%BASE_DIR%", root);
        if (overwrite.Length == 0)
            overwrite = Path.Combine(root, "overwrite");

        // modlist.txt lists the highest priority mod first
        var dirs = new List<string> { overwrite };
        foreach (var line in File.ReadAllLines(Path.Combine(profileDir, "modlist.txt"), Encoding.UTF8))
            if (line.StartsWith('+') && !line.EndsWith("_separator"))
                dirs.Add(Path.Combine(modsDir, line[1..]));

        var gameData = Path.Combine(gamePath, "Data");
        var active = File.ReadAllLines(Path.Combine(profileDir, "plugins.txt"), Encoding.UTF8)
            .Where(l => l.StartsWith('*')).Select(l => l[1..].Trim()).ToList();
        var order = ImplicitMasters
            .Where(m => File.Exists(Path.Combine(gameData, m)) && !active.Contains(m, StringComparer.OrdinalIgnoreCase))
            .Concat(active).Where(p => ignore?.Contains(p, StringComparer.OrdinalIgnoreCase) != true).ToList();
        return new Mo2Profile { Root = root, ProfileDir = profileDir, GameData = gameData, SearchDirsByPriority = dirs, LoadOrder = order };
    }

    /// <summary>The winning file for a plugin name, or null when no source has it.</summary>
    public string? Resolve(string plugin)
    {
        foreach (var dir in SearchDirsByPriority)
        {
            var p = Path.Combine(dir, plugin);
            if (File.Exists(p))
                return p;
        }
        var g = Path.Combine(GameData, plugin);
        return File.Exists(g) ? g : null;
    }

    /// <summary>Every plugin file at the root of an enabled mod or the overwrite folder.</summary>
    public IEnumerable<string> AllModPluginFiles() =>
        SearchDirsByPriority.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d))
            .Where(f => PluginHeader.IsPluginFile(f));

    // Qt-style ini: "[Section]" then "key=value"; values may be "@ByteArray(...)" with doubled backslashes.
    private static Dictionary<string, string> ReadIni(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var section = "";
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var value = line[(eq + 1)..];
            if (value.StartsWith("@ByteArray(") && value.EndsWith(')'))
                value = value["@ByteArray(".Length..^1];
            result[$"{section}/{line[..eq]}"] = value.Replace(@"\\", @"\");
        }
        return result;
    }
}
