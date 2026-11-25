using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Noggog;

namespace PluginTools;

/// <summary>
/// Super mutants animate a gun only when their race's subgraph data holds a block whose target keywords are all on the
/// gun; anything else leaves them in the unarmed stance. Weapon mods give their guns an animation keyword of their own
/// and blocks for humans only, so a super mutant handed one (a leveled list, a weapon swap) cannot use it. Every gun the
/// NPCs of the super mutant races can be given and that no block covers gets one: an additive race (SADD =
/// SuperMutantRace, as DLCworkshop01's) with copies of an existing group's blocks, aimed at the gun's own keyword. The
/// group is the one the weapon had before --swap replaced it, else the one for its kind: missile launcher, minigun or
/// gatling laser, pistol, laser, plasma, shotgun, bolt or lever action, any other gun as the assault rifle. Humans and the player are
/// not affected, and a keyword a covered gun also carries is never used.
/// </summary>
public static class MutantAnims
{
    private static readonly FormKey SuperMutant = FormKey.Factory("01A009:Fallout4.esm");

    private static readonly HashSet<ModKey> Official = new[]
    {
        "Fallout4.esm", "DLCRobot.esm", "DLCworkshop01.esm", "DLCCoast.esm", "DLCworkshop02.esm", "DLCworkshop03.esm", "DLCNukaWorld.esm",
    }.Select(n => ModKey.FromFileName(n)).ToHashSet();

    /// <summary>The weapon's kind by its keywords, in order, and the groups that fit it, the best first.</summary>
    private static readonly (string[] Types, string[] Groups)[] Kinds =
    [
        (["WeaponTypeMissileLauncher"], ["AnimsGripShoulderFired+AnimsMissileLauncher"]),
        (["WeaponTypeMinigun", "WeaponTypeGatlingLaser"], ["AnimsMinigun"]),
        (["WeaponTypePistol"], ["AnimsGripPistol", "AnimsRecieverHandmadePipe"]),
        (["WeaponTypeShotgun"], ["AnimsCombatShotgun", "animsDoubleBarrelShotgun", "AnimsGripRifleAssault"]),
        (["WeaponTypeLaser"], ["AnimsLaserGripRifle"]),
        (["WeaponTypePlasma"], ["AnimsPlasmaRifle", "AnimsLaserGripRifle"]),
    ];

