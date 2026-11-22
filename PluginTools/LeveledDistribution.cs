using System.Text.Json;
using System.Text.RegularExpressions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;
using Noggog;

namespace PluginTools;

/// <summary>Rules every distribution reads from its JSON file; a kind reads its own extra fields from the same file.</summary>
public sealed class DistributionRules
{
    public List<string> SkipPlugins { get; set; } = new();
    public string SkipEditorIds { get; set; } = "";
    // anchor -> the vanilla list its pool joins
    public Dictionary<string, string> Anchors { get; set; } = new();
    // anchor -> further vanilla lists the same pool joins, each like the main one
    public Dictionary<string, List<string>> ExtraAnchors { get; set; } = new();
    public BrokenSection BrokenAnchors { get; set; } = new();
    public string BrokenListEditorIds { get; set; } = "";
    public Dictionary<string, string> Overrides { get; set; } = new();
    // Converted games (Fallout 3 and New Vegas in Fallout 4) whose own worlds get every item too; see Run.
    public List<string> WorldPlugins { get; set; } = new();

    public sealed class BrokenSection
    {
        public List<string> Lists { get; set; } = new();
    }

    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
}

/// <summary>One distributed item, or a mod's own list that holds only its items and joins as one.</summary>
public sealed record DistributionUnit(ModKey Plugin, FormKey Form, string EditorId, IMajorRecordGetter Item);

/// <summary>What a distribution hands out (guns, armor): which records, which anchor each joins, how they rank.</summary>
public interface IDistributionKind
{
    string Command { get; }
    string Noun { get; }
    /// <summary>Editor ID stems of the generated lists: "{PoolPrefix}_{name}", "{PoolPrefix}{chunk}_{name}", "{WorldPrefix}..."</summary>
    string PoolPrefix { get; }
    string WorldPrefix { get; }
    /// <summary>A mod's own lists holding only its items join as one unit (weapon variants); otherwise every item alone.</summary>
    bool ModListsAsUnits { get; }
    IEnumerable<IMajorRecordGetter> Records(IFallout4ModGetter mod);
    IMajorRecordGetter? Resolve(ILinkCache cache, FormKey key);
    /// <summary>Whether a winning record is something this distribution hands out (playable, the right type).</summary>
    bool Distributable(IMajorRecordGetter item);
    void Prepare(ILinkCache cache);
    /// <summary>The anchor of a unit, or "skip: reason".</summary>
    string Classify(DistributionUnit unit);
    float Rank(IMajorRecordGetter item);
    /// <summary>Level of the item at this rank (0 weakest, below 1) inside its pool.</summary>
    short Level(double rank, IMajorRecordGetter item);
    string PoolName(string anchor);
    string Describe(IMajorRecordGetter item);
    /// <summary>Further plugins built from the distributed items (random parts), written next to the patch.</summary>
    List<Fallout4Mod> Extra(List<IMajorRecordGetter> distributed, ILinkCache<IFallout4Mod, IFallout4ModGetter> cache,
        List<IFallout4ModDisposableGetter> mods, ILoadOrderGetter<IModListingGetter<IFallout4ModGetter>> loadOrder, string stem, List<string> report);
}

/// <summary>
/// Replaces every mod's own distribution of one kind of item with one generated distribution. Each item is anchored
/// to the vanilla list it resembles; the anchor list becomes an even pick between its vanilla content and a pool of
/// its mod analogs, so mod items appear wherever that vanilla content does. Damn Apocalypse's broken entries are
/// removed from every list that holds them. Mod items that other plugins put straight into base game lists are taken
/// out of those lists, and the mods' injector quests are overridden without their scripts, so this patch is the only
/// way those items reach the world. The rules (skipped plugins, anchors, overrides) come from a JSON file.
/// </summary>
public static class LeveledDistribution
{
    public static readonly HashSet<ModKey> BaseMasters = new[]
    {
        "Fallout4.esm", "DLCRobot.esm", "DLCworkshop01.esm", "DLCCoast.esm", "DLCworkshop02.esm", "DLCworkshop03.esm", "DLCNukaWorld.esm",
    }.Select(n => ModKey.FromFileName(n)).ToHashSet();

    private const int MaxListEntries = 255;

    public static int Run(Mo2Profile mo2, string after, DistributionRules rules, IDistributionKind kind, string outPath, string reportPath)
    {
        var outName = Path.GetFileName(outPath);
        var stop = mo2.LoadOrder.ToList().FindIndex(p => p.Equals(after, StringComparison.OrdinalIgnoreCase));
        if (stop < 0)
        {
            Console.WriteLine($"{after} is not an active plugin in {mo2.ProfileDir}");
            return 2;
        }
        var names = mo2.LoadOrder.Take(stop + 1).Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
        // a plugin still marked active whose mod is off: the game cannot load it, so it is no input
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("left out, active in plugins.txt but in no enabled mod: " + string.Join(", ", missing));
            names = names.Except(missing).ToList();
        }

