using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;

namespace PluginTools;

/// <summary>
/// The factions and gear one spawned actor can have, through the engine's template rules: an NPC takes its factions
/// and its inventory from its template actors when its "use template" flags say so, and a leveled NPC list gives each
/// entry's variants separately, so one entry's factions never meet another entry's gear. Inventory is the NPC's items
/// and default outfit, expanded through outfits and leveled item lists to weapons and armor.
/// </summary>
public sealed class NpcReach
{
    /// <summary>Containers: every leveled item list, outfit and NPC inventory on the way to the gear.</summary>
    public sealed record Gear(HashSet<FormKey> All, HashSet<FormKey> ViaItc, HashSet<FormKey> Containers)
    {
        public static Gear Empty() => new(new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>());

        public void Add(Gear other)
        {
            All.UnionWith(other.All);
            ViaItc.UnionWith(other.ViaItc);
            Containers.UnionWith(other.Containers);
        }
    }

    /// <summary>
    /// Paired: the factions and the gear come from the same actor, or from the same template entry. An NPC whose
    /// factions come from one leveled template and its inventory from another (LvlHostile: a random faction with a fixed
    /// gunner kit) gives every combination; those variants are not paired, since the gear was not made for the faction.
    /// </summary>
    public sealed record Variant(HashSet<FormKey> Factions, Gear Gear, bool Paired);

    private readonly ILinkCache cache;
    private readonly Dictionary<FormKey, Gear> listMemo = new();
    private readonly Dictionary<FormKey, List<Variant>> npcMemo = new();

    public NpcReach(ILinkCache cache) => this.cache = cache;

    // what a list defined by an ITC plugin (a distribution pool) reaches counts as the distribution's
    private static bool Itc(FormKey k) => k.ModKey.FileName.String.StartsWith("ITC_", StringComparison.OrdinalIgnoreCase);

    public List<Variant> Actor(FormKey key) => Actor(key, new HashSet<FormKey>());

    // leaves of a leveled list, outfit or item: weapons and armor
    private Gear Expand(FormKey key, HashSet<FormKey> stack)
    {
        if (listMemo.TryGetValue(key, out var done))
            return done;
        var gear = Gear.Empty();
        if (!stack.Add(key))
            return gear;
        if (cache.TryResolve<ILeveledItemGetter>(key, out var list))
        {
            gear.Containers.Add(key);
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
            gear.Containers.Add(key);
            foreach (var i in outfit.Items ?? Array.Empty<IFormLinkGetter<IOutfitTargetGetter>>())
                gear.Add(Expand(i.FormKey, stack));
        }
        else if (cache.TryResolve<IWeaponGetter>(key, out _) || cache.TryResolve<IArmorGetter>(key, out _))
            gear.All.Add(key);
        stack.Remove(key);
        listMemo[key] = gear;
        return gear;
    }

    private List<Variant> Actor(FormKey key, HashSet<FormKey> stack)
    {
        if (npcMemo.TryGetValue(key, out var done))
            return done;
        var result = new List<Variant>();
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
            // the NPC's own inventory counts as a container: whoever takes it (itself or NPCs using it as inventory template)
            Gear Own()
            {
                var gear = Gear.Empty();
                gear.Containers.Add(npc.FormKey);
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
                    ? new List<(HashSet<FormKey> Factions, bool Paired)> { (npc.Factions.Select(f => f.Faction.FormKey).ToHashSet(), true) }
                    : Actor(factionTemplate, stack).Select(v => (v.Factions, v.Paired)).ToList();
                var gears = inventoryTemplate.IsNull
                    ? new List<(Gear Gear, bool Paired)> { (Own(), true) }
                    : Actor(inventoryTemplate, stack).Select(v => (v.Gear, v.Paired)).ToList();
                // several faction variants over one gear source: the gear was made for none of them in particular
                var crossed = factionSets.Count > 1;
                foreach (var f in factionSets)
                    foreach (var g in gears)
                        result.Add(new Variant(f.Factions, g.Gear, !crossed && f.Paired && g.Paired));
            }
        }
        stack.Remove(key);
        npcMemo[key] = result;
        return result;
    }
}
