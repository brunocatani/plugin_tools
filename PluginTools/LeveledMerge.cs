using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Noggog;

namespace PluginTools;

/// <summary>
/// Builds one ESL-flagged patch that merges every leveled item and leveled NPC list edited by two or
/// more plugins, so the last plugin no longer silently discards the others' additions and removals.
///
/// Each override is compared with its parent: the latest earlier version from one of its own masters,
/// which is the version its author saw. Against the parent, a higher entry count is an addition (kept
/// once, not duplicated when two plugins add the same entry) and a lower count is a removal. List
/// fields (chance none, max count, flags, global, epic loot chance) take the last value a plugin
/// changed. Entries are identified by item, level and count; the newest changed copy of an entry
/// keeps its per-entry data.
///
/// Inputs are the active plugins before the plugin given by --before, so that plugin and everything
/// after it still win over the patch. A previous copy of the patch is excluded from the inputs.
/// </summary>
public static class LeveledMerge
{
    // FO4 stores the entry count in one byte
    private const int MaxEntries = 255;

    private readonly record struct EntryKey(FormKey Item, short Level, short Count);

    private sealed record Version<TEntry>(int Index, IReadOnlyList<(EntryKey Key, TEntry Entry)> Entries, object?[] Header);

    private sealed record Merged<TEntry>(List<TEntry> Entries, object?[] Header, List<int> Contributors, int Added, int Removed);

    public static int Run(Mo2Profile mo2, string before, string outPath)
    {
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
            patch.ModHeader.Author = "plugin_tools merge-leveled";

            var items = MergeGroup(mods, masters, keys, m => m.LeveledItems,
                r => (r.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => (Key(e.Data?.Reference.FormKey, e.Data?.Level, e.Data?.Count), e)).ToList(),
                r => new object?[] { r.ChanceNone, r.MaxCount, r.Flags, r.Global.FormKeyNullable, r.EpicLootChance.FormKeyNullable },
                (winner, merged) =>
                {
                    var copy = winner.DeepCopy();
                    copy.ChanceNone = (Percent)merged.Header[0]!;
                    copy.MaxCount = (byte?)merged.Header[1];
                    copy.Flags = (LeveledItem.Flag)merged.Header[2]!;
                    copy.Global.SetTo((FormKey?)merged.Header[3]);
                    copy.EpicLootChance.SetTo((FormKey?)merged.Header[4]);
                    copy.Entries = merged.Entries.Select(e => e.DeepCopy()).ToExtendedList();
                    patch.LeveledItems.Add(copy);
                });
            var npcs = MergeGroup(mods, masters, keys, m => m.LeveledNpcs,
                r => (r.Entries ?? Array.Empty<ILeveledNpcEntryGetter>()).Select(e => (Key(e.Data?.Reference.FormKey, e.Data?.Level, e.Data?.Count), e)).ToList(),
                r => new object?[] { r.ChanceNone, r.MaxCount, r.Flags, r.Global.FormKeyNullable },
                (winner, merged) =>
                {
                    var copy = winner.DeepCopy();
                    copy.ChanceNone = (Percent)merged.Header[0]!;
                    copy.MaxCount = (byte)merged.Header[1]!;
                    copy.Flags = (LeveledNpc.Flag)merged.Header[2]!;
                    copy.Global.SetTo((FormKey?)merged.Header[3]);
                    copy.Entries = merged.Entries.Select(e => e.DeepCopy()).ToExtendedList();
                    patch.LeveledNpcs.Add(copy);
                });

            Console.WriteLine($"leveled item lists: {items}");
            Console.WriteLine($"leveled NPC lists: {npcs}");
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            patch.WriteToBinary(outPath, new BinaryWriteParameters
            {
                MastersListOrdering = new MastersListOrderingByLoadOrder(keys),
            });
            Console.WriteLine($"written {outPath}: {patch.LeveledItems.Count} item lists, {patch.LeveledNpcs.Count} NPC lists, {PluginHeader.Masters(outPath).Count} masters");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }

    private static EntryKey Key(FormKey? item, short? level, short? count) => new(item ?? FormKey.Null, level ?? 0, count ?? 0);