        var mods = new List<IFallout4ModDisposableGetter>();
        var report = new List<string>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools " + kind.Command;
            kind.Prepare(cache);

            var skipPlugins = rules.SkipPlugins.Select(n => ModKey.FromFileName(n)).ToHashSet();
            var skipEdid = new Regex(rules.SkipEditorIds);
            var lists = loadOrder.PriorityOrder.LeveledItem().WinningOverrides().ToDictionary(l => l.FormKey);
            // A world plugin is a converted game with its own worlds and leveled lists. Its items stay in its own worlds:
            // they join no pool, so the Mojave's or the Capital Wasteland's gear never turns up on the Commonwealth's
            // NPCs. The ones its own lists hand out (its uniques, followers' copies and turrets are placed or scripted)
            // are still classified, since each of its lists gets the world pool of that item's anchor next to it (step
            // 3), which brings the base game's and the mods' items to its worlds. Its quests are the game's story and
            // keep their scripts.
            var worldPlugins = rules.WorldPlugins.Select(n => ModKey.FromFileName(n)).Where(k => mods.Any(m => m.ModKey == k)).ToHashSet();
            var worldListed = lists.Values.Where(l => worldPlugins.Contains(l.FormKey.ModKey))
                .SelectMany(l => (l.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => e.Data?.Reference.FormKey ?? FormKey.Null))
                .ToHashSet();

            // 1. items of the mods we distribute
            var items = new Dictionary<FormKey, IMajorRecordGetter>();
            foreach (var mod in mods.Where(m => !BaseMasters.Contains(m.ModKey) && !skipPlugins.Contains(m.ModKey)))
            {
                foreach (var record in kind.Records(mod))
                {
                    if (record.FormKey.ModKey != mod.ModKey || kind.Resolve(cache, record.FormKey) is not { } item)
                        continue;
                    if (!kind.Distributable(item) || skipEdid.IsMatch(item.EditorID ?? ""))
                        continue;
                    if (worldPlugins.Contains(mod.ModKey) && !worldListed.Contains(item.FormKey))
                        continue;
                    items[item.FormKey] = item;
                }
            }

            // Items a profile leaves out of its world: an "exclude" override by editor ID or plugin. They join no pool,
            // every leveled list loses its entries for them (step 6) and an injector script naming one is removed, so
            // nothing hands them out.
            var excluded = new HashSet<FormKey>();
            foreach (var mod in mods.Where(m => !BaseMasters.Contains(m.ModKey)))
                foreach (var record in kind.Records(mod))
                    if (record.FormKey.ModKey == mod.ModKey && IsExcluded(record.EditorID ?? "", mod.ModKey, rules))
                        excluded.Add(record.FormKey);
            foreach (var key in excluded)
                items.Remove(key);

            // a list's items, through its own sublists
            HashSet<FormKey> ItemsIn(FormKey list, HashSet<FormKey> seen)
            {
                var found = new HashSet<FormKey>();
                if (!seen.Add(list) || !lists.TryGetValue(list, out var l))
                    return found;
                foreach (var e in l.Entries ?? Array.Empty<ILeveledItemEntryGetter>())
                {
                    var target = e.Data?.Reference.FormKey ?? FormKey.Null;
                    if (items.ContainsKey(target))
                        found.Add(target);
                    else if (lists.ContainsKey(target))
                        found.UnionWith(ItemsIn(target, seen));
                }
                return found;
            }

            // a list holds nothing but the plugin's own distributable items, through its own sublists: a list that also
            // holds armor, another mod's records or base game lists would bring them into the pool with it
            bool OnlyOwn(FormKey list, ModKey plugin, HashSet<FormKey> path)
            {
                if (!path.Add(list) || !lists.TryGetValue(list, out var l))
                    return false;
                var own = (l.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).All(e =>
                {
                    var t = e.Data?.Reference.FormKey ?? FormKey.Null;
                    return t.ModKey == plugin && (items.ContainsKey(t) || (lists.ContainsKey(t) && OnlyOwn(t, plugin, path)));
                });
                path.Remove(list);
                return own;
            }

