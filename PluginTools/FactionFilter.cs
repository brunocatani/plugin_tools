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

/// <summary>
/// Limits the mod gear every NPC can spawn with to what its faction may carry, after the weapon and armor
/// distributions. Mod items reach NPCs only through the distributions' generated lists (plugins named ITC_...), which
/// hang under the vanilla type lists every faction shares. Each item in those lists gets a tag: its faction brand when
/// its name, editor ID or plugin names one, else its kind (a gun's from the vanilla list it was anchored to, an armor
/// piece's from its name). Each NPC inventory and outfit gets the tags every faction group reaching it allows
/// (<see cref="FactionGear"/>), and its references point to copies of its lists down to the generated ones, keeping
/// only items of those tags; vanilla items stay. Lists nothing filters stay shared, and vendors, containers and loot,
/// which no NPC inventory reaches, keep every item.
/// </summary>
public static class FactionFilter
{
    private const int MasterLimit = 230;
    // light plugins (ESL flag, header 1.0) number new records from 0x001 to 0xFFF
    private const int RecordLimit = 4000;

    public static int Run(Mo2Profile mo2, string before, string factionsPath, string weaponRulesPath, string outPath, string reportPath)
    {
        var outName = Path.GetFileName(outPath);
        var stem = Path.GetFileNameWithoutExtension(outName);
        var order = mo2.LoadOrder.ToList();
        var stop = order.FindIndex(p => p.Equals(before, StringComparison.OrdinalIgnoreCase));
        if (stop < 0)
        {
            Console.WriteLine($"{before} is not an active plugin in {mo2.ProfileDir}");
            return 2;
        }
        bool Own(string plugin) => Path.GetFileNameWithoutExtension(plugin).StartsWith(stem, StringComparison.OrdinalIgnoreCase);
        var names = order.Take(stop).Where(p => !Own(p)).ToList();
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
            var rules = FactionGearRules.Load(factionsPath);
            var anchors = JsonSerializer.Deserialize<DistributionRules>(File.ReadAllText(weaponRulesPath), DistributionRules.Json)!.Anchors;
            var npcs = loadOrder.PriorityOrder.Npc().WinningOverrides().ToList();
            var factions = new FactionGear(rules, cache, npcs);
            var lists = loadOrder.PriorityOrder.LeveledItem().WinningOverrides().ToDictionary(l => l.FormKey);
            static bool Generated(FormKey k) => k.ModKey.FileName.String.StartsWith("ITC_", StringComparison.OrdinalIgnoreCase);
            IEnumerable<FormKey> Refs(ILeveledItemGetter l) =>
                (l.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => e.Data?.Reference.FormKey ?? FormKey.Null).Where(f => !f.IsNull);

            // a gun's kind is that of the anchor whose generated pools hold it
            var gunKind = new Dictionary<FormKey, string>();
            void MarkPool(FormKey list, string kind, HashSet<FormKey> seen)
            {
                if (!seen.Add(list) || !lists.TryGetValue(list, out var l))
                    return;
                foreach (var r in Refs(l))
                    if (lists.ContainsKey(r))
                        MarkPool(r, kind, seen);
                    else
                        gunKind.TryAdd(r, kind);
            }
            foreach (var (anchor, form) in anchors)
            {
                if (!rules.WeaponKinds.TryGetValue(anchor, out var kind))
                    throw new InvalidOperationException($"{factionsPath}: no weaponKinds entry for {anchor}");
                if (lists.TryGetValue(FormKey.Factory(form), out var a))
                    foreach (var r in Refs(a).Where(r => Generated(r) && lists.ContainsKey(r)))
                        MarkPool(r, kind, new HashSet<FormKey>());
            }

            // the tag of an item in a generated list; null for anything else (kept)
            var tagMemo = new Dictionary<FormKey, string?>();
            string? TagOf(FormKey item)
            {
                if (tagMemo.TryGetValue(item, out var known))
                    return known;
                string? tag = null;
                if (cache.TryResolve<IWeaponGetter>(item, out var w) && gunKind.TryGetValue(item, out var kind))
                    tag = factions.Tag(w.Name?.String ?? "", w.EditorID ?? "", item.ModKey.FileName.String, kind);
                else if (cache.TryResolve<IArmorGetter>(item, out var a))
                    tag = factions.Tag(a.Name?.String ?? "", a.EditorID ?? "", item.ModKey.FileName.String, factions.ArmorKind(a.Name?.String ?? "", a.EditorID ?? ""));
                return tagMemo[item] = tag;
            }

            // whether a list leads to a generated list
            var poolMemo = new Dictionary<FormKey, bool>();
            bool LeadsToPool(FormKey list)
            {
                if (poolMemo.TryGetValue(list, out var known))
                    return known;
                poolMemo[list] = false;
                return poolMemo[list] = lists.TryGetValue(list, out var l) && Refs(l).Any(r => lists.ContainsKey(r) && (Generated(r) || LeadsToPool(r)));
            }

            // Outputs: a record goes to the first output from `from` on whose masters stay under the limit, so a list
            // only ever points to copies in its own or earlier outputs.
            var outputs = new List<(Fallout4Mod Mod, HashSet<ModKey> Masters, int Records)>();
            int Pick(IEnumerable<ModKey> refs, int from)
            {
                var need = refs.ToHashSet();
                for (var i = from; i < outputs.Count; i++)
                {
                    var (mod, masters, count) = outputs[i];
                    var extra = need.Where(m => m != mod.ModKey && !masters.Contains(m)).ToList();
                    if (masters.Count + extra.Count <= MasterLimit && count < RecordLimit)
                    {
                        masters.UnionWith(extra);
                        outputs[i] = (mod, masters, count + 1);
                        return i;
                    }
                }
                var name = outputs.Count == 0 ? outName : $"{stem}_{outputs.Count + 1}.esp";
                var added = new Fallout4Mod(ModKey.FromFileName(name), Fallout4Release.Fallout4) { IsSmallMaster = true };
                added.ModHeader.Author = "plugin_tools faction-gear";
                outputs.Add((added, need, 1));
                return outputs.Count - 1;
            }
            int OutputOf(FormKey k) => outputs.FindIndex(o => o.Mod.ModKey == k.ModKey);

            static string KeyOf(IEnumerable<string> tags) => string.Join("+", tags.OrderBy(t => t));
            static string Label(string key) => key.Length == 0 ? "None" : Regex.Replace(key.Replace("brand:", ""), "[^A-Za-z0-9+]", "").Replace("+", "_");

            // A list's copy keeping only items of the tags under it: the same list when nothing under it changes, null
            // when nothing is left.
            var copies = new Dictionary<(FormKey, string), FormKey?>();
            var copyCount = 0;
            FormKey? Filtered(FormKey list, HashSet<string> tags, string key)
            {
                if (copies.TryGetValue((list, key), out var known))
                    return known;
                copies[(list, key)] = list;   // a cycle back to this list keeps it as it is
                var l = lists[list];
                var generated = Generated(list);
                var entries = new List<LeveledItemEntry>();
                var changed = false;
                var minOutput = 0;
                foreach (var e in l.Entries ?? Array.Empty<ILeveledItemEntryGetter>())
                {
                    var r = e.Data?.Reference.FormKey ?? FormKey.Null;
                    if (r.IsNull)
                        continue;
                    var target = r;
                    if (lists.ContainsKey(r) && (Generated(r) || LeadsToPool(r)))
                    {
                        if (Filtered(r, tags, key) is not { } f)
                        {
                            changed = true;
                            continue;
                        }
                        if (f != r)
                        {
                            changed = true;
                            target = f;
                            minOutput = Math.Max(minOutput, OutputOf(f));
                        }
                    }
                    else if (generated && !lists.ContainsKey(r) && TagOf(r) is { } t && !tags.Contains(t))
                    {
                        changed = true;
                        continue;
                    }
                    var copy = (LeveledItemEntry)e.DeepCopy();
                    copy.Data!.Reference.SetTo(target);
                    entries.Add(copy);
                }
                FormKey? result = changed ? null : list;
                if (changed && entries.Count > 0)
                {
                    var refs = l.EnumerateFormLinks().Select(f => f.FormKey.ModKey).Concat(entries.Select(e => e.Data!.Reference.FormKey.ModKey));
                    var output = outputs[Pick(refs, minOutput)].Mod;
                    var dup = l.Duplicate(output.GetNextFormKey());
                    dup.EditorID = $"{l.EditorID}_F_{Label(key)}";
                    dup.Entries = entries.ToExtendedList();
                    output.LeveledItems.Add(dup);
                    copyCount++;
                    result = dup.FormKey;
                }
                return copies[(list, key)] = result;
            }

            // An entry of a root (NPC inventory, outfit) that leads to a generated list: its filtered copy. Returns the
            // new targets (null: drop the entry) and the output the root must go to at least.
            (Dictionary<FormKey, FormKey?> Map, int MinOutput) Remap(IEnumerable<FormKey> targets, HashSet<string> tags)
            {
                var key = KeyOf(tags);
                var map = new Dictionary<FormKey, FormKey?>();
                var minOutput = 0;
                foreach (var r in targets.Distinct().Where(r => lists.ContainsKey(r) && (Generated(r) || LeadsToPool(r))))
                {
                    var f = Filtered(r, tags, key);
                    if (f == r)
                        continue;
                    map[r] = f;
                    if (f is { } k)
                        minOutput = Math.Max(minOutput, OutputOf(k));
                }
                return (map, minOutput);
            }

            var rootCounts = new Dictionary<string, int>();
            void Count(string groups, HashSet<string> tags)
            {
                var line = $"{groups} -> {(tags.Count == 0 ? "vanilla only" : string.Join(",", tags.OrderBy(t => t)))}";
                rootCounts[line] = rootCounts.GetValueOrDefault(line) + 1;
            }
            string GroupsText(FormKey k) => string.Join(",", factions.GroupsOf(k).Keys.OrderBy(g => g));
            string CountsText(FormKey k) => string.Join(", ", factions.GroupsOf(k).OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"));

            var npcRoots = 0;
            foreach (var npc in npcs)
            {
                // an NPC taking its inventory from a template never uses its own items
                if (npc.UseTemplateActors.HasFlag(Npc.TemplateActorType.Inventory)
                    && !(npc.TemplateActors?.InventoryTemplate.IsNull == false ? npc.TemplateActors.InventoryTemplate.FormKey : npc.DefaultTemplate.FormKey).IsNull)
                    continue;
                if (factions.TagsFor(npc.FormKey) is not { } tags)
                    continue;
                var (map, minOutput) = Remap((npc.Items ?? Array.Empty<IContainerEntryGetter>()).Select(i => i.Item.Item.FormKey), tags);
                if (map.Count == 0)
                    continue;
                var refs = npc.EnumerateFormLinks().Select(f => f.FormKey.ModKey).Append(npc.FormKey.ModKey)
                    .Concat(map.Values.Where(v => v != null).Select(v => v!.Value.ModKey));
                var copy = outputs[Pick(refs, minOutput)].Mod.Npcs.GetOrAddAsOverride(npc);
                copy.Items = copy.Items!.Where(i => !map.TryGetValue(i.Item.Item.FormKey, out var t) || t != null).ToExtendedList();
                foreach (var i in copy.Items.Where(i => map.ContainsKey(i.Item.Item.FormKey)))
                    i.Item.Item.SetTo(map[i.Item.Item.FormKey]!.Value);
                npcRoots++;
                Count(GroupsText(npc.FormKey), tags);
                if (factions.GroupsOf(npc.FormKey).Count > 1)
                    report.Add($"SHARED NPC {npc.EditorID} [{npc.FormKey}]: {CountsText(npc.FormKey)} -> {string.Join(",", tags.OrderBy(x => x))}");
            }
            var outfitRoots = 0;
            foreach (var o in loadOrder.PriorityOrder.Outfit().WinningOverrides())
            {
                if (factions.TagsFor(o.FormKey) is not { } tags)
                    continue;
                var (map, minOutput) = Remap((o.Items ?? Array.Empty<IFormLinkGetter<IOutfitTargetGetter>>()).Select(i => i.FormKey), tags);
                if (map.Count == 0)
                    continue;
                var refs = o.EnumerateFormLinks().Select(f => f.FormKey.ModKey).Append(o.FormKey.ModKey)
                    .Concat(map.Values.Where(v => v != null).Select(v => v!.Value.ModKey));
                var copy = outputs[Pick(refs, minOutput)].Mod.Outfits.GetOrAddAsOverride(o);
                copy.Items = copy.Items!.Where(i => !map.TryGetValue(i.FormKey, out var t) || t != null)
                    .Select(i => map.TryGetValue(i.FormKey, out var t) ? (IFormLinkGetter<IOutfitTargetGetter>)new FormLink<IOutfitTargetGetter>(t!.Value) : i)
                    .ToExtendedList();
                outfitRoots++;
                Count(GroupsText(o.FormKey), tags);
                if (factions.GroupsOf(o.FormKey).Count > 1)
                    report.Add($"SHARED outfit {o.EditorID} [{o.FormKey}]: {CountsText(o.FormKey)} -> {string.Join(",", tags.OrderBy(x => x))}");
            }

            foreach (var g in tagMemo.Values.Where(t => t != null).GroupBy(t => t!).OrderBy(g => g.Key))
                report.Add($"TAG    {g.Key}: {g.Count()} items");
            foreach (var (k, v) in rootCounts.OrderByDescending(kv => kv.Value))
                report.Add($"ROOTS  {v,5}  {k}");

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            // an earlier run's extra outputs this run does not write would load stale records
            foreach (var stale in Directory.GetFiles(dir, $"{stem}_*.esp").Where(p => outputs.All(o => !o.Mod.ModKey.FileName.String.Equals(Path.GetFileName(p), StringComparison.OrdinalIgnoreCase))))
                File.Delete(stale);
            var ordering = mods.Select(m => m.ModKey).Concat(outputs.Select(o => o.Mod.ModKey)).ToList();
            var written = new List<string>();
            foreach (var (mod, _, _) in outputs)
            {
                var path = Path.Combine(dir, mod.ModKey.FileName);
                mod.WriteToBinary(path, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(ordering) });
                written.Add($"{mod.ModKey.FileName} ({mod.EnumerateMajorRecords().Count()} records, {PluginHeader.Masters(path).Count} masters)");
            }
            File.WriteAllLines(reportPath, report);
            Console.WriteLine($"NPC inventories {npcRoots}, outfits {outfitRoots}, list copies {copyCount}; report {reportPath}");
            foreach (var w in written)
                Console.WriteLine($"  written {w}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
