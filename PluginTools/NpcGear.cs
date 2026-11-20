using System.Text.Json;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// Read-only. Which weapons and armor each faction's NPCs can spawn with in the profile's final load order, traced by
/// <see cref="NpcReach"/>. Each item a faction reaches is written with the plugin that defines it and whether one of
/// the generated ITC lists (plugins named ITC_...) put it there. A second file (&lt;out&gt; with ".lists.json") gives
/// every leveled item list and outfit the factions that reach it.
/// </summary>
public static class NpcGear
{
    public static int Run(Mo2Profile mo2, string outPath, string? trace)
    {
        var missing = mo2.LoadOrder.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }
        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in mo2.LoadOrder)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var reach = new NpcReach(cache);
            string Edid(FormKey k) => cache.TryResolve<IMajorRecordGetter>(k, out var r) ? r.EditorID ?? "" : "";

            // faction -> items, with the NPCs that bring them; container -> factions
            var byFaction = new Dictionary<FormKey, (HashSet<FormKey> Npcs, Dictionary<FormKey, bool> Items, HashSet<FormKey> Paired)>();
            var byContainer = new Dictionary<FormKey, HashSet<FormKey>>();
            var npcs = loadOrder.PriorityOrder.Npc().WinningOverrides().ToList();
            foreach (var npc in npcs)
                foreach (var (factions, gear, paired) in reach.Actor(npc.FormKey))
                {
                    foreach (var c in gear.Containers)
                    {
                        if (!byContainer.TryGetValue(c, out var fs))
                            byContainer[c] = fs = new HashSet<FormKey>();
                        fs.UnionWith(factions);
                        if (trace != null && string.Equals(Edid(c), trace, StringComparison.OrdinalIgnoreCase))
                            Console.WriteLine($"  {trace} reached by {npc.EditorID} [{npc.FormKey}]{(paired ? "" : " (unpaired)")}: "
                                              + string.Join(", ", factions.Select(Edid)));
                    }
                    foreach (var f in factions)
                    {
                        if (!byFaction.TryGetValue(f, out var entry))
                            byFaction[f] = entry = (new HashSet<FormKey>(), new Dictionary<FormKey, bool>(), new HashSet<FormKey>());
                        entry.Npcs.Add(npc.FormKey);
                        foreach (var item in gear.All)
                        {
                            entry.Items[item] = (entry.Items.TryGetValue(item, out var via) && via) || gear.ViaItc.Contains(item);
                            if (paired)
                                entry.Paired.Add(item);
                        }
                    }
                }

            string Name(FormKey k) => cache.TryResolve<IWeaponGetter>(k, out var w) ? w.Name?.String ?? ""
                : cache.TryResolve<IArmorGetter>(k, out var a) ? a.Name?.String ?? "" : "";
            var output = byFaction.Select(kv => new
            {
                faction = Edid(kv.Key), form = kv.Key.ToString(), npcs = kv.Value.Npcs.Count,
                items = kv.Value.Items.Select(i => new
                {
                    form = i.Key.ToString(), plugin = i.Key.ModKey.FileName.String, edid = Edid(i.Key), name = Name(i.Key),
                    kind = cache.TryResolve<IWeaponGetter>(i.Key, out _) ? "weapon" : "armor", viaItc = i.Value,
                    paired = kv.Value.Paired.Contains(i.Key),
                }).OrderBy(i => i.plugin).ThenBy(i => i.name).ToList(),
            }).OrderBy(f => f.faction).ToList();
            List<string> Entries(FormKey k) =>
                cache.TryResolve<ILeveledItemGetter>(k, out var l)
                    ? (l.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => e.Data?.Reference.FormKey ?? FormKey.Null).Where(f => !f.IsNull).Select(f => f.ToString()).ToList()
                    : cache.TryResolve<IOutfitGetter>(k, out var o)
                        ? (o.Items ?? Array.Empty<IFormLinkGetter<IOutfitTargetGetter>>()).Select(i => i.FormKey.ToString()).ToList()
                        : new List<string>();
            var lists = byContainer.Select(kv => new
            {
                list = Edid(kv.Key), form = kv.Key.ToString(), entries = Entries(kv.Key),
                factions = kv.Value.Select(Edid).OrderBy(e => e).ToList(),
            }).OrderBy(l => l.list).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            var json = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(outPath, JsonSerializer.Serialize(output, json));
            File.WriteAllText(Path.ChangeExtension(outPath, ".lists.json"), JsonSerializer.Serialize(lists, json));
            Console.WriteLine($"{npcs.Count} NPCs, {output.Count} factions, {lists.Count} lists and outfits -> {outPath}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