            // 2. units: a mod's own top-level lists holding only its items, else its items not in such a list
            var units = new List<DistributionUnit>();
            foreach (var group in items.Values.GroupBy(g => g.FormKey.ModKey))
            {
                var covered = new HashSet<FormKey>();
                if (kind.ModListsAsUnits)
                {
                    var own = lists.Values.Where(l => l.FormKey.ModKey == group.Key && !worldPlugins.Contains(group.Key))
                        .Where(l => !skipEdid.IsMatch(l.EditorID ?? "") && OnlyOwn(l.FormKey, group.Key, new HashSet<FormKey>()))
                        .Select(l => (List: l, Items: ItemsIn(l.FormKey, new HashSet<FormKey>())))
                        .Where(x => x.Items.Count > 0)
                        .ToList();
                    var nested = own.SelectMany(x => (x.List.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => e.Data?.Reference.FormKey ?? FormKey.Null)).ToHashSet();
                    // largest lists first; a list whose items are already covered would only weight them twice
                    foreach (var (list, held) in own.Where(x => !nested.Contains(x.List.FormKey)).OrderByDescending(x => x.Items.Count))
                    {
                        if (held.IsSubsetOf(covered))
                            continue;
                        covered.UnionWith(held);
                        units.Add(new DistributionUnit(group.Key, list.FormKey, list.EditorID ?? "", items[held.First()]));
                    }
                }
                foreach (var item in group.Where(g => !covered.Contains(g.FormKey)))
                    units.Add(new DistributionUnit(group.Key, item.FormKey, item.EditorID ?? "", item));
            }

            // 3. anchors and pools
            var anchors = rules.Anchors.ToDictionary(kv => kv.Key, kv => FormKey.Factory(kv.Value));
            var classified = new Dictionary<string, List<DistributionUnit>>();
            // world plugins' items: their anchor, for the world pool next to them in their own lists; no pool holds them
            var home = new Dictionary<FormKey, string>();
            foreach (var unit in units)
            {
                var anchor = rules.Overrides.TryGetValue(unit.EditorId, out var byId) ? byId
                    : rules.Overrides.TryGetValue(unit.Plugin.FileName.String, out var byPlugin) ? byPlugin
                    : kind.Classify(unit);
                if (anchor.StartsWith("skip") || !anchors.ContainsKey(anchor))
                    report.Add($"SKIP   {unit.Plugin} {unit.EditorId}: {anchor}");
                else if (worldPlugins.Contains(unit.Plugin))
                {
                    home[unit.Form] = anchor;
                    report.Add($"HOME   {anchor,-24} {unit.Plugin} {unit.EditorId}");
                }
                else
                    classified.GetOrAdd(anchor).Add(unit);
            }
            // tiers by rank inside each pool, since mod scales differ too much to compare with vanilla
            var pools = new Dictionary<string, List<(DistributionUnit Unit, short Level)>>();
            foreach (var (anchor, members) in classified)
            {
                var ranked = members.OrderBy(u => kind.Rank(u.Item)).ToList();
                for (var i = 0; i < ranked.Count; i++)
                {
                    var level = kind.Level(i / (double)ranked.Count, ranked[i].Item);
                    pools.GetOrAdd(anchor).Add((ranked[i], level));
                    report.Add($"{anchor,-24} L{level,-3} {ranked[i].Plugin} {ranked[i].EditorId} ({kind.Describe(ranked[i].Item)})");
                }
            }

            var brokenEdid = new Regex(rules.BrokenListEditorIds);
            bool IsBroken(FormKey f) => lists.TryGetValue(f, out var l) && brokenEdid.IsMatch(l.EditorID ?? "");

