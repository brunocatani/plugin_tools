using System.Text.Json;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// Read-only. Which weapons and armor each faction's NPCs can spawn with in the profile's final load order. An NPC's
/// factions and inventory come from its template actors when its "use template" flags say so (through leveled NPC
/// lists, every entry); its inventory is its items and default outfit, expanded through leveled item lists. Each item
/// a faction reaches is written with the plugin that defines it and whether one of the generated ITC lists (plugins
/// named ITC_...) put it there. A second file (&lt;out&gt; with ".lists.json") gives every leveled item list the factions
/// that reach it.
/// </summary>
public static class NpcGear
{
    // Lists: every leveled item list on the way, so the output can say which factions reach each list
    private sealed record Gear(HashSet<FormKey> All, HashSet<FormKey> ViaItc, HashSet<FormKey> Lists)
    {
        public static Gear Empty() => new(new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>());

        public void Add(Gear other)
        {
            All.UnionWith(other.All);
            ViaItc.UnionWith(other.ViaItc);
            Lists.UnionWith(other.Lists);
        }
    }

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
            static bool Itc(FormKey k) => k.ModKey.FileName.String.StartsWith("ITC_", StringComparison.OrdinalIgnoreCase);

            // leaves of a leveled list, outfit or item: weapons and armor
            var listMemo = new Dictionary<FormKey, Gear>();
            Gear Expand(FormKey key, HashSet<FormKey> stack)
            {
                if (listMemo.TryGetValue(key, out var done))
                    return done;
                var gear = Gear.Empty();
                if (!stack.Add(key))
                    return gear;
                if (cache.TryResolve<ILeveledItemGetter>(key, out var list))
                {
                    gear.Lists.Add(key);
                    // what a list defined by an ITC plugin (a distribution pool) reaches counts as the distribution's
                    foreach (var e in list.Entries ?? Array.Empty<ILeveledItemEntryGetter>())
                    {
                        var r = e.Data?.Reference.FormKey ?? FormKey.Null;
                        if (r.IsNull)
                            continue;
                        var sub = Expand(r, stack);
                        gear.Add(sub);
                        if (Itc(r))
                            gear.ViaItc.UnionWith(sub.All);
                    }
                }
                else if (cache.TryResolve<IOutfitGetter>(key, out var outfit))
                {
                    foreach (var i in outfit.Items ?? Array.Empty<IFormLinkGetter<IOutfitTargetGetter>>())
                        gear.Add(Expand(i.FormKey, stack));
                }
                else if (cache.TryResolve<IWeaponGetter>(key, out _) || cache.TryResolve<IArmorGetter>(key, out _))
                    gear.All.Add(key);
                stack.Remove(key);
                listMemo[key] = gear;
                return gear;
            }

            // An NPC's variants: the factions and gear one spawned actor can have. A leveled NPC list gives each entry's
            // variants separately, so one entry's factions never meet another entry's gear. Factions and inventory taken
            // from the same template pair up entry by entry; from different templates, every combination counts.
            var npcMemo = new Dictionary<FormKey, List<(HashSet<FormKey> Factions, Gear Gear)>>();
            List<(HashSet<FormKey> Factions, Gear Gear)> Actor(FormKey key, HashSet<FormKey> stack)
            {
                if (npcMemo.TryGetValue(key, out var done))
                    return done;
                var result = new List<(HashSet<FormKey> Factions, Gear Gear)>();
                if (!stack.Add(key))
                    return result;
                if (cache.TryResolve<ILeveledNpcGetter>(key, out var lvln))
                {
                    foreach (var e in lvln.Entries ?? Array.Empty<ILeveledNpcEntryGetter>())
                    {
                        var r = e.Data?.Reference.FormKey ?? FormKey.Null;
                        if (!r.IsNull)
                            result.AddRange(Actor(r, stack));
                    }
                }
                else if (cache.TryResolve<INpcGetter>(key, out var npc))
                {
                    var flags = npc.UseTemplateActors;
                    FormKey TemplateFor(Func<ITemplateActorsGetter, IFormLinkGetter<INpcSpawnGetter>> pick) =>
                        npc.TemplateActors != null && !pick(npc.TemplateActors).IsNull ? pick(npc.TemplateActors).FormKey : npc.DefaultTemplate.FormKey;
                    var factionTemplate = flags.HasFlag(Npc.TemplateActorType.Factions) ? TemplateFor(t => t.FactionsTemplate) : FormKey.Null;
                    var inventoryTemplate = flags.HasFlag(Npc.TemplateActorType.Inventory) ? TemplateFor(t => t.InventoryTemplate) : FormKey.Null;
                    Gear Own()
                    {
                        var gear = Gear.Empty();
                        var sources = (npc.Items ?? Array.Empty<IContainerEntryGetter>()).Select(i => i.Item.Item.FormKey).ToList();
                        if (!npc.DefaultOutfit.IsNull)
                            sources.Add(npc.DefaultOutfit.FormKey);
                        foreach (var s in sources)
                            gear.Add(Expand(s, new HashSet<FormKey>()));
                        return gear;
                    }
                    if (!factionTemplate.IsNull && factionTemplate == inventoryTemplate)
                        result.AddRange(Actor(factionTemplate, stack));
                    else
                    {
                        var factionSets = factionTemplate.IsNull
                            ? new List<HashSet<FormKey>> { npc.Factions.Select(f => f.Faction.FormKey).ToHashSet() }
                            : Actor(factionTemplate, stack).Select(v => v.Factions).ToList();
                        var gears = inventoryTemplate.IsNull ? new List<Gear> { Own() } : Actor(inventoryTemplate, stack).Select(v => v.Gear).ToList();
                        foreach (var f in factionSets)
                            foreach (var g in gears)
                                result.Add((f, g));
                    }
                }
                stack.Remove(key);
                npcMemo[key] = result;
                return result;
            }

