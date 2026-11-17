using System.Text;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// Renumbers a plugin's own records into the light-plugin range, rewrites every reference to them
/// (inside the plugin and in every plugin that has it as a master), renames loose FaceGen files keyed
/// by form ID, and sets the ESL flag. Works in place.
///
/// Mutagen rewrites the reference fields; record headers and group labels are renumbered by
/// <see cref="BinaryRenumber"/>, because Mutagen's remove-and-duplicate does not move placed references
/// inside cells.
///
/// Things outside plugin records that can hold the old IDs are checked first and stop the run, because
/// they cannot be rewritten safely: compiled scripts or config files that name the plugin (they may call
/// GetFormFromFile with a fixed ID), FaceGen packed in a BA2, and localized plugins.
///
/// Range: 0x800-0xFFF (vanilla light range) when the records fit (2048), otherwise 0x001-0xFFF, which
/// Fallout 4 VR loads only with Daytripper4's ExtendedFormRange enabled.
/// </summary>
public static class Compactor
{
    private const uint LightMin = 0x800;
    private const uint ExtendedMin = 0x001;
    private const uint LightMax = 0xFFF;

    private static readonly string[] ConfigExtensions = { ".ini", ".json", ".toml", ".txt", ".yaml", ".yml", ".xml", ".csv" };

    public static int Run(string pluginPath, IReadOnlyList<Mo2Profile> profiles, bool checkOnly, string? mapPath = null)
    {
        pluginPath = Path.GetFullPath(pluginPath);
        var name = Path.GetFileName(pluginPath);
        var modDir = Path.GetDirectoryName(pluginPath)!;
        var mod = Fallout4Mod.CreateFromBinary(new ModPath(pluginPath), Fallout4Release.Fallout4);

        var own = mod.EnumerateMajorRecords().Where(r => r.FormKey.ModKey == mod.ModKey).ToList();
        var extended = own.Count > LightMax - LightMin + 1;
        var min = extended ? ExtendedMin : LightMin;
        Console.WriteLine($"{name}: {own.Count} new records, ESL flag {(mod.IsSmallMaster ? "set" : "not set")}");
        if (own.Count > LightMax - ExtendedMin + 1)
        {
            Console.WriteLine($"  cannot be light: {own.Count} new records, the light range holds {LightMax - ExtendedMin + 1}");
            return 2;
        }
        var toMove = own.Where(r => r.FormKey.ID < min || r.FormKey.ID > LightMax).Select(r => r.FormKey).ToList();
        if (toMove.Count == 0 && mod.IsSmallMaster)
        {
            Console.WriteLine("  already light, nothing to do");
            return 0;
        }

        // profiles sharing mod folders: a dependent enabled in any of them is fixed once
        var dependents = profiles.SelectMany(p => FindDependents(p, pluginPath, name))
            .DistinctBy(Path.GetFullPath, StringComparer.OrdinalIgnoreCase).ToList();
        var blockers = FindBlockers(mod, name, modDir, out var faceGen);
        Console.WriteLine($"  records to renumber: {toMove.Count}; range {min:X3}-{LightMax:X3}{(extended ? " (needs Daytripper4 ExtendedFormRange)" : "")}");
        Console.WriteLine($"  dependents: {(dependents.Count == 0 ? "none" : string.Join(", ", dependents))}{(profiles.Count == 0 ? " (no MO2 profile given, not searched)" : "")}");
        Console.WriteLine($"  loose FaceGen files to rename: {faceGen.Count}");
        foreach (var b in blockers)
            Console.WriteLine($"  BLOCKER: {b}");
        if (blockers.Count > 0)
            return 3;
        if (checkOnly)
            return 0;
        if (toMove.Count == 0)
        {
            // every ID already fits: only the header flag changes, the rest of the file stays byte-identical
            BinaryRenumber.SetLightFlag(pluginPath);
            Console.WriteLine("  done: IDs already in range, ESL flag set");
            return 0;
        }

        // new IDs: lowest free numbers in the range, skipping IDs kept by records already inside it
        var kept = own.Select(r => r.FormKey.ID).Where(id => id >= min && id <= LightMax).ToHashSet();
        var mapping = new Dictionary<FormKey, FormKey>();
        var next = min;
        foreach (var key in toMove)
        {
            while (kept.Contains(next))
                next++;
            mapping[key] = new FormKey(mod.ModKey, next++);
        }

        // references first (Mutagen knows every reference field), then record headers and group labels
        // byte by byte; the light flag is set by the byte pass, after Mutagen has written the old IDs
        var ids = mapping.ToDictionary(kv => kv.Key.ID, kv => kv.Value.ID);
        var leftovers = new List<string>();
        mod.RemapLinks(mapping);
        mod.IsSmallMaster = false;
        Write(mod, pluginPath, extended);
        leftovers.AddRange(BinaryRenumber.Apply(pluginPath, PluginHeader.Masters(pluginPath).Count, ids, setLightFlag: true)
            .Select(l => $"{name}: {l}"));

        foreach (var dep in dependents)
        {
            var d = Fallout4Mod.CreateFromBinary(new ModPath(dep), Fallout4Release.Fallout4);
            d.RemapLinks(mapping);
            Write(d, dep, lowerRange: false);
            // the index as written to disk, which is what the byte pass edits
            var index = PluginHeader.Masters(dep).ToList().FindIndex(m => m.Equals(name, StringComparison.OrdinalIgnoreCase));
            leftovers.AddRange(BinaryRenumber.Apply(dep, index, ids, setLightFlag: false).Select(l => $"{Path.GetFileName(dep)}: {l}"));
        }
        foreach (var l in leftovers)
            Console.WriteLine($"  OLD ID LEFT (field unknown to Mutagen): {l}");
        foreach (var (file, id) in faceGen)
        {
            var key = new FormKey(mod.ModKey, id);
            if (!mapping.TryGetValue(key, out var to))
                continue;
            var target = Path.Combine(Path.GetDirectoryName(file)!, $"{to.ID:X8}{Path.GetFileName(file)[8..]}");
            File.Move(file, target);
        }

        var verified = Verify(pluginPath, dependents, mapping, own.Count, min);
        var ok = verified && leftovers.Count == 0;
        // the old -> new local IDs, for files outside plugins that name the plugin's forms by ID (patch files,
        // RobCo Patcher lines) and are rewritten by the caller
        if (ok && mapPath != null)
            File.WriteAllLines(mapPath, mapping.OrderBy(kv => kv.Key.ID).Select(kv => $"{kv.Key.ID:X6} {kv.Value.ID:X6}"));
        return ok ? 0 : 4;
    }

