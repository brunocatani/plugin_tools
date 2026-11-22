using System.Collections;
using System.Reflection;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// Builds one ESL-flagged patch that merges records of the chosen types edited by two or more plugins,
/// field by field, so the last plugin no longer silently discards the others' changes.
///
/// Every version is compared with its parent: the latest earlier version from one of its own masters
/// (the version its author saw), else the defining plugin's. A top-level field the plugin changed
/// against its parent is taken from it; later plugins win when several changed the same field. Lists
/// of form links (music tracks, keyword-mapped sounds) are merged as sets of additions and removals
/// instead, so two plugins that each add tracks both keep them. Other lists are taken whole: sound
/// file lists are replacements, and conditions and ordered data carry meaning in their order.
///
/// Inputs are the active plugins before the plugin given by --before, so that plugin and everything
/// after it still win over the patch. A previous copy of the patch is excluded from the inputs.
/// </summary>
public static class RecordMerge
{
    // record signature -> getter interface the overlays are enumerated by
    private static readonly Dictionary<string, Type> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SNDR"] = typeof(ISoundDescriptorGetter),
        ["SOPM"] = typeof(ISoundOutputModelGetter),
        ["KSSM"] = typeof(ISoundKeywordMappingGetter),
        ["SNCT"] = typeof(ISoundCategoryGetter),
        ["ASPC"] = typeof(IAcousticSpaceGetter),
        ["REVB"] = typeof(IReverbParametersGetter),
        ["AECH"] = typeof(IAudioEffectChainGetter),
        ["MUSC"] = typeof(IMusicTypeGetter),
        ["MUST"] = typeof(IMusicTrackGetter),
        ["EXPL"] = typeof(IExplosionGetter),
        ["IPCT"] = typeof(IImpactGetter),
        ["IPDS"] = typeof(IImpactDataSetGetter),
        ["REGN"] = typeof(IRegionGetter),
        // guns: a reanimation mod's animation keyword and a randomizer's templates both survive (the keyword list
        // merges, the templates come from the last plugin that changed them)
        ["WEAP"] = typeof(IWeaponGetter),
        // furniture: a survival mod's keywords and markers and a power armor mod's conditions both survive
        ["FURN"] = typeof(IFurnitureGetter),
    };

    // bookkeeping fields: the winner's values are kept; the flag views duplicate MajorRecordFlagsRaw
    private static readonly HashSet<string> Skipped = new()
    {
        nameof(IMajorRecord.FormKey), nameof(IMajorRecord.IsCompressed), nameof(IMajorRecord.IsDeleted),
        nameof(IMajorRecord.VersionControl), nameof(IFallout4MajorRecord.FormVersion), nameof(IFallout4MajorRecord.Version2),
        nameof(IFallout4MajorRecord.Fallout4MajorRecordFlags),
    };

    public static IReadOnlyCollection<string> Signatures => Types.Keys;

    public static int Run(Mo2Profile mo2, string before, string outPath, IReadOnlyList<string> signatures)
    {
        var unknown = signatures.Where(s => !Types.ContainsKey(s)).ToList();
        if (unknown.Count > 0)
        {
            Console.WriteLine($"unsupported record types: {string.Join(", ", unknown)}; supported: {string.Join(", ", Types.Keys)}");
            return 2;
        }
        var outName = Path.GetFileName(outPath);
        var stop = mo2.LoadOrder.ToList().FindIndex(p => p.Equals(before, StringComparison.OrdinalIgnoreCase));
        if (stop < 0)
        {
            Console.WriteLine($"{before} is not an active plugin in {mo2.ProfileDir}");
            return 2;
        }
        var names = mo2.LoadOrder.Take(stop).Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }

        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var masters = mods.Select(m => m.ModHeader.MasterReferences.Select(r => r.Master).ToHashSet()).ToList();
            var keys = mods.Select(m => m.ModKey).ToList();
            Console.WriteLine($"inputs: {mods.Count} plugins, {names[0]} .. {names[^1]}; patch loads before {before}");

            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools merge-records";
            foreach (var sig in signatures)
                Console.WriteLine($"{sig.ToUpperInvariant()}: {MergeType(mods, masters, keys, Types[sig], patch)}");

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            patch.WriteToBinary(outPath, new BinaryWriteParameters
            {
                MastersListOrdering = new MastersListOrderingByLoadOrder(keys),
            });
            Console.WriteLine($"written {outPath}: {patch.EnumerateMajorRecords().Count()} records, {PluginHeader.Masters(outPath).Count} masters");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }

    private static string MergeType(List<IFallout4ModDisposableGetter> mods, List<HashSet<ModKey>> masters, List<ModKey> keys, Type type, Fallout4Mod patch)
    {
        var versions = new Dictionary<FormKey, List<(int Index, IMajorRecordGetter Record)>>();
        for (var i = 0; i < mods.Count; i++)
            foreach (var r in mods[i].EnumerateMajorRecords(type))
            {
                if (!versions.TryGetValue(r.FormKey, out var list))
                    versions[r.FormKey] = list = new List<(int, IMajorRecordGetter)>();
                list.Add((i, r));
            }

        int conflicted = 0, written = 0;
        foreach (var (formKey, list) in versions)
        {
            var defIndex = list.FindIndex(v => keys[v.Index] == formKey.ModKey);
            if (defIndex < 0 || list.Count - defIndex - 1 < 2)
                continue;
            conflicted++;
            var chain = list.Skip(defIndex).Select(v => (v.Index, Record: v.Record.DeepCopy())).ToList();
            var result = Merge(chain, masters, keys, out var contributors, out var added, out var removed);
            var winner = chain[^1].Record;
            if (SameFields(result, winner))
                continue;
            patch.GetTopLevelGroup(result.GetType()).SetUntyped(result);
            written++;
            var lists = added + removed > 0 ? $", list entries +{added} -{removed}" : "";
            Console.WriteLine($"  {result.EditorID ?? "(no editor ID)"} [{formKey}]: changes from {string.Join(", ", contributors.Select(c => keys[c].FileName))}{lists}");
        }
        return $"{conflicted} edited by 2+ plugins, {written} merged into the patch, {conflicted - written} already correct in the last plugin";
    }

    private static MajorRecord Merge(List<(int Index, MajorRecord Record)> chain, List<HashSet<ModKey>> masters, List<ModKey> keys,
        out List<int> contributors, out int added, out int removed)
    {
        var result = chain[0].Record.DeepCopy();
        var props = Fields(result.GetType());
        contributors = new List<int>();
        added = removed = 0;
        for (var n = 1; n < chain.Count; n++)
        {
            var (index, record) = chain[n];
            var parent = chain.Take(n).LastOrDefault(v => masters[index].Contains(keys[v.Index])).Record ?? chain[0].Record;
            var changed = false;
            foreach (var p in props)
            {
                var value = p.GetValue(record);
                var parentValue = p.GetValue(parent);
                if (DeepEquals(value, parentValue))
                    continue;
                changed = true;
                if (MergeableElement(p.PropertyType) is { } element)
                {
                    var (a, r) = ApplyListDiff(p, result, (IEnumerable?)value, (IEnumerable?)parentValue, element);
                    added += a;
                    removed += r;
                }
                else
                    p.SetValue(result, value);
            }
            if (changed)
                contributors.Add(index);
        }
        if (result is IFallout4MajorRecord f && chain[^1].Record is IFallout4MajorRecordGetter w)
        {
            f.FormVersion = w.FormVersion;
            f.Version2 = w.Version2;
        }
        return result;
    }

    private static List<PropertyInfo> Fields(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0 && !Skipped.Contains(p.Name))
            .ToList();

    /// <summary>Element type of a list field merged as a set of additions and removals, else null.</summary>
    private static Type? MergeableElement(Type listType)
    {
        var element = listType.GetInterfaces().Append(listType)
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IList<>))
            .Select(i => i.GetGenericArguments()[0]).FirstOrDefault();
        if (element == null)
            return null;
        // string lists (sound files) are replacements: two plugins swapping the same file would otherwise
        // leave both files and the game would alternate between them, so they are taken whole
        return typeof(IFormLinkGetter).IsAssignableFrom(element) ? element : null;
    }

    /// <summary>Applies the plugin's additions and removals against its parent to the result's list.</summary>
    private static (int Added, int Removed) ApplyListDiff(PropertyInfo p, MajorRecord result, IEnumerable? value, IEnumerable? parentValue, Type element)
    {
        var comparer = new LinkItems();
        var mine = (value?.Cast<object>() ?? Enumerable.Empty<object>()).ToList();
        var theirs = (parentValue?.Cast<object>() ?? Enumerable.Empty<object>()).ToList();
        // a fresh list, so lists shared with the input copies are never modified
        var target = (IList)System.Activator.CreateInstance(p.PropertyType)!;
        foreach (var item in (IEnumerable?)p.GetValue(result) ?? Array.Empty<object>())
            target.Add(item);
        int added = 0, removed = 0;
        int Have(object item) => target.Cast<object>().Count(x => comparer.Equals(x, item));
        foreach (var item in mine.Concat(theirs).Distinct(comparer).ToList())
        {
            var own = mine.Count(x => comparer.Equals(x, item));
            var diff = own - theirs.Count(x => comparer.Equals(x, item));
            // an addition is kept once even when several plugins add the same item (count = max)
            for (var have = Have(item); diff > 0 && have < own; have++, added++)
                target.Add(item);
            for (; diff < 0; diff++)
            {
                var at = target.Cast<object>().ToList().FindIndex(x => comparer.Equals(x, item));
                if (at < 0)
                    break;
                target.RemoveAt(at);
                removed++;
            }
        }
        p.SetValue(result, target);
        return (added, removed);
    }

    private static bool SameFields(MajorRecord a, MajorRecord b) =>
        Fields(a.GetType()).All(p => DeepEquals(p.GetValue(a), p.GetValue(b)));

    // Mutagen records and sub-records compare by value; lists and byte slices are compared item by item
    private static bool DeepEquals(object? a, object? b)
    {
        if (a is null || b is null)
            return a is null && b is null || IsEmpty(a) && IsEmpty(b);
        if (a is string || a is not IEnumerable || b is not IEnumerable)
            return Equals(a, b);
        var x = ((IEnumerable)a).Cast<object?>().ToList();
        var y = ((IEnumerable)b).Cast<object?>().ToList();
        return x.Count == y.Count && x.Zip(y).All(t => DeepEquals(t.First, t.Second));
    }

    private static bool IsEmpty(object? v) => v is null || v is IEnumerable e and not string && !e.Cast<object?>().Any();

    private sealed class LinkItems : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y) => ((IFormLinkGetter?)x)?.FormKeyNullable == ((IFormLinkGetter?)y)?.FormKeyNullable;
        public int GetHashCode(object o) => ((IFormLinkGetter)o).FormKeyNullable.GetHashCode();
    }
}