            // A plugin holds at most 254 masters and the items come from more plugins than that, so the pools are split
            // into chunks by plugin. Each anchor gets one pool in this patch that picks among its chunk pools in
            // proportion to their size, and the anchor holds that pool once per vanilla entry, at that entry's level,
            // so mod items and the vanilla content are an even pick at every player level.
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            var stem = Path.GetFileNameWithoutExtension(outName);
            var poolChunks = Chunk(units.Select(u => u.Plugin).Where(p => !worldPlugins.Contains(p)).Distinct(), mods);
            var poolMods = poolChunks.Select((_, i) => new Fallout4Mod(ModKey.FromFileName($"{stem}_Pools{i + 1}.esp"), Fallout4Release.Fallout4) { IsSmallMaster = true }).ToList();
            var chunkOf = poolChunks.SelectMany((c, i) => c.Select(p => (p, i))).ToDictionary(x => x.p, x => x.i);
            var worldPools = new Dictionary<string, FormKey>();
            const LeveledItem.Flag AllLevels = LeveledItem.Flag.CalculateFromAllLevelsLessThanOrEqualPlayer | LeveledItem.Flag.CalculateForEachItemInCount;
            foreach (var (anchor, formKey) in anchors)
            {
                if (!lists.TryGetValue(formKey, out var winner))
                {
                    report.Add($"ANCHOR {anchor} {formKey} not found");
                    continue;
                }
                var name = kind.PoolName(anchor);
                var copy = patch.LeveledItems.GetOrAddAsOverride(winner);
                var kept = (copy.Entries ?? new ExtendedList<LeveledItemEntry>()).Where(e => !IsBroken(e.Data?.Reference.FormKey ?? FormKey.Null)).ToList();
                var removedBroken = (copy.Entries?.Count ?? 0) - kept.Count;
                var members = pools.GetValueOrDefault(anchor) ?? new List<(DistributionUnit Unit, short Level)>();
                FormKey? topPool = null;
                if (members.Count > 0)
                {
                    var top = new LeveledItem(patch.GetNextFormKey(), Fallout4Release.Fallout4) { EditorID = $"{kind.PoolPrefix}_{name}", Flags = AllLevels, Entries = new() };
                    var worldPieces = new List<(FormKey Pool, int Count, short From)>();
                    // The top pool picks each chunk pool in proportion to its size by holding it that many times. The
                    // game's load walks every path through nested lists, once per weapon, and every repeated reference
                    // multiplies the paths under it, so the repeats are divided by their greatest common divisor: the
                    // same odds with the fewest references (one chunk: one reference instead of 20).
                    var shares = members.GroupBy(m => chunkOf[m.Unit.Plugin])
                        .ToDictionary(g => g.Key, g => Math.Max(1, (int)Math.Round(20.0 * g.Count() / members.Count)));
                    var shareGcd = shares.Values.Aggregate(0, Gcd);
                    foreach (var group in members.GroupBy(m => chunkOf[m.Unit.Plugin]))
                    {
                        if (group.Count() > MaxListEntries)
                            throw new InvalidOperationException($"{anchor}: chunk pool {group.Key + 1} has {group.Count()} {kind.Noun}, the limit is {MaxListEntries}");
                        var poolMod = poolMods[group.Key];
                        var pool = new LeveledItem(poolMod.GetNextFormKey(), Fallout4Release.Fallout4)
                        {
                            EditorID = $"{kind.PoolPrefix}{group.Key + 1}_{name}",
                            Flags = AllLevels,
                            Entries = new(),
                        };
                        // A mod with many variants (dozens of AKs) gets its own sublist, held sqrt(n) times, so one
                        // big pack does not crowd out the single-item mods.
                        foreach (var byPlugin in group.GroupBy(m => m.Unit.Plugin))
                        {
                            var n = byPlugin.Count();
                            if (n <= 4)
                            {
                                pool.Entries.AddRange(byPlugin.Select(m => Entry(m.Unit.Form, m.Level)));
                                continue;
                            }
                            var sub = new LeveledItem(poolMod.GetNextFormKey(), Fallout4Release.Fallout4)
                            {
                                EditorID = $"{pool.EditorID}_{Regex.Replace(byPlugin.Key.Name, "[^A-Za-z0-9]", "")}",
                                Flags = AllLevels,
                                Entries = byPlugin.Select(m => Entry(m.Unit.Form, m.Level)).ToExtendedList(),
                            };
                            poolMod.LeveledItems.Add(sub);
                            var subFrom = byPlugin.Min(m => m.Level);
                            for (var i = 0; i < (int)Math.Ceiling(Math.Sqrt(n)); i++)
                                pool.Entries.Add(Entry(sub.FormKey, subFrom));
                        }
                        poolMod.LeveledItems.Add(pool);
                        // a chunk pool rolls nothing below its weakest item's level, so the top pool only reaches it from there
                        var share = shares[group.Key] / shareGcd;
                        var from = group.Min(m => m.Level);
                        for (var i = 0; i < share; i++)
                            top.Entries.Add(Entry(pool.FormKey, from));
                        // The world side of this chunk: its items in flat lists of at most 255, no sublists (see below).
                        if (worldPlugins.Count > 0)
                        {
                            var flat = group.ToList();
                            for (var piece = 0; piece * MaxListEntries < flat.Count; piece++)
                            {
                                var part = flat.Skip(piece * MaxListEntries).Take(MaxListEntries).ToList();
                                var worldPiece = new LeveledItem(poolMod.GetNextFormKey(), Fallout4Release.Fallout4)
                                {
                                    EditorID = $"{kind.WorldPrefix}{group.Key + 1}_{name}{(piece > 0 ? $"_{piece + 1}" : "")}",
                                    Flags = AllLevels,
                                    Entries = part.Select(m => Entry(m.Unit.Form, m.Level)).ToExtendedList(),
                                };
                                poolMod.LeveledItems.Add(worldPiece);
                                worldPieces.Add((worldPiece.FormKey, part.Count, part.Min(m => m.Level)));
                            }
                        }
                    }
                    patch.LeveledItems.Add(top);
                    topPool = top.FormKey;
                    // The world pool is what world plugins' lists get (see below): the anchor's own entries and the flat
                    // world pieces of its chunks, weighted by size, the same even split between the two as the anchor.
                    // The game walks every path through nested leveled lists while it loads, and a converted game nests
                    // its lists deep inside many vendor and loot lists. Weight in a leveled list is repeated references,
                    // and every repeated reference to a list multiplies the paths under it, so the world side repeats
                    // only flat lists: through the anchor's top pool and its weighted sublists the worst vendor list
                    // reached millions of paths and the load never ended. In the converted worlds every item of an
                    // anchor weighs the same; big packs are not damped there as they are in the pools.
                    if (worldPlugins.Count > 0)
                    {
                        var vanilla = kept.Where(e => e.Data != null).ToList();
                        var world = new LeveledItem(patch.GetNextFormKey(), Fallout4Release.Fallout4) { EditorID = $"{kind.WorldPrefix}_{name}", Flags = AllLevels, Entries = new() };
                        world.Entries.AddRange(vanilla.Select(e => Entry(e.Data!.Reference.FormKey, e.Data.Level, e.Data.Count)));
                        foreach (var (pool, count, from) in worldPieces)
                            for (var i = 0; i < Math.Max(1, (int)Math.Round((double)Math.Max(1, vanilla.Count) * count / members.Count)); i++)
                                world.Entries.Add(Entry(pool, from));
                        patch.LeveledItems.Add(world);
                        worldPools[anchor] = world.FormKey;
                    }
                    AddPool(kept, top.FormKey);
                }
                copy.Entries = kept.ToExtendedList();
                report.Add($"ANCHOR {anchor}: {removedBroken} broken entries removed, pool of {members.Count}");
                // further lists of this anchor hold the same pool, each once per its own vanilla entry
                foreach (var extraKey in rules.ExtraAnchors.GetValueOrDefault(anchor) ?? new List<string>())
                {
                    if (!lists.TryGetValue(FormKey.Factory(extraKey), out var extra))
                    {
                        report.Add($"ANCHOR {anchor} extra list {extraKey} not found");
                        continue;
                    }
                    if (topPool is not { } extraPool)
                        continue;
                    var extraCopy = patch.LeveledItems.GetOrAddAsOverride(extra);
                    var extraKept = (extraCopy.Entries ?? new ExtendedList<LeveledItemEntry>()).Where(e => !IsBroken(e.Data?.Reference.FormKey ?? FormKey.Null)).ToList();
                    AddPool(extraKept, extraPool);
                    extraCopy.Entries = extraKept.ToExtendedList();
                    report.Add($"ANCHOR {anchor} also in {extra.EditorID}");
                }
            }
            // World plugins' own lists: next to each of their own items they hand out, the world pool of that item's
            // anchor at the same level and count, so the base game's items and every pool reach the converted worlds
            // as an even pick with the original item.
            var anchorOf = home.Where(kv => worldPools.ContainsKey(kv.Value)).ToDictionary(kv => kv.Key, kv => worldPools[kv.Value]);
            foreach (var l in lists.Values.Where(l => worldPlugins.Contains(l.FormKey.ModKey)))
            {
                var entries = l.Entries ?? Array.Empty<ILeveledItemEntryGetter>();
                var added = entries.Where(e => anchorOf.ContainsKey(e.Data?.Reference.FormKey ?? FormKey.Null)).ToList();
                if (added.Count == 0)
                    continue;
                var room = MaxListEntries - entries.Count;
                if (room < added.Count)
                    report.Add($"WORLD  {l.EditorID}: room for {Math.Max(room, 0)} of {added.Count} world pool entries");
                if (room <= 0)
                    continue;
                var copy = patch.LeveledItems.GetOrAddAsOverride(l);
                foreach (var e in added.Take(room))
                    copy.Entries!.Add(Entry(anchorOf[e.Data!.Reference.FormKey], e.Data.Level, e.Data.Count));
                report.Add($"WORLD  {l.EditorID}: {Math.Min(room, added.Count)} world pool entries added");
            }