    /// <summary>
    /// Applies earlier compactions to one dependent: for each compacted master and its map (old and new local IDs,
    /// as compact --map writes), every link and record of the dependent that names an old ID gets the new one. Used
    /// when a dependent is restored from its source while its masters stay compacted. A dependent with no old ID
    /// left is not written.
    /// </summary>
    public static int RemapDependent(string dependentPath, IReadOnlyList<(string Master, string MapPath)> maps)
    {
        dependentPath = Path.GetFullPath(dependentPath);
        var name = Path.GetFileName(dependentPath);
        var masters = PluginHeader.Masters(dependentPath).ToList();
        var mapping = new Dictionary<FormKey, FormKey>();
        var idsByMaster = new List<(string Master, Dictionary<uint, uint> Ids)>();
        foreach (var (master, mapPath) in maps)
        {
            if (!masters.Contains(master, StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine($"{name}: {master} is not one of its masters");
                return 2;
            }
            var key = ModKey.FromFileName(master);
            var ids = File.ReadLines(mapPath).Where(l => l.Trim().Length > 0).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .ToDictionary(p => Convert.ToUInt32(p[0], 16), p => Convert.ToUInt32(p[1], 16));
            foreach (var (from, to) in ids)
                mapping[new FormKey(key, from)] = new FormKey(key, to);
            idsByMaster.Add((master, ids));
        }

        int Stale()
        {
            using var m = Fallout4Mod.CreateFromBinaryOverlay(new ModPath(dependentPath), Fallout4Release.Fallout4);
            return m.EnumerateMajorRecords().SelectMany(r => r.EnumerateFormLinks().Select(l => l.FormKey).Append(r.FormKey)).Count(mapping.ContainsKey);
        }
        var before = Stale();
        if (before == 0)
        {
            Console.WriteLine($"{name}: no old IDs, nothing to do");
            return 0;
        }
        var mod = Fallout4Mod.CreateFromBinary(new ModPath(dependentPath), Fallout4Release.Fallout4);
        mod.RemapLinks(mapping);
        Write(mod, dependentPath, lowerRange: false);
        var leftovers = new List<string>();
        foreach (var (master, ids) in idsByMaster)
        {
            var index = PluginHeader.Masters(dependentPath).ToList().FindIndex(m => m.Equals(master, StringComparison.OrdinalIgnoreCase));
            leftovers.AddRange(BinaryRenumber.Apply(dependentPath, index, ids, setLightFlag: false));
        }
        foreach (var l in leftovers)
            Console.WriteLine($"  OLD ID LEFT (field unknown to Mutagen): {name}: {l}");
        var after = Stale();
        if (after > 0)
            Console.WriteLine($"  VERIFY: {name} still has {after} links to old form IDs");
        Console.WriteLine($"{name}: {before} old links remapped through {string.Join(", ", maps.Select(m => m.Master))}{(after == 0 && leftovers.Count == 0 ? ", verified" : "")}");
        return after == 0 && leftovers.Count == 0 ? 0 : 4;
    }

    private static void Write(Fallout4Mod mod, string path, bool lowerRange)
    {
        var tmp = path + ".plugin_tools.tmp";
        mod.WriteToBinary(tmp, new BinaryWriteParameters
        {
            ModKey = ModKeyOption.NoCheck,
            // keep the master list exactly as it was, content and order
            MastersListContent = MastersListContentOption.NoCheck,
            MastersListOrdering = new MastersListOrderingByLoadOrder(mod.ModHeader.MasterReferences.Select(m => m.Master).ToList()),
            MinimumFormID = lowerRange ? new ForceLowerFormIdRangeOption() : new AutomaticLowerFormIdRangeOption(),
            LowerRangeDisallowedHandler = lowerRange ? new NoCheckIfLowerRangeDisallowed() : new AddPlaceholderMasterIfLowerRangeDisallowed(),
        });
        File.Move(tmp, path, overwrite: true);
    }

    private static List<string> FindDependents(Mo2Profile mo2, string pluginPath, string name) =>
        mo2.AllModPluginFiles()
            .Where(f => !Path.GetFullPath(f).Equals(pluginPath, StringComparison.OrdinalIgnoreCase))
            .Where(f => PluginHeader.Masters(f).Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToList();

    private static List<string> FindBlockers(IFallout4ModGetter mod, string name, string modDir, out List<(string File, uint Id)> faceGen)
    {
        var blockers = new List<string>();
        faceGen = new List<(string, uint)>();
        if (mod.ModHeader.Flags.HasFlag(Fallout4ModHeader.HeaderFlag.Localized))
            blockers.Add("localized plugin (strings files)");

        var needle = Encoding.Latin1.GetBytes(name.ToLowerInvariant());
        var faceDirs = new[]
        {
            $@"meshes\actors\character\facegendata\facegeom\{name}\".ToLowerInvariant(),
            $@"textures\actors\character\facecustomization\{name}\".ToLowerInvariant(),
        };

        foreach (var file in Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(modDir, file);
            var low = rel.ToLowerInvariant();
            var ext = Path.GetExtension(low);
            if (ext == ".pex" && Contains(File.ReadAllBytes(file), needle))
                blockers.Add($"script {rel} names {name}");
            else if (ConfigExtensions.Contains(ext) && low != "meta.ini" && Contains(File.ReadAllBytes(file), needle))
                blockers.Add($"config {rel} names {name}");
            else if (faceDirs.Any(low.StartsWith) && Path.GetFileName(rel).Length >= 8
                     && uint.TryParse(Path.GetFileName(rel)[..8], System.Globalization.NumberStyles.HexNumber, null, out var id))
                faceGen.Add((file, id & 0xFFFFFF));
            else if (ext == ".ba2" && Path.GetDirectoryName(rel) is "")
            {
                using var ba2 = new Ba2Reader(file);
                foreach (var entry in ba2.Names)
                {
                    var e = entry.ToLowerInvariant();
                    if (faceDirs.Any(e.StartsWith))
                        blockers.Add($"FaceGen packed in {rel}: {entry}");
                    else if (ba2.IsGeneral && (e.EndsWith(".pex") || ConfigExtensions.Contains(Path.GetExtension(e)))
                             && Contains(ba2.Read(entry), needle))
                        blockers.Add($"{rel}: {entry} names {name}");
                }
            }
        }
        return blockers;
    }

    private static bool Contains(byte[] data, byte[] lowerNeedle)
    {
        for (var i = 0; i + lowerNeedle.Length <= data.Length; i++)
        {
            var j = 0;
            while (j < lowerNeedle.Length && char.ToLowerInvariant((char)data[i + j]) == lowerNeedle[j])
                j++;
            if (j == lowerNeedle.Length)
                return true;
        }
        return false;
    }

    /// <summary>Re-reads what was written: same record count, all own records in range, ESL flag set,
    /// and no link left pointing at an old form key in the plugin or its dependents.</summary>
    private static bool Verify(string pluginPath, IEnumerable<string> dependents, IReadOnlyDictionary<FormKey, FormKey> mapping, int ownCount, uint min)
    {
        var ok = true;
        using var mod = Fallout4Mod.CreateFromBinaryOverlay(new ModPath(pluginPath), Fallout4Release.Fallout4);
        var own = mod.EnumerateMajorRecords().Where(r => r.FormKey.ModKey == mod.ModKey).ToList();
        if (own.Count != ownCount)
            ok = Fail($"record count changed: {ownCount} -> {own.Count}");
        if (own.Any(r => r.FormKey.ID < min || r.FormKey.ID > LightMax))
            ok = Fail("records left outside the light range");
        if (!mod.IsSmallMaster)
            ok = Fail("ESL flag not set");
        foreach (var path in dependents.Prepend(pluginPath))
        {
            using var m = Fallout4Mod.CreateFromBinaryOverlay(new ModPath(path), Fallout4Release.Fallout4);
            var stale = m.EnumerateMajorRecords().SelectMany(r => r.EnumerateFormLinks().Select(l => l.FormKey).Append(r.FormKey))
                .Count(mapping.ContainsKey);
            if (stale > 0)
                ok = Fail($"{Path.GetFileName(path)} still has {stale} links to old form IDs");
        }
        Console.WriteLine(ok ? $"  done: {mapping.Count} records renumbered, verified" : "  VERIFY FAILED");
        return ok;
    }

    private static bool Fail(string message)
    {
        Console.WriteLine($"  VERIFY: {message}");
        return false;
    }
}