    private static string MergeGroup<TGetter, TEntry>(
        List<IFallout4ModDisposableGetter> mods, List<HashSet<ModKey>> masters, List<ModKey> keys,
        Func<IFallout4ModGetter, IEnumerable<TGetter>> group,
        Func<TGetter, List<(EntryKey, TEntry)>> entries,
        Func<TGetter, object?[]> header,
        Action<TGetter, Merged<TEntry>> emit)
        where TGetter : class, Mutagen.Bethesda.Plugins.Records.IMajorRecordGetter
        where TEntry : class
    {
        var versions = new Dictionary<FormKey, List<(int Index, TGetter Record)>>();
        for (var i = 0; i < mods.Count; i++)
            foreach (var r in group(mods[i]))
            {
                if (!versions.TryGetValue(r.FormKey, out var list))
                    versions[r.FormKey] = list = new List<(int, TGetter)>();
                list.Add((i, r));
            }

        int conflicted = 0, written = 0, oversize = 0;
        foreach (var (formKey, list) in versions)
        {
            var defIndex = list.FindIndex(v => keys[v.Index] == formKey.ModKey);
            if (defIndex < 0 || list.Count - defIndex - 1 < 2)
                continue;
            conflicted++;
            var chain = list.Skip(defIndex).Select(v => new Version<TEntry>(v.Index, entries(v.Record), header(v.Record))).ToList();
            var merged = Merge(chain, masters, keys);
            var winner = list[^1].Record;
            if (Trace != null && string.Equals(winner.EditorID, Trace, StringComparison.OrdinalIgnoreCase))
                PrintTrace(chain, keys, merged);
            if (merged == null)
                continue;
            if (merged.Entries.Count > MaxEntries)
            {
                oversize++;
                Console.WriteLine($"  SKIPPED {Describe(winner)}: merged list has {merged.Entries.Count} entries, the limit is {MaxEntries}; the last plugin's version stays");
                continue;
            }
            emit(winner, merged);
            written++;
            var fields = merged.Header.SequenceEqual(header(winner)) ? "" : ", list fields";
            Console.WriteLine($"  {Describe(winner)}: entries +{merged.Added} -{merged.Removed}{fields}; changes from {string.Join(", ", merged.Contributors.Select(c => keys[c].FileName))}");
        }
        return $"{conflicted} edited by 2+ plugins, {written} merged into the patch, {conflicted - written - oversize} already correct in the last plugin, {oversize} skipped (too large)";
    }