            // faction -> items, with the NPCs that bring them; list -> factions
            var byFaction = new Dictionary<FormKey, (HashSet<FormKey> Npcs, Dictionary<FormKey, bool> Items)>();
            var byList = new Dictionary<FormKey, HashSet<FormKey>>();
            var npcs = loadOrder.PriorityOrder.Npc().WinningOverrides().ToList();
            foreach (var npc in npcs)
                foreach (var (factions, gear) in Actor(npc.FormKey, new HashSet<FormKey>()))
                {
                    foreach (var l in gear.Lists)
                    {
                        if (!byList.TryGetValue(l, out var fs))
                            byList[l] = fs = new HashSet<FormKey>();
                        fs.UnionWith(factions);
                        if (trace != null && cache.TryResolve<ILeveledItemGetter>(l, out var tl) && string.Equals(tl.EditorID, trace, StringComparison.OrdinalIgnoreCase))
                            Console.WriteLine($"  {trace} reached by {npc.EditorID} [{npc.FormKey}]: "
                                              + string.Join(", ", factions.Select(f => cache.TryResolve<IFactionGetter>(f, out var fr) ? fr.EditorID : f.ToString())));
                    }
                    foreach (var f in factions)
                    {
                        if (!byFaction.TryGetValue(f, out var entry))
                            byFaction[f] = entry = (new HashSet<FormKey>(), new Dictionary<FormKey, bool>());
                        entry.Npcs.Add(npc.FormKey);
                        foreach (var item in gear.All)
                            entry.Items[item] = (entry.Items.TryGetValue(item, out var via) && via) || gear.ViaItc.Contains(item);
                    }
                }

            string Name(FormKey k) => cache.TryResolve<IWeaponGetter>(k, out var w) ? w.Name?.String ?? ""
                : cache.TryResolve<IArmorGetter>(k, out var a) ? a.Name?.String ?? "" : "";
            string Edid(FormKey k) => cache.TryResolve<IMajorRecordGetter>(k, out var r) ? r.EditorID ?? "" : "";
            var output = byFaction.Select(kv => new
            {
                faction = Edid(kv.Key), form = kv.Key.ToString(), npcs = kv.Value.Npcs.Count,
                items = kv.Value.Items.Select(i => new
                {
                    form = i.Key.ToString(), plugin = i.Key.ModKey.FileName.String, edid = Edid(i.Key), name = Name(i.Key),
                    kind = cache.TryResolve<IWeaponGetter>(i.Key, out _) ? "weapon" : "armor", viaItc = i.Value,
                }).OrderBy(i => i.plugin).ThenBy(i => i.name).ToList(),
            }).OrderBy(f => f.faction).ToList();
            var lists = byList.Select(kv => new
            {
                list = Edid(kv.Key), form = kv.Key.ToString(),
                entries = cache.TryResolve<ILeveledItemGetter>(kv.Key, out var l)
                    ? (l.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => e.Data?.Reference.FormKey ?? FormKey.Null)
                        .Where(f => !f.IsNull).Select(f => f.ToString()).ToList()
                    : new List<string>(),
                factions = kv.Value.Select(Edid).OrderBy(e => e).ToList(),
            }).OrderBy(l => l.list).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            var json = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(outPath, JsonSerializer.Serialize(output, json));
            File.WriteAllText(Path.ChangeExtension(outPath, ".lists.json"), JsonSerializer.Serialize(lists, json));
            Console.WriteLine($"{npcs.Count} NPCs, {output.Count} factions, {lists.Count} lists -> {outPath}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
