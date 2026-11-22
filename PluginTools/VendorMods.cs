using System.Text.RegularExpressions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Noggog;

namespace PluginTools;

/// <summary>
/// Gun vendors stock every weapon mod: the loose mod item of each weapon mod in the load order (the misc item a mod
/// becomes when it is taken off at a bench) goes into "use all" leveled lists, and the root list is added to every
/// vendor container that stocks guns, so each restock brings one of each. The lists live in "&lt;stem&gt;_ListsN.esp"
/// plugins of up to 230 masters each (their items come from hundreds of plugins), the root list and the container
/// overrides in --out. Legendary mods, mod collections and
/// mods without a named loose mod item are left out; so are the empty parts of Remove Weapon Mods, which have none.
/// Vendors' buy/sell lists are only reported: one that would refuse loose mods is listed.
/// </summary>
public static class VendorMods
{
    private static readonly Regex Legendary = new("(?i)legendary");
    private const int ListSize = 255;
    private const int MasterLimit = 230;

    public static int Run(Mo2Profile mo2, string outPath, string reportPath)
    {
        var outName = Path.GetFileName(outPath);
        var stem = Path.GetFileNameWithoutExtension(outName);
        // its own earlier outputs are no input
        bool Own(string p) => p.Equals(outName, StringComparison.OrdinalIgnoreCase)
                              || Regex.IsMatch(p, $"^{Regex.Escape(stem)}_Lists\\d+\\.esp$", RegexOptions.IgnoreCase);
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

            // 1. the loose mod items, by plugin then editor ID
            var loose = loadOrder.PriorityOrder.AObjectModification().WinningOverrides().OfType<IWeaponModificationGetter>()
                .Where(o => (o.MajorRecordFlagsRaw & PartLevels.ModCollectionFlag) == 0 && !Legendary.IsMatch(o.EditorID ?? "") && !o.LooseMod.IsNull)
                .Select(o => cache.TryResolve<IMiscItemGetter>(o.LooseMod.FormKey, out var m) ? m : null)
                .OfType<IMiscItemGetter>()
                .Where(m => !string.IsNullOrWhiteSpace(m.Name?.String) && !Legendary.IsMatch(m.EditorID ?? ""))
                .DistinctBy(m => m.FormKey)
                .OrderBy(m => m.FormKey.ModKey.FileName.String, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.EditorID)
                .ToList();

            // the lists go into "<stem>_ListsN.esp" plugins, a new one whenever the next plugin's items would take the
            // current one past the master limit; each has its own root list, and --out's root list holds those
            static LeveledItem NewList(Fallout4Mod owner, string editorId, IEnumerable<FormKey> items)
            {
                var l = new LeveledItem(owner.GetNextFormKey(), Fallout4Release.Fallout4)
                {
                    EditorID = editorId,
                    Flags = LeveledItem.Flag.UseAll,
                    Entries = items.Select(i => new LeveledItemEntry { Data = new LeveledItemEntryData { Level = 1, Count = 1, Reference = i.ToLink<IItemGetter>() } }).ToExtendedList(),
                };
                owner.LeveledItems.Add(l);
                return l;
            }
            var chunks = new List<List<IMiscItemGetter>>();
            var chunkPlugins = new HashSet<ModKey>();
            foreach (var byPlugin in loose.GroupBy(m => m.FormKey.ModKey))
            {
                if (chunks.Count == 0 || chunkPlugins.Count >= MasterLimit)
                {
                    chunks.Add([]);
                    chunkPlugins.Clear();
                }
                chunks[^1].AddRange(byPlugin);
                chunkPlugins.Add(byPlugin.Key);
            }
            var listMods = new List<Fallout4Mod>();
            var roots = new List<FormKey>();
            var listCount = 0;
            foreach (var chunk in chunks)
            {
                var n = listMods.Count + 1;
                var owner = new Fallout4Mod(ModKey.FromFileName($"{stem}_Lists{n}.esp"), Fallout4Release.Fallout4) { IsSmallMaster = true };
                owner.ModHeader.Author = "plugin_tools vendor-mods";
                var subs = chunk.Chunk(ListSize).Select((c, i) => NewList(owner, $"{stem}_{n}_{i + 1:000}", c.Select(m => m.FormKey))).ToList();
                roots.Add(NewList(owner, $"{stem}_{n}", subs.Select(s => s.FormKey)).FormKey);
                listMods.Add(owner);
                listCount += subs.Count;
            }
            report.Add($"LISTS {loose.Count} loose mods from {loose.Select(m => m.FormKey.ModKey).Distinct().Count()} plugins in {listCount} lists, "
                       + $"{listMods.Count} plugins");

            // 2. vendors whose container stocks guns
            var leveled = loadOrder.PriorityOrder.LeveledItem().WinningOverrides().ToDictionary(l => l.FormKey);
            var gunCache = new Dictionary<FormKey, bool>();
            bool HasGun(FormKey f, HashSet<FormKey> path)
            {
                if (gunCache.TryGetValue(f, out var known))
                    return known;
                if (cache.TryResolve<IWeaponGetter>(f, out var w))
                    return gunCache[f] = !w.Flags.HasFlag(Weapon.Flag.NotPlayable) && !w.Ammo.IsNull;
                if (!leveled.TryGetValue(f, out var l) || !path.Add(f))
                    return false;
                var has = (l.Entries ?? []).Any(e => e.Data != null && HasGun(e.Data.Reference.FormKey, path));
                path.Remove(f);
                return gunCache[f] = has;
            }
            var looseKeywords = loose.SelectMany(m => m.Keywords ?? []).Select(k => k.FormKey).ToHashSet();
            var refs = loadOrder.PriorityOrder.PlacedObject().WinningOverrides().ToDictionary(r => r.FormKey);
            var containers = new Dictionary<FormKey, IContainerGetter>();
            foreach (var fact in loadOrder.PriorityOrder.Faction().WinningOverrides())
            {
                if (!fact.Flags.HasFlag(Faction.FactionFlag.Vendor) || fact.MerchantContainer.IsNull
                    || !refs.TryGetValue(fact.MerchantContainer.FormKey, out var r) || !cache.TryResolve<IContainerGetter>(r.Base.FormKey, out var cont)
                    || !(cont.Items ?? []).Any(i => HasGun(i.Item.Item.FormKey, new HashSet<FormKey>())))
                    continue;
                containers.TryAdd(cont.FormKey, cont);
                // a loose mod is bought when the list excludes none of its keywords (an exclusion list) or names one
                var listed = cache.TryResolve<IFormListGetter>(fact.VendorBuySellList.FormKey, out var fl)
                    ? fl.Items.Select(i => i.FormKey).ToHashSet() : new HashSet<FormKey>();
                var everythingNotInList = fact.VendorValues?.BuySellEverythingNotInList ?? false;
                var buys = everythingNotInList ? !listed.Overlaps(looseKeywords) : listed.Overlaps(looseKeywords);
                report.Add($"VENDOR {fact.EditorID} [{fact.FormKey}] container {cont.EditorID} [{cont.FormKey}]" + (buys ? "" : "; its buy/sell list refuses loose mods"));
            }

            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools vendor-mods";
            var root = NewList(patch, stem, roots);
            foreach (var cont in containers.Values.OrderBy(c => c.FormKey.ToString()))
            {
                var copy = patch.Containers.GetOrAddAsOverride(cont);
                copy.Items ??= new ExtendedList<ContainerEntry>();
                copy.Items.Add(new ContainerEntry { Item = new ContainerItem { Item = root.ToLink<IItemGetter>(), Count = 1 } });
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            var order = mods.Select(m => m.ModKey).Concat(listMods.Select(m => m.ModKey)).ToList();
            // the number of list plugins follows the load order: earlier outputs go first
            foreach (var old in Directory.GetFiles(dir, $"{stem}_Lists*.esp"))
                File.Delete(old);
            var written = new List<string>();
            foreach (var m in listMods)
            {
                var path = Path.Combine(dir, m.ModKey.FileName);
                m.WriteToBinary(path, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(order) });
                written.Add($"{m.ModKey.FileName} ({PluginHeader.Masters(path).Count} masters)");
            }
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(order) });
            File.WriteAllLines(reportPath, report);
            Console.WriteLine($"{loose.Count} loose mods in {listCount} lists ({string.Join(", ", written)}); "
                              + $"{containers.Count} gun vendor containers stock them ({outName}, {PluginHeader.Masters(outPath).Count} masters); report {reportPath}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