            foreach (var key in rules.BrokenAnchors.Lists.Select(s => FormKey.Factory(s)))
            {
                if (!lists.TryGetValue(key, out var winner))
                    continue;
                var copy = patch.LeveledItems.GetOrAddAsOverride(winner);
                var before = copy.Entries?.Count ?? 0;
                copy.Entries = (copy.Entries ?? new ExtendedList<LeveledItemEntry>()).Where(e => !IsBroken(e.Data?.Reference.FormKey ?? FormKey.Null)).ToExtendedList();
                report.Add($"BROKEN {winner.EditorID}: {before - copy.Entries.Count} broken entries removed");
            }

            // 4. mod items that plugins put straight into base game lists
            // only items that entered a pool: a skipped item keeps its own distribution
            var anchorLists = anchors.Values.Concat(rules.ExtraAnchors.Values.SelectMany(v => v).Select(s => FormKey.Factory(s))).ToHashSet();
            var pooled = pools.Values.SelectMany(p => p).Select(m => m.Unit).ToList();
            var distributed = pooled.Select(u => u.Form).ToHashSet();
            foreach (var u in pooled)
                distributed.UnionWith(items.ContainsKey(u.Form) ? new[] { u.Form } : ItemsIn(u.Form, new HashSet<FormKey>()));
            foreach (var l in lists.Values.Where(l => !l.FormKey.ModKey.FileName.String.StartsWith("ITC_") && BaseMasters.Contains(l.FormKey.ModKey) && !anchorLists.Contains(l.FormKey)))
            {
                var entries = l.Entries ?? Array.Empty<ILeveledItemEntryGetter>();
                bool Foreign(ILeveledItemEntryGetter e)
                {
                    var t = e.Data?.Reference.FormKey ?? FormKey.Null;
                    return distributed.Contains(t) || (lists.ContainsKey(t) && t.ModKey != l.FormKey.ModKey && !BaseMasters.Contains(t.ModKey)
                                                       && !skipPlugins.Contains(t.ModKey) && ItemsIn(t, new HashSet<FormKey>()).Overlaps(distributed));
                }
                if (!entries.Any(Foreign))
                    continue;
                var copy = patch.LeveledItems.GetOrAddAsOverride(l);
                var before = copy.Entries!.Count;
                copy.Entries = copy.Entries.Where(e => !Foreign(e)).ToExtendedList();
                report.Add($"STRIP  {l.EditorID}: {before - copy.Entries.Count} mod {kind.Noun} entries removed");
            }

