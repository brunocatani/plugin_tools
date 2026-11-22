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
/// Gun vendors stock weapon mods as loose mod items (the misc item a weapon mod becomes when it is taken off at a
/// bench), a few that change at every restock: every vendor whose container stocks guns gets a mirror of its gun
/// lists, the same list tree with the same flags, chances, levels and counts, each gun replaced by a list that rolls
/// ModsPerGun random mods of that gun (the parts in its object templates, through mod collections, and every mod whose
/// target keywords name one of its keywords, the workbench's test). A restock rolls the mirror as it rolls the guns, so
/// it brings a few mods for each of about as many guns as the vendor stocks at once, the vendor's own kind of guns,
/// modded guns included. No vendor stocks the whole catalogue: tens of thousands of items, whose restock froze the game
/// for seconds on the bench, and no vendor would carry it.
/// Item lists live in "&lt;stem&gt;_ListsN.esp" plugins split by the plugin that defines each item (up to 230 masters and
/// 2000 records each), mirrored and root lists in "&lt;stem&gt;_RootsN.esp", the container overrides in --out. Legendary
/// mods, mod collections and mods without a named loose mod item are left out; so are the empty parts of Remove
/// Weapon Mods, which have none. Vendors' buy/sell lists are only reported.
/// </summary>
public static class VendorMods
{
    private static readonly Regex Legendary = new("(?i)legendary");
    private const int ListSize = 255;
    private const int MasterLimit = 230;
    // new light plugin records run from 0x800 to 0xFFF
    private const int MaxRecords = 2000;
    // the random mods one rolled gun brings
    private const short ModsPerGun = 3;