    public static int Run(Mo2Profile mo2, string swapPlugin, string outPath, string reportPath)
    {
        var outName = Path.GetFileName(outPath);
        var names = mo2.LoadOrder.Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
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
            string Kw(FormKey k) => cache.TryResolve<IKeywordGetter>(k, out var r) ? r.EditorID ?? k.ToString() : k.ToString();

            // races that animate with super mutant subgraph data, and the blocks they use, by target keywords
            var races = loadOrder.PriorityOrder.Race().WinningOverrides().ToDictionary(r => r.FormKey);
            var mutants = new HashSet<FormKey> { SuperMutant };
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var r in races.Values)
                    if (mutants.Contains(r.SubgraphTemplateRace.FormKey) && mutants.Add(r.FormKey))
                        grew = true;
            }
            var groups = new Dictionary<string, (HashSet<FormKey> Keys, List<ISubgraphGetter> Blocks)>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in races.Values.Where(r => r.FormKey == SuperMutant || r.SubgraphAdditiveRace.FormKey == SuperMutant))
                foreach (var b in r.Subgraphs.Where(b => b.TargetKeywords.Count > 0 && b.Role == Subgraph.SubgraphRole.Weapon))
                {
                    var keys = b.TargetKeywords.Select(k => k.FormKey).ToHashSet();
                    var id = string.Join("+", keys.Select(Kw).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                    if (!groups.TryGetValue(id, out var g))
                        groups[id] = g = (keys, []);
                    g.Blocks.Add(b);
                }
            string? Group(HashSet<FormKey> loadout) => groups.Where(g => g.Value.Keys.IsSubsetOf(loadout))
                .OrderByDescending(g => g.Value.Keys.Count).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.Key).FirstOrDefault();

            // every weapon the NPCs of these races can be given, through their leveled lists and templates
            var lists = loadOrder.PriorityOrder.LeveledItem().WinningOverrides().ToDictionary(l => l.FormKey);
            var npcs = loadOrder.PriorityOrder.Npc().WinningOverrides().ToDictionary(n => n.FormKey);
            var npcLists = loadOrder.PriorityOrder.LeveledNpc().WinningOverrides().ToDictionary(l => l.FormKey);
            var given = new HashSet<FormKey>();
            var seen = new HashSet<FormKey>();
            void Item(FormKey item)
            {
                if (!seen.Add(item))
                    return;
                if (lists.TryGetValue(item, out var l))
                    foreach (var e in l.Entries ?? [])
                        Item(e.Data?.Reference.FormKey ?? FormKey.Null);
                else if (cache.TryResolve<IWeaponGetter>(item, out _))
                    given.Add(item);
            }
            void Npc(FormKey key)
            {
                if (!seen.Add(key))
                    return;
                if (npcLists.TryGetValue(key, out var ln))
                    foreach (var e in ln.Entries ?? [])
                        Npc(e.Data?.Reference.FormKey ?? FormKey.Null);
                if (!npcs.TryGetValue(key, out var n))
                    return;
                foreach (var i in n.Items ?? [])
                    Item(i.Item.Item.FormKey);
                Npc(n.DefaultTemplate.FormKey);
                if (n.TemplateActors is { } t)
                    Npc(t.InventoryTemplate.FormKey);
            }
            foreach (var n in npcs.Values.Where(n => mutants.Contains(n.Race.FormKey)))
                Npc(n.FormKey);

            // a weapon's keywords, alone and with each of its templates' parts; a collection's parts are alternatives
            IEnumerable<FormKey> Added(IWeaponModificationGetter part) => part.Properties
                .OfType<IObjectModFormLinkIntPropertyGetter<Weapon.Property>>()
                .Where(p => p.Property == Weapon.Property.Keywords).Select(p => p.Record.FormKey);
            List<HashSet<FormKey>> Loadouts(IWeaponGetter w)
            {
                var record = (w.Keywords ?? []).Select(k => k.FormKey).ToHashSet();
                var result = new List<HashSet<FormKey>>();
                foreach (var t in (w.ObjectTemplates ?? []).Where(t => t.Includes.Count > 0))
                {
                    var sure = new HashSet<FormKey>(record);
                    var choices = new List<List<HashSet<FormKey>>>();
                    foreach (var i in t.Includes)
                        if (cache.TryResolve<IWeaponModificationGetter>(i.Mod.FormKey, out var part))
                        {
                            sure.UnionWith(Added(part));
                            if (part.Includes is { Count: > 0 } inner)
                                choices.Add(inner.Select(x => cache.TryResolve<IWeaponModificationGetter>(x.Mod.FormKey, out var p) ? Added(p).ToHashSet() : []).ToList());
                        }
                    result.Add(sure);
                    result.AddRange(choices.SelectMany(c => c).Where(c => c.Count > 0).Select(c => sure.Concat(c).ToHashSet()));
                }
                return result.Count > 0 ? result : [record];
            }

            // animation keywords: those a human weapon block targets; a block with one target makes it a gun's base set
            var humanBlocks = races.Values.Where(r => !mutants.Contains(r.FormKey) && !mutants.Contains(r.SubgraphAdditiveRace.FormKey))
                .SelectMany(r => r.Subgraphs).Where(b => b.Role == Subgraph.SubgraphRole.Weapon).ToList();
            var baseKeys = humanBlocks.Where(b => b.TargetKeywords.Count == 1).Select(b => b.TargetKeywords[0].FormKey).ToHashSet();
            var allWeapons = loadOrder.PriorityOrder.Weapon().WinningOverrides().ToList();
            var users = new Dictionary<FormKey, int>();
            var covered = new HashSet<FormKey>();
            foreach (var w in allWeapons)
                foreach (var loadout in Loadouts(w))
                    if (Group(loadout) != null)
                        covered.UnionWith(loadout);
                    else
                        foreach (var k in loadout)
                            users[k] = users.GetValueOrDefault(k) + 1;

            IWeaponGetter? Before(FormKey key)
            {
                var contexts = cache.ResolveAllContexts<IWeapon, IWeaponGetter>(key).ToList();
                var at = contexts.FindIndex(c => c.ModKey.FileName.String.Equals(swapPlugin, StringComparison.OrdinalIgnoreCase));
                return at >= 0 && at + 1 < contexts.Count ? contexts[at + 1].Record : null;
            }
            var votes = new Dictionary<FormKey, Dictionary<string, List<string>>>();
            var report = new List<string>();
            var fine = 0;
            foreach (var key in given)
            {
                cache.TryResolve<IWeaponGetter>(key, out var w);
                if (w!.AnimationType != Weapon.AnimationTypes.Gun)
                    continue;
                var open = Loadouts(w).Where(l => Group(l) == null && l.Any(k => baseKeys.Contains(k))).ToList();
                if (open.Count == 0 && Loadouts(w).All(l => Group(l) == null))
                {
                    report.Add($"LEFT   {key} {w.EditorID}: no animation keyword of its own ({string.Join(", ", (w.Keywords ?? []).Select(k => Kw(k.FormKey)))})");
                    continue;
                }
                if (open.Count == 0)
                {
                    fine++;
                    continue;
                }
                var types = (w.Keywords ?? []).Select(k => Kw(k.FormKey)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var group = Before(key) is { } old ? Loadouts(old).Select(Group).FirstOrDefault(g => g != null) : null;
                var why = group != null ? "as the weapon it replaces" : "by kind";
                group ??= Kinds.Where(k => k.Types.Any(types.Contains)).SelectMany(k => k.Groups).FirstOrDefault(groups.ContainsKey);
                group ??= w.Flags.HasFlag(Weapon.Flag.BoltAction) ? "AnimsHuntingRifle" : "AnimsGripRifleAssault";
                var record = (w.Keywords ?? []).Select(k => k.FormKey).ToHashSet();
                foreach (var l in open)
                {
                    // the gun's own keyword: a mod's before the game's, the record's before a part's, the rarest first
                    var own = l.Where(k => baseKeys.Contains(k) && !covered.Contains(k))
                        .OrderBy(k => Official.Contains(k.ModKey)).ThenBy(k => !record.Contains(k)).ThenBy(k => users.GetValueOrDefault(k))
                        .ThenBy(Kw, StringComparer.OrdinalIgnoreCase).Select(k => (FormKey?)k).FirstOrDefault();
                    if (own == null)
                        report.Add($"LEFT   {key} {w.EditorID}: its animation keywords are on guns super mutants already animate: "
                                   + string.Join(", ", l.Where(baseKeys.Contains).Select(Kw)));
                    else
                        votes.GetOrAdd(own.Value).GetOrAdd(group).Add($"{w.EditorID} ({why})");
                }
            }

            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools mutant-anims";
            var blocks = 0;
            if (votes.Count > 0)
            {
                // the race's own data as Fallout4.esm has it; an additive race lends only its subgraph blocks
                var source = cache.ResolveAllContexts<IRace, IRaceGetter>(SuperMutant).Last().Record;
                var race = (Race)source.Duplicate(patch.GetNextFormKey());
                race.EditorID = "ITC_SuperMutantRaceAdditive";
                race.SubgraphAdditiveRace.SetTo(SuperMutant);
                race.Subgraphs.Clear();
                foreach (var (k, byGroup) in votes.OrderBy(v => Kw(v.Key), StringComparer.OrdinalIgnoreCase))
                {
                    var group = byGroup.OrderByDescending(g => g.Value.Distinct().Count()).ThenBy(g => g.Key).First().Key;
                    foreach (var b in groups[group].Blocks)
                    {
                        var copy = b.DeepCopy();
                        copy.TargetKeywords.Clear();
                        copy.TargetKeywords.Add(k.ToLink<IKeywordGetter>());
                        race.Subgraphs.Add(copy);
                        blocks++;
                    }
                    report.Add($"{Kw(k),-34} -> {group} ({groups[group].Blocks.Count} blocks): "
                               + string.Join(", ", byGroup.SelectMany(g => g.Value).Distinct())
                               + (byGroup.Count > 1 ? $"; also wanted {string.Join(", ", byGroup.Keys.Where(g => g != group))}" : ""));
                }
                patch.Races.Add(race);
            }
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)) });
            File.WriteAllLines(reportPath, report);
            Console.WriteLine($"super mutants: {given.Count} weapons given, {fine} guns animated already, {votes.Count} keywords get "
                              + $"{blocks} blocks -> {outPath} ({PluginHeader.Masters(outPath).Count} masters)");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