            // 5. injector quests of the mods we distribute and of the mods with excluded items, chunked like the pools
            var itemPlugins = pooled.Select(u => u.Plugin).Concat(excluded.Select(f => f.ModKey)).Where(p => !worldPlugins.Contains(p)).ToHashSet();
            var formLists = loadOrder.PriorityOrder.FormList().WinningOverrides().ToDictionary(f => f.FormKey);
            var questChunks = Chunk(itemPlugins, mods);
            var questMods = questChunks.Select((_, i) => new Fallout4Mod(ModKey.FromFileName($"{stem}_InjectorsOff{i + 1}.esp"), Fallout4Release.Fallout4) { IsSmallMaster = true }).ToList();
            var questChunkOf = questChunks.SelectMany((c, i) => c.Select(p => (p, i))).ToDictionary(x => x.p, x => x.i);
            foreach (var mod in mods.Where(m => itemPlugins.Contains(m.ModKey)))
            {
                var questMod = questMods[questChunkOf[mod.ModKey]];
                foreach (var q in mod.Quests)
                {
                    if (q.FormKey.ModKey != mod.ModKey || !cache.TryResolve<IQuestGetter>(q.FormKey, out var quest) || quest.VirtualMachineAdapter == null)
                        continue;
                    // An injector script is one whose own properties name a mod item (or a list or form list holding
                    // one) and a base game leveled list. Only those scripts are removed, from the quest and its aliases;
                    // the quest, its other scripts, aliases and stage fragments stay.
                    bool Injects(IScriptEntryGetter s)
                    {
                        var links = s.EnumerateFormLinks().Select(f => f.FormKey).ToHashSet();
                        var expanded = new HashSet<FormKey>(links);
                        foreach (var f in links)
                            if (formLists.TryGetValue(f, out var fl))
                                expanded.UnionWith(fl.Items.Select(i => i.FormKey));
                        // an excluded item counts only when named directly: a list holding one loses it in step 6
                        return expanded.Any(f => distributed.Contains(f) || excluded.Contains(f) || (lists.ContainsKey(f) && !BaseMasters.Contains(f.ModKey) && ItemsIn(f, new HashSet<FormKey>()).Overlaps(distributed)))
                               && expanded.Any(f => lists.ContainsKey(f) && BaseMasters.Contains(f.ModKey));
                    }
                    var vm = quest.VirtualMachineAdapter;
                    var questScripts = vm.Scripts.Where(Injects).Select(s => s.Name).ToHashSet();
                    var aliasScripts = vm.Aliases.SelectMany(a => a.Scripts).Where(Injects).Select(s => s.Name).ToHashSet();
                    // A stage fragment that injects belongs to a quest made only for that: when the quest has no aliases
                    // or objectives it no longer starts with the game and its fragment loses the forms it would add.
                    var fragment = vm.Script != null && Injects(vm.Script);
                    var fragmentOff = fragment && quest.Aliases.Count == 0 && quest.Objectives.Count == 0;
                    if (fragment && !fragmentOff)
                        report.Add($"REVIEW {mod.ModKey} {quest.EditorID}: stage fragment script {vm.Script!.Name} names {kind.Noun} and base lists, quest has aliases or objectives; left as it is");
                    if (questScripts.Count == 0 && aliasScripts.Count == 0 && !fragmentOff)
                        continue;
                    var copy = questMod.Quests.GetOrAddAsOverride(quest);
                    if (fragmentOff)
                    {
                        copy.VirtualMachineAdapter!.Script!.Properties.Clear();
                        copy.Data ??= new QuestData();
                        copy.Data.Flags &= ~Quest.Flag.StartGameEnabled;
                    }
                    copy.VirtualMachineAdapter!.Scripts.RemoveAll(s => questScripts.Contains(s.Name));
                    foreach (var alias in copy.VirtualMachineAdapter.Aliases)
                        alias.Scripts.RemoveAll(s => aliasScripts.Contains(s.Name));
                    // child records (topics, scenes, branches) are their own records and stay as they are
                    copy.DialogTopics.Clear();
                    copy.DialogBranches.Clear();
                    copy.Scenes.Clear();
                    report.Add($"QUEST  {mod.ModKey} {quest.EditorID} [{string.Join(",", questScripts.Concat(aliasScripts.Select(a => "alias " + a)).Concat(fragmentOff ? new[] { "fragment " + vm.Script!.Name } : Array.Empty<string>()))}]: injector scripts removed");
                }
            }