    public static int Run(Mo2Profile mo2, string outPath, string reportPath)
    {
        var outName = Path.GetFileName(outPath);
        var stem = Path.GetFileNameWithoutExtension(outName);
        // its own earlier outputs are no input
        bool Own(string p) => p.Equals(outName, StringComparison.OrdinalIgnoreCase)
                              || Regex.IsMatch(p, $"^{Regex.Escape(stem)}_(Lists|Roots)\\d+\\.esp$", RegexOptions.IgnoreCase);
        var names = mo2.LoadOrder.Where(p => !Own(p)).ToList();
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
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var report = new List<string>();

            // 1. weapon mods with a named loose mod item
            var looseOf = new Dictionary<FormKey, IMiscItemGetter>();
            var omods = new List<IWeaponModificationGetter>();
            foreach (var o in loadOrder.PriorityOrder.AObjectModification().WinningOverrides().OfType<IWeaponModificationGetter>())
            {
                if ((o.MajorRecordFlagsRaw & PartLevels.ModCollectionFlag) != 0 || Legendary.IsMatch(o.EditorID ?? "") || o.LooseMod.IsNull
                    || !cache.TryResolve<IMiscItemGetter>(o.LooseMod.FormKey, out var misc)
                    || string.IsNullOrWhiteSpace(misc.Name?.String) || Legendary.IsMatch(misc.EditorID ?? ""))
                    continue;
                looseOf[o.FormKey] = misc;
                omods.Add(o);
            }
            var catalogue = looseOf.Values.DistinctBy(m => m.FormKey).ToList();
            var sortName = catalogue.ToDictionary(m => m.FormKey, m => (m.FormKey.ModKey.FileName.String, m.EditorID ?? ""));
            // the mods a keyword lets the workbench put on a gun
            var byKeyword = new Dictionary<FormKey, List<FormKey>>();
            foreach (var o in omods)
                foreach (var k in o.TargetOmodKeywords ?? [])
                    byKeyword.GetOrAdd(k.FormKey).Add(o.FormKey);
            void TemplateParts(FormKey part, HashSet<FormKey> into, int depth)
            {
                if (depth > 8 || !cache.TryResolve<IAObjectModificationGetter>(part, out var o))
                    return;
                if (looseOf.TryGetValue(part, out var misc))
                    into.Add(misc.FormKey);
                foreach (var include in o.Includes ?? [])
                    TemplateParts(include.Mod.FormKey, into, depth + 1);
            }
            HashSet<FormKey> ModsOf(IWeaponGetter gun)
            {
                var set = new HashSet<FormKey>();
                foreach (var include in (gun.ObjectTemplates ?? []).SelectMany(t => t.Includes))
                    TemplateParts(include.Mod.FormKey, set, 0);
                foreach (var k in gun.Keywords ?? [])
                    foreach (var o in byKeyword.GetValueOrDefault(k.FormKey) ?? [])
                        set.Add(looseOf[o].FormKey);
                return set;
            }

            // 2. output plugins: item lists by the item plugins' chunk (masters), roots and mirrors, containers
            var chunkOf = new Dictionary<ModKey, int>();
            var inChunk = 0;
            foreach (var plugin in catalogue.Select(m => m.FormKey.ModKey).Distinct().OrderBy(k => k.FileName.String, StringComparer.OrdinalIgnoreCase))
            {
                if (chunkOf.Count > 0 && inChunk >= MasterLimit)
                    inChunk = 0;
                chunkOf[plugin] = chunkOf.Count == 0 ? 0 : chunkOf.Values.Max() + (inChunk == 0 ? 1 : 0);
                inChunk++;
            }
            var listOwners = new Dictionary<int, List<Fallout4Mod>>();
            var listPlugins = new List<Fallout4Mod>();
            var rootPlugins = new List<Fallout4Mod>();
            Fallout4Mod NewPlugin(List<Fallout4Mod> family, string kind)
            {
                var m = new Fallout4Mod(ModKey.FromFileName($"{stem}_{kind}{family.Count + 1}.esp"), Fallout4Release.Fallout4)
                    { IsSmallMaster = true, ModHeader = { Author = "plugin_tools vendor-mods" } };
                family.Add(m);
                return m;
            }
            Fallout4Mod ListOwner(int chunk)
            {
                var owners = listOwners.GetOrAdd(chunk);
                if (owners.Count == 0 || owners[^1].LeveledItems.Count >= MaxRecords)
                    owners.Add(NewPlugin(listPlugins, "Lists"));
                return owners[^1];
            }
            Fallout4Mod RootOwner() =>
                rootPlugins.Count == 0 || rootPlugins[^1].LeveledItems.Count >= MaxRecords ? NewPlugin(rootPlugins, "Roots") : rootPlugins[^1];
            static LeveledItem Add(Fallout4Mod owner, LeveledItem l)
            {
                owner.LeveledItems.Add(l);
                return l;
            }
            static LeveledItemEntry Entry(FormKey item, short level = 1, short count = 1, Percent? chanceNone = null) =>
                new() { Data = new LeveledItemEntryData { Level = level, Count = count, ChanceNone = chanceNone ?? Percent.Zero, Reference = item.ToLink<IItemGetter>() } };
            // a list that gives one random entry per roll; an entry naming it with count N rolls it N times
            LeveledItem Pick(Fallout4Mod owner, string editorId, IEnumerable<FormKey> items) =>
                Add(owner, new LeveledItem(owner.GetNextFormKey(), Fallout4Release.Fallout4)
                {
                    EditorID = editorId, Flags = LeveledItem.Flag.CalculateForEachItemInCount, Entries = items.Select(i => Entry(i)).ToExtendedList(),
                });
            var listCount = 0;
            // a gun's mods: random-pick lists in the item plugins' chunks, joined by a random-pick root when there are several
            FormKey ItemLists(string id, IEnumerable<FormKey> items)
            {
                var subs = new List<FormKey>();
                foreach (var byChunk in items.GroupBy(i => chunkOf[i.ModKey]).OrderBy(g => g.Key))
                {
                    var sorted = byChunk.OrderBy(i => sortName[i].Item1, StringComparer.OrdinalIgnoreCase).ThenBy(i => sortName[i].Item2);
                    foreach (var (part, n) in sorted.Chunk(ListSize).Select((c, n) => (c, n)))
                        subs.Add(Pick(ListOwner(byChunk.Key), $"{stem}_{id}_{byChunk.Key + 1}_{n + 1:000}", part).FormKey);
                }
                listCount += subs.Count;
                if (subs.Count == 1)
                    return subs[0];
                if (subs.Count > ListSize)
                    throw new InvalidOperationException($"{id}: {subs.Count} lists, more than one root list holds");
                listCount++;
                return Pick(RootOwner(), $"{stem}_{id}", subs).FormKey;
            }
            string Id(IMajorRecordGetter r) => Regex.Replace(r.EditorID ?? r.FormKey.ID.ToString("X6"), "[^A-Za-z0-9_]", "");

            var leveled = loadOrder.PriorityOrder.LeveledItem().WinningOverrides().ToDictionary(l => l.FormKey);
            var gunLists = new Dictionary<FormKey, FormKey?>();
            FormKey? GunMods(IWeaponGetter gun)
            {
                if (gunLists.TryGetValue(gun.FormKey, out var known))
                    return known;
                var items = ModsOf(gun);
                return gunLists[gun.FormKey] = items.Count == 0 ? null : ItemLists("Gun_" + Id(gun), items);
            }
            // the guns with mods a list can roll, for the report
            var gunsIn = new Dictionary<FormKey, HashSet<FormKey>>();
            HashSet<FormKey> GunsIn(FormKey item, HashSet<FormKey> path)
            {
                if (cache.TryResolve<IWeaponGetter>(item, out var w))
                    return gunLists.GetValueOrDefault(w.FormKey) != null ? [w.FormKey] : [];
                if (gunsIn.TryGetValue(item, out var known))
                    return known;
                if (!leveled.TryGetValue(item, out var list) || !path.Add(item))
                    return [];
                var set = new HashSet<FormKey>();
                foreach (var e in list.Entries ?? [])
                    if (e.Data != null)
                        set.UnionWith(GunsIn(e.Data.Reference.FormKey, path));
                path.Remove(item);
                return gunsIn[item] = set;
            }
            // the mirror of a gun list: guns become their mods' lists, gun lists their mirrors, everything else goes
            var mirrors = new Dictionary<FormKey, FormKey?>();
            FormKey? Mirror(FormKey item, HashSet<FormKey> path)
            {
                if (cache.TryResolve<IWeaponGetter>(item, out var w))
                {
                    if (w.Flags.HasFlag(Weapon.Flag.NotPlayable) || w.Ammo.IsNull)
                        return null;
                    return GunMods(w);
                }
                if (!leveled.TryGetValue(item, out var list))
                    return null;
                if (mirrors.TryGetValue(item, out var known))
                    return known;
                if (!path.Add(item))
                    return null;
                var entries = new ExtendedList<LeveledItemEntry>();
                foreach (var e in list.Entries ?? [])
                {
                    if (e.Data == null || Mirror(e.Data.Reference.FormKey, path) is not { } m)
                        continue;
                    // a rolled gun gives ModsPerGun random mods of its own; a list keeps its count of rolls
                    var count = leveled.ContainsKey(e.Data.Reference.FormKey) ? e.Data.Count : ModsPerGun;
                    entries.Add(Entry(m, e.Data.Level, count, e.Data.ChanceNone));
                }
                path.Remove(item);
                if (entries.Count == 0)
                    return mirrors[item] = null;
                var owner = RootOwner();
                var copy = Add(owner, new LeveledItem(owner.GetNextFormKey(), Fallout4Release.Fallout4)
                {
                    EditorID = $"{stem}_{Id(list)}", Flags = list.Flags, ChanceNone = list.ChanceNone, MaxCount = list.MaxCount, Entries = entries,
                });
                if (!list.Global.IsNull)
                    copy.Global.SetTo(list.Global.FormKey);
                listCount++;
                return mirrors[item] = copy.FormKey;
            }

            // 3. vendors whose container stocks guns
            var looseKeywords = catalogue.SelectMany(m => m.Keywords ?? []).Select(k => k.FormKey).ToHashSet();
            var refs = loadOrder.PriorityOrder.PlacedObject().WinningOverrides().ToDictionary(r => r.FormKey);
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools vendor-mods";
            var done = new Dictionary<FormKey, string>();
            foreach (var fact in loadOrder.PriorityOrder.Faction().WinningOverrides())
            {
                if (!fact.Flags.HasFlag(Faction.FactionFlag.Vendor) || fact.MerchantContainer.IsNull
                    || !refs.TryGetValue(fact.MerchantContainer.FormKey, out var r) || !cache.TryResolve<IContainerGetter>(r.Base.FormKey, out var cont))
                    continue;
                if (done.TryGetValue(cont.FormKey, out var line))
                {
                    done[cont.FormKey] = line + ", " + fact.EditorID;
                    continue;
                }
                var added = new List<ContainerEntry>();
                foreach (var i in cont.Items ?? [])
                    if (Mirror(i.Item.Item.FormKey, new HashSet<FormKey>()) is { } m)
                        added.Add(new ContainerEntry { Item = new ContainerItem { Item = m.ToLink<IItemGetter>(), Count = leveled.ContainsKey(i.Item.Item.FormKey) ? i.Item.Count : ModsPerGun } });
                if (added.Count == 0)
                    continue;
                var copy = patch.Containers.GetOrAddAsOverride(cont);
                copy.Items ??= new ExtendedList<ContainerEntry>();
                copy.Items.AddRange(added);
                var guns = (cont.Items ?? []).SelectMany(i => GunsIn(i.Item.Item.FormKey, new HashSet<FormKey>())).ToHashSet();
                done[cont.FormKey] = $"VENDOR {guns.Count,4} guns  {cont.EditorID} [{cont.FormKey}]  ({fact.EditorID}";
                var listed = cache.TryResolve<IFormListGetter>(fact.VendorBuySellList.FormKey, out var fl)
                    ? fl.Items.Select(i => i.FormKey).ToHashSet() : new HashSet<FormKey>();
                var everythingNotInList = fact.VendorValues?.BuySellEverythingNotInList ?? false;
                if (everythingNotInList ? listed.Overlaps(looseKeywords) : !listed.Overlaps(looseKeywords))
                    report.Add($"REFUSES {fact.EditorID} [{fact.FormKey}]: its buy/sell list refuses loose mods");
            }
            report.AddRange(done.Values.Select(v => v + ")"));

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            var order = mods.Select(m => m.ModKey).Concat(listPlugins.Select(m => m.ModKey)).Concat(rootPlugins.Select(m => m.ModKey)).ToList();
            // the number of list and root plugins follows the load order: earlier outputs go first
            foreach (var old in Directory.GetFiles(dir, $"{stem}_*.esp").Where(f => Own(Path.GetFileName(f))))
                File.Delete(old);
            var written = new List<string>();
            foreach (var m in listPlugins.Concat(rootPlugins))
            {
                var path = Path.Combine(dir, m.ModKey.FileName);
                m.WriteToBinary(path, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(order) });
                written.Add($"{m.ModKey.FileName} ({m.LeveledItems.Count} lists, {PluginHeader.Masters(path).Count} masters)");
            }
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(order) });
            File.WriteAllLines(reportPath, report.OrderBy(l => l));
            Console.WriteLine($"{catalogue.Count} loose mods; {done.Count} gun vendor containers roll {ModsPerGun} mods per rolled gun "
                              + $"({gunLists.Count(g => g.Value != null)} guns); {listCount} lists in {string.Join(", ", written)}; "
                              + $"{outName} {patch.Containers.Count} containers, {PluginHeader.Masters(outPath).Count} masters; report {reportPath}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