    private static Merged<TEntry>? Merge<TEntry>(List<Version<TEntry>> chain, List<HashSet<ModKey>> masters, List<ModKey> keys)
        where TEntry : class
    {
        var definer = chain[0];
        var counts = new Dictionary<EntryKey, int>();
        var copies = new Dictionary<EntryKey, TEntry>();
        var order = new List<EntryKey>();
        foreach (var (k, e) in definer.Entries)
            Bump(k, e);
        var head = (object?[])definer.Header.Clone();
        var contributors = new List<int>();

        for (var n = 1; n < chain.Count; n++)
        {
            var o = chain[n];
            // what this plugin's author built against: the earlier versions from its own masters. An entry is
            // added when it has more copies than in every master version, removed when it has fewer than in
            // any (a hand-made merge of two masters drops entries from either). The newest master version is
            // the parent for list fields and per-entry data.
            var seen = chain.Take(n).Where(v => masters[o.Index].Contains(keys[v.Index])).ToList();
            if (seen.Count == 0)
                seen.Add(definer);
            var parent = seen[^1];
            var oc = Count(o.Entries);
            var seenCounts = seen.Select(v => Count(v.Entries)).ToList();
            var changed = false;
            foreach (var k in oc.Keys.Union(seenCounts.SelectMany(c => c.Keys)).ToList())
            {
                oc.TryGetValue(k, out var co);
                var cp = seenCounts.Max(c => c.GetValueOrDefault(k));
                if (co > cp)
                {
                    counts[k] = Math.Max(counts.GetValueOrDefault(k), co);
                    if (!order.Contains(k))
                        order.Add(k);
                    changed = true;
                }
                else if (co < cp)
                {
                    counts[k] = Math.Max(0, counts.GetValueOrDefault(k) - (cp - co));
                    changed = true;
                }
                if (co > 0)
                {
                    var oe = o.Entries.First(x => x.Key == k).Entry;
                    var pe = parent.Entries.FirstOrDefault(x => x.Key == k).Entry;
                    if (pe == null || !Equals(oe, pe) || co > cp)
                    {
                        if (pe != null && !Equals(oe, pe))
                            changed = true;
                        copies[k] = oe;
                    }
                }
            }
            for (var f = 0; f < head.Length; f++)
                if (!Equals(o.Header[f], parent.Header[f]))
                {
                    head[f] = o.Header[f];
                    changed = true;
                }
            if (changed)
                contributors.Add(o.Index);
        }

        var result = order.SelectMany(k => Enumerable.Repeat(copies[k], counts.GetValueOrDefault(k)))
            .Select((e, i) => (e, i)).OrderBy(x => KeyOf(chain, x.e).Level).ThenBy(x => x.i).Select(x => x.e).ToList();

        // nothing to write when the merge equals the last plugin's version
        var winner = chain[^1];
        var winnerCounts = Count(winner.Entries);
        var mergedCounts = Count(result.Select(e => (KeyOf(chain, e), e)).ToList());
        var sameEntries = winnerCounts.Count == mergedCounts.Count && winnerCounts.All(kv => mergedCounts.GetValueOrDefault(kv.Key) == kv.Value)
                          && result.All(e => winner.Entries.Any(w => ReferenceEquals(w.Entry, e) || Equals(w.Entry, e)));
        if (sameEntries && head.SequenceEqual(winner.Header))
            return null;

        var added = mergedCounts.Sum(kv => Math.Max(0, kv.Value - winnerCounts.GetValueOrDefault(kv.Key)));
        var removed = winnerCounts.Sum(kv => Math.Max(0, kv.Value - mergedCounts.GetValueOrDefault(kv.Key)));
        return new Merged<TEntry>(result, head, contributors, added, removed);

        void Bump(EntryKey k, TEntry e)
        {
            counts[k] = counts.GetValueOrDefault(k) + 1;
            copies.TryAdd(k, e);
            if (!order.Contains(k))
                order.Add(k);
        }
    }

    /// <summary>Editor ID of a list whose every version and merge result is printed.</summary>
    public static string? Trace { get; set; }

    private static void PrintTrace<TEntry>(List<Version<TEntry>> chain, List<ModKey> keys, Merged<TEntry>? merged) where TEntry : class
    {
        static string Line(IEnumerable<EntryKey> entries) =>
            string.Join("  ", entries.OrderBy(k => k.Level).Select(k => $"{k.Item.ID:X6}@{k.Item.ModKey.FileName} L{k.Level} x{k.Count}"));
        foreach (var v in chain)
            Console.WriteLine($"    TRACE {keys[v.Index].FileName} [{string.Join(", ", v.Header)}]: {Line(v.Entries.Select(e => e.Key))}");
        Console.WriteLine(merged == null
            ? "    TRACE merged: same as the last plugin's version"
            : $"    TRACE merged [{string.Join(", ", merged.Header)}]: {Line(merged.Entries.Select(e => KeyOf(chain, e)))}");
    }

    private static EntryKey KeyOf<TEntry>(List<Version<TEntry>> chain, TEntry entry) where TEntry : class =>
        chain.SelectMany(v => v.Entries).First(x => ReferenceEquals(x.Entry, entry)).Key;

    private static Dictionary<EntryKey, int> Count<TEntry>(IReadOnlyList<(EntryKey Key, TEntry Entry)> entries)
    {
        var d = new Dictionary<EntryKey, int>();
        foreach (var (k, _) in entries)
            d[k] = d.GetValueOrDefault(k) + 1;
        return d;
    }

    private static string Describe(Mutagen.Bethesda.Plugins.Records.IMajorRecordGetter r) =>
        $"{r.EditorID ?? "(no editor ID)"} [{r.FormKey}]";
}