            // 6. excluded items out of every leveled list that holds them, on top of this patch's own changes to it.
            // Copies added to the world always stay: a mod's list reached from something placed in the world (a placed
            // reference of the list, a placed container or actor holding it, a quest alias that creates or carries it)
            // keeps its entries. Base game and DLC lists are the distribution itself and never count as placed.
            var placedLists = PlacedLists(mods, lists, cache);
            foreach (var l in lists.Values.Where(l => (l.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Any(e => excluded.Contains(e.Data?.Reference.FormKey ?? FormKey.Null))))
            {
                if (placedLists.Contains(l.FormKey))
                {
                    report.Add($"KEEP {l.EditorID}: hands out copies placed in the world, excluded {kind.Noun} stay in it");
                    continue;
                }
                var copy = patch.LeveledItems.GetOrAddAsOverride(l);
                var before = copy.Entries!.Count;
                copy.Entries = copy.Entries.Where(e => !excluded.Contains(e.Data?.Reference.FormKey ?? FormKey.Null)).ToExtendedList();
                report.Add($"EXCLUDE {l.EditorID}: {before - copy.Entries.Count} excluded entries removed");
            }
            foreach (var key in excluded)
                report.Add($"EXCLUDED {key.ModKey} {(kind.Resolve(cache, key) is { } excludedItem ? excludedItem.EditorID : key.ToString())}");

            // 7. the kind's own plugins built from the distributed items
            var extraMods = kind.Extra(distributed.Where(items.ContainsKey).Select(f => items[f]).ToList(), cache, mods, loadOrder, stem, report);

            // pools first: the main patch has them as masters; every output loads after the inputs, pools before the main patch
            Directory.CreateDirectory(dir);
            var ordering = mods.Select(m => m.ModKey).Concat(poolMods.Select(m => m.ModKey)).ToList();
            var outputs = new List<string>();
            foreach (var mod in poolMods.Concat(questMods).Concat(extraMods).Where(m => m.EnumerateMajorRecords().Any()))
            {
                var path = Path.Combine(dir, mod.ModKey.FileName);
                mod.WriteToBinary(path, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(ordering) });
                outputs.Add($"{mod.ModKey.FileName} ({mod.EnumerateMajorRecords().Count()} records, {PluginHeader.Masters(path).Count} masters)");
            }
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(ordering) });
            outputs.Add($"{outName} ({patch.EnumerateMajorRecords().Count()} records, {PluginHeader.Masters(outPath).Count} masters)");
            File.WriteAllLines(reportPath, report);
            Console.WriteLine($"{kind.Noun} {items.Count}, units {units.Count}, pooled {pools.Values.Sum(p => p.Count)} under {pools.Count} anchors, "
                              + $"injector quests {questMods.Sum(m => m.Quests.Count)}, extra plugins {extraMods.Count}; report {reportPath}");
            foreach (var o in outputs)
                Console.WriteLine($"  written {o}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }

    // the anchor holds the pool once per vanilla entry, at that entry's level
    private static void AddPool(List<LeveledItemEntry> kept, FormKey pool)
    {
        var vanillaLevels = kept.Select(e => e.Data?.Level ?? 1).DefaultIfEmpty((short)1).ToList();
        foreach (var level in vanillaLevels)
            kept.Add(Entry(pool, level));
    }

    // Groups plugins in load order so each group, with the base masters, stays well under the 254-master limit.
    private static List<List<ModKey>> Chunk(IEnumerable<ModKey> plugins, IReadOnlyList<IFallout4ModDisposableGetter> mods)
    {
        const int Limit = 230;
        var order = mods.Select((m, i) => (m.ModKey, i)).ToDictionary(x => x.ModKey, x => x.i);
        var chunks = new List<List<ModKey>>();
        foreach (var p in plugins.OrderBy(p => order[p]))
        {
            if (chunks.Count == 0 || chunks[^1].Count >= Limit)
                chunks.Add(new List<ModKey>());
            chunks[^1].Add(p);
        }
        return chunks;
    }

    private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

    private static LeveledItemEntry Entry(FormKey item, short level, short count = 1) => new()
    {
        Data = new LeveledItemEntryData { Level = level, Count = count, Reference = new FormLink<IItemGetter>(item) },
    };

    // The mods' leveled lists that hand out copies placed in the world: from every placed reference and actor and every
    // quest reference alias of a mod, through containers, actors' items and outfits and nested lists, never into the
    // base game and DLC.
    private static HashSet<FormKey> PlacedLists(List<IFallout4ModDisposableGetter> mods, Dictionary<FormKey, ILeveledItemGetter> lists,
        ILinkCache<IFallout4Mod, IFallout4ModGetter> cache)
    {
        var queue = new Queue<FormKey>();
        foreach (var mod in mods.Where(m => !BaseMasters.Contains(m.ModKey)))
        {
            foreach (var placed in mod.EnumerateMajorRecords<IPlacedObjectGetter>())
            {
                queue.Enqueue(placed.Base.FormKey);
                // XLIB: the list a placed copy rolls its version from
                queue.Enqueue(placed.LeveledItemBaseObject.FormKey);
            }
            foreach (var actor in mod.EnumerateMajorRecords<IPlacedNpcGetter>())
                queue.Enqueue(actor.Base.FormKey);
            foreach (var alias in mod.Quests.SelectMany(q => q.Aliases ?? Array.Empty<IAQuestAliasGetter>()).OfType<IQuestReferenceAliasGetter>())
            {
                if (alias.CreateReferenceToObject is { } create)
                    queue.Enqueue(create.Object.FormKey);
                foreach (var item in alias.Items ?? Array.Empty<IContainerEntryGetter>())
                    queue.Enqueue(item.Item.Item.FormKey);
            }
        }
        var seen = new HashSet<FormKey>();
        var found = new HashSet<FormKey>();
        while (queue.TryDequeue(out var key))
        {
            if (key.IsNull || BaseMasters.Contains(key.ModKey) || !seen.Add(key))
                continue;
            IEnumerable<FormKey> inner = Array.Empty<FormKey>();
            if (lists.TryGetValue(key, out var list))
            {
                found.Add(key);
                inner = (list.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => e.Data?.Reference.FormKey ?? FormKey.Null);
            }
            else if (cache.TryResolve<IContainerGetter>(key, out var container))
                inner = (container.Items ?? Array.Empty<IContainerEntryGetter>()).Select(i => i.Item.Item.FormKey);
            else if (cache.TryResolve<INpcGetter>(key, out var npc))
            {
                inner = (npc.Items ?? Array.Empty<IContainerEntryGetter>()).Select(i => i.Item.Item.FormKey);
                if (cache.TryResolve<IOutfitGetter>(npc.DefaultOutfit.FormKey, out var outfit))
                    inner = inner.Concat((outfit.Items ?? Array.Empty<IFormLinkGetter<IOutfitTargetGetter>>()).Select(i => i.FormKey));
            }
            foreach (var next in inner)
                queue.Enqueue(next);
        }
        return found;
    }

    private static bool IsExcluded(string editorId, ModKey plugin, DistributionRules rules) =>
        (rules.Overrides.TryGetValue(editorId, out var byId) && byId == "exclude")
        || (rules.Overrides.TryGetValue(plugin.FileName.String, out var byPlugin) && byPlugin == "exclude");
}
