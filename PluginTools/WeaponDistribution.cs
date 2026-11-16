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
/// Replaces every weapon mod's own distribution with one generated distribution. Each mod gun is anchored to the vanilla
/// gun it resembles; the anchor list (LL_10mm, LL_AssaultRifle, ...) becomes an even pick between its vanilla content and
/// a pool of its mod analogs, so mod guns appear wherever that vanilla gun does. Damn Apocalypse's broken-gun entries
/// are removed from every list that holds them. Mod guns that other plugins put straight into base game lists are taken
/// out of those lists, and the mods' injector quests are overridden without their scripts, so this patch is the only
/// way mod guns reach the world. The rules (skipped plugins, anchors, overrides) come from a JSON file.
/// </summary>
public static class WeaponDistribution
{
    private static readonly HashSet<ModKey> BaseMasters = new[]
    {
        "Fallout4.esm", "DLCRobot.esm", "DLCworkshop01.esm", "DLCCoast.esm", "DLCworkshop02.esm", "DLCworkshop03.esm", "DLCNukaWorld.esm",
    }.Select(n => ModKey.FromFileName(n)).ToHashSet();

    private const int MaxListEntries = 255;
    private static FormKey Kw(uint id) => new(ModKey.FromFileName("Fallout4.esm"), id);
    private static readonly FormKey KwBallistic = Kw(0x092A86), KwPlasma = Kw(0x092A85), KwLaser = Kw(0x092A84);
    private static readonly FormKey KwPistol = Kw(0x04A0A0), KwRifle = Kw(0x04A0A1), KwAutomatic = Kw(0x04A0A2), KwHeavy = Kw(0x04A0A3);
    private static readonly FormKey KwSniper = Kw(0x1E325D), KwShotgun = Kw(0x226454), KwGauss = Kw(0x226456), KwGamma = Kw(0x225762);
    private static readonly FormKey KwMinigun = Kw(0x22575D), KwGatlingLaser = Kw(0x22575E), KwExplosive = Kw(0x04C922), KwAssaultRifle = Kw(0x226455);
    // weapon types with no vanilla gun list to join: railway rifle, junk jet, syringer, broadsider, flamer, cryolater,
    // fat man, missile launcher, alien blaster, flare gun, laser musket
    private static readonly HashSet<FormKey> SpecialTypes = new uint[] { 0x225764, 0x225763, 0x225765, 0x225766, 0x225760, 0x22575F, 0x22575C, 0x22575B, 0x16968B, 0x225761, 0x226452 }
        .Select(Kw).ToHashSet();

    // base damage plus every damage type (energy guns carry most of theirs there)
    private static float TotalDamage(IWeaponGetter gun) => gun.BaseDamage + (gun.DamageTypes?.Sum(d => (float)d.Value) ?? 0);

    private sealed class Rules
    {
        public List<string> SkipPlugins { get; set; } = new();
        public string SkipEditorIds { get; set; } = "";
        public string PistolAmmo { get; set; } = "";
        public string MagnumAmmo { get; set; } = "";
        public string PipeNames { get; set; } = "";
        public Dictionary<string, string> Anchors { get; set; } = new();
        public BrokenSection BrokenAnchors { get; set; } = new();
        public string BrokenListEditorIds { get; set; } = "";
        public string FlyingBricksPatches { get; set; } = "";
        public Dictionary<string, string> Overrides { get; set; } = new();
        // Converted games (Fallout 3 and New Vegas in Fallout 4) whose own worlds get every gun too; see Run.
        public List<string> WorldPlugins { get; set; } = new();
    }

    private sealed class BrokenSection
    {
        public List<string> Lists { get; set; } = new();
    }

    private sealed record Unit(ModKey Plugin, FormKey Form, string EditorId, IWeaponGetter Gun);

    public static int Run(Mo2Profile mo2, string after, string rulesPath, string outPath, string reportPath)
    {
        var rules = JsonSerializer.Deserialize<Rules>(File.ReadAllText(rulesPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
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
            patch.ModHeader.Author = "plugin_tools distribute-weapons";

            var skipPlugins = rules.SkipPlugins.Select(n => ModKey.FromFileName(n)).ToHashSet();
            var skipEdid = new Regex(rules.SkipEditorIds);
            var lists = loadOrder.PriorityOrder.LeveledItem().WinningOverrides().ToDictionary(l => l.FormKey);
            // A world plugin is a converted game with its own worlds and leveled lists. Its guns join the pools like a
            // mod's, but only the ones its own lists hand out (its uniques, followers' copies and turrets are placed
            // or scripted), and each joins as a single gun, never through a list of its own: its lists get the anchor
            // lists added below, so a pool holding one of them would make a leveled list cycle. Its quests are the
            // game's story and keep their scripts.
            var worldPlugins = rules.WorldPlugins.Select(n => ModKey.FromFileName(n)).Where(k => mods.Any(m => m.ModKey == k)).ToHashSet();
            var worldListed = lists.Values.Where(l => worldPlugins.Contains(l.FormKey.ModKey))
                .SelectMany(l => (l.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => e.Data?.Reference.FormKey ?? FormKey.Null))
                .ToHashSet();

            // 1. guns of the mods we distribute
            var guns = new Dictionary<FormKey, IWeaponGetter>();
            foreach (var mod in mods.Where(m => !BaseMasters.Contains(m.ModKey) && !skipPlugins.Contains(m.ModKey)))
            {
                foreach (var weapon in mod.Weapons)
                {
                    if (weapon.FormKey.ModKey != mod.ModKey || !cache.TryResolve<IWeaponGetter>(weapon.FormKey, out var w))
                        continue;
                    if ((w.MajorRecordFlagsRaw & 0x4) != 0 || w.Flags.HasFlag(Weapon.Flag.NotPlayable) || w.Ammo.IsNull || skipEdid.IsMatch(w.EditorID ?? ""))
                        continue;
                    if (worldPlugins.Contains(mod.ModKey) && !worldListed.Contains(w.FormKey))
                        continue;
                    var kws = w.Keywords?.Select(k => k.FormKey).ToHashSet() ?? new HashSet<FormKey>();
                    if (kws.Contains(KwBallistic) || kws.Contains(KwLaser) || kws.Contains(KwPlasma))
                        guns[w.FormKey] = w;
                }
            }

            // Weapons of any kind (guns, melee, grenades) that a profile leaves out of its world: an "exclude" override
            // by editor ID or plugin. They join no pool, every leveled list loses its entries for them (step 6) and an
            // injector script naming one is removed, so nothing hands them out.
            var excluded = new HashSet<FormKey>();
            foreach (var mod in mods.Where(m => !BaseMasters.Contains(m.ModKey)))
                foreach (var weapon in mod.Weapons)
                    if (weapon.FormKey.ModKey == mod.ModKey && IsExcluded(weapon.EditorID ?? "", mod.ModKey, rules))
                        excluded.Add(weapon.FormKey);
            foreach (var key in excluded)
                guns.Remove(key);

            // a list's guns, through its own sublists
            HashSet<FormKey> GunsIn(FormKey list, HashSet<FormKey> seen)
            {
                var found = new HashSet<FormKey>();
                if (!seen.Add(list) || !lists.TryGetValue(list, out var l))
                    return found;
                foreach (var e in l.Entries ?? Array.Empty<ILeveledItemEntryGetter>())
                {
                    var target = e.Data?.Reference.FormKey ?? FormKey.Null;
                    if (guns.ContainsKey(target))
                        found.Add(target);
                    else if (lists.ContainsKey(target))
                        found.UnionWith(GunsIn(target, seen));
                }
                return found;
            }

            // 2. units: a mod's own top-level lists holding only its guns, else its guns not in such a list
            var units = new List<Unit>();
            foreach (var group in guns.Values.GroupBy(g => g.FormKey.ModKey))
            {
                var own = lists.Values.Where(l => l.FormKey.ModKey == group.Key && !worldPlugins.Contains(group.Key))
                    .Select(l => (List: l, Guns: GunsIn(l.FormKey, new HashSet<FormKey>())))
                    .Where(x => x.Guns.Count > 0 && x.Guns.All(g => g.ModKey == group.Key) && !skipEdid.IsMatch(x.List.EditorID ?? ""))
                    .ToList();
                var nested = own.SelectMany(x => (x.List.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Select(e => e.Data?.Reference.FormKey ?? FormKey.Null)).ToHashSet();
                // largest lists first; a list whose guns are already covered would only weight them twice
                var covered = new HashSet<FormKey>();
                foreach (var (list, held) in own.Where(x => !nested.Contains(x.List.FormKey)).OrderByDescending(x => x.Guns.Count))
                {
                    if (held.IsSubsetOf(covered))
                        continue;
                    covered.UnionWith(held);
                    units.Add(new Unit(group.Key, list.FormKey, list.EditorID ?? "", guns[held.First()]));
                }
                foreach (var gun in group.Where(g => !covered.Contains(g.FormKey)))
                    units.Add(new Unit(group.Key, gun.FormKey, gun.EditorID ?? "", gun));
            }

            // 3. anchors and pools. A gun's round is the one Flying BRICKS gives it when a patch file names it: the
            // record's own round is often a placeholder (an SKS on 10mm).
            var fbRounds = FlyingBricksRounds(rules.FlyingBricksPatches, cache);
            string RoundOf(IWeaponGetter g) => fbRounds.TryGetValue(g.FormKey, out var r) ? r
                : cache.TryResolve<IAmmunitionGetter>(g.Ammo.FormKey, out var a) ? $"{a.EditorID} {a.Name?.String}" : "";
            var anchors = rules.Anchors.ToDictionary(kv => kv.Key, kv => FormKey.Factory(kv.Value));
            var classified = new Dictionary<string, List<Unit>>();
            foreach (var unit in units)
            {
                var anchor = Classify(unit, RoundOf(unit.Gun), rules);
                if (anchor == "skip" || !anchors.ContainsKey(anchor))
                    report.Add($"SKIP   {unit.Plugin} {unit.EditorId}: {anchor}");
                else
                    classified.GetOrAdd(anchor).Add(unit);
            }
            // Tiers by damage rank inside each pool, since mod damage scales differ too much to compare with vanilla:
            // the weaker half from level 1, the next 30% from 10, the strongest 20% from 20.
            var pools = new Dictionary<string, List<(Unit Unit, short Level)>>();
            foreach (var (anchor, members) in classified)
            {
                var ranked = members.OrderBy(u => TotalDamage(u.Gun)).ToList();
                for (var i = 0; i < ranked.Count; i++)
                {
                    var rank = i / (double)ranked.Count;
                    short level = rank < 0.5 ? (short)1 : rank < 0.8 ? (short)10 : (short)20;
                    pools.GetOrAdd(anchor).Add((ranked[i], level));
                    report.Add($"{anchor,-24} L{level,-3} {ranked[i].Plugin} {ranked[i].EditorId} (damage {TotalDamage(ranked[i].Gun)}, {RoundOf(ranked[i].Gun).Trim()}"
                               + $"{(ranked[i].Gun.Flags.HasFlag(Weapon.Flag.Automatic) ? ", auto" : "")})");
                }
            }

            var brokenEdid = new Regex(rules.BrokenListEditorIds);
            bool IsBroken(FormKey f) => lists.TryGetValue(f, out var l) && brokenEdid.IsMatch(l.EditorID ?? "");

            // A plugin holds at most 254 masters and the guns come from more plugins than that, so the pools are split
            // into chunks by gun plugin. Each anchor gets one pool in this patch that picks among its chunk pools in
            // proportion to their size, and the anchor holds that pool once per vanilla entry, at that entry's level,
            // so mod guns and the vanilla gun are an even pick at every player level.
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            var stem = Path.GetFileNameWithoutExtension(outName);
            var poolChunks = Chunk(units.Select(u => u.Plugin).Distinct(), mods);
            var poolMods = poolChunks.Select((_, i) => new Fallout4Mod(ModKey.FromFileName($"{stem}_Pools{i + 1}.esp"), Fallout4Release.Fallout4) { IsSmallMaster = true }).ToList();
            var chunkOf = poolChunks.SelectMany((c, i) => c.Select(p => (p, i))).ToDictionary(x => x.p, x => x.i);
            var worldPools = new Dictionary<string, FormKey>();
            foreach (var (anchor, formKey) in anchors)
            {
                if (!lists.TryGetValue(formKey, out var winner))
                {
                    report.Add($"ANCHOR {anchor} {formKey} not found");
                    continue;
                }
                var copy = patch.LeveledItems.GetOrAddAsOverride(winner);
                var kept = (copy.Entries ?? new ExtendedList<LeveledItemEntry>()).Where(e => !IsBroken(e.Data?.Reference.FormKey ?? FormKey.Null)).ToList();
                var removedBroken = (copy.Entries?.Count ?? 0) - kept.Count;
                var members = pools.GetValueOrDefault(anchor) ?? new List<(Unit Unit, short Level)>();
                if (members.Count > 0)
                {
                    const LeveledItem.Flag AllLevels = LeveledItem.Flag.CalculateFromAllLevelsLessThanOrEqualPlayer | LeveledItem.Flag.CalculateForEachItemInCount;
                    var top = new LeveledItem(patch.GetNextFormKey(), Fallout4Release.Fallout4) { EditorID = $"ITC_Pool_{anchor[3..]}", Flags = AllLevels, Entries = new() };
                    var worldPieces = new List<(FormKey Pool, int Count, short From)>();
                    foreach (var group in members.GroupBy(m => chunkOf[m.Unit.Plugin]))
                    {
                        if (group.Count() > MaxListEntries)
                            throw new InvalidOperationException($"{anchor}: chunk pool {group.Key + 1} has {group.Count()} guns, the limit is {MaxListEntries}");
                        var poolMod = poolMods[group.Key];
                        var pool = new LeveledItem(poolMod.GetNextFormKey(), Fallout4Release.Fallout4)
                        {
                            EditorID = $"ITC_Pool{group.Key + 1}_{anchor[3..]}",
                            Flags = AllLevels,
                            Entries = new(),
                        };
                        // A mod with many variants (dozens of AKs) gets its own sublist, held sqrt(n) times, so one
                        // big pack does not crowd out the single-gun mods.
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
                        // a chunk pool rolls nothing below its weakest gun's level, so the top pool only reaches it from there
                        var share = Math.Max(1, (int)Math.Round(20.0 * group.Count() / members.Count));
                        var from = group.Min(m => m.Level);
                        for (var i = 0; i < share; i++)
                            top.Entries.Add(Entry(pool.FormKey, from));
                        // The world side of this chunk: its guns in flat lists of at most 255, no sublists (see below).
                        if (worldPlugins.Count > 0)
                        {
                            var flat = group.ToList();
                            for (var piece = 0; piece * MaxListEntries < flat.Count; piece++)
                            {
                                var part = flat.Skip(piece * MaxListEntries).Take(MaxListEntries).ToList();
                                var worldPiece = new LeveledItem(poolMod.GetNextFormKey(), Fallout4Release.Fallout4)
                                {
                                    EditorID = $"ITC_WorldPool{group.Key + 1}_{anchor[3..]}{(piece > 0 ? $"_{piece + 1}" : "")}",
                                    Flags = AllLevels,
                                    Entries = part.Select(m => Entry(m.Unit.Form, m.Level)).ToExtendedList(),
                                };
                                poolMod.LeveledItems.Add(worldPiece);
                                worldPieces.Add((worldPiece.FormKey, part.Count, part.Min(m => m.Level)));
                            }
                        }
                    }
                    patch.LeveledItems.Add(top);
                    // The world pool is what world plugins' lists get (see below): the anchor's own entries and the flat
                    // world pieces of its chunks, weighted by size, the same even split between the two as the anchor.
                    // The game walks every path through nested leveled lists while it loads, and a converted game nests
                    // its gun lists deep inside many vendor and loot lists. Weight in a leveled list is repeated
                    // references, and every repeated reference to a list multiplies the paths under it, so the world
                    // side repeats only flat lists: through the anchor's top pool and its weighted sublists the worst
                    // vendor list reached millions of paths and the load never ended. In the converted worlds every
                    // gun of an anchor weighs the same; big packs are not damped there as they are in the pools.
                    if (worldPlugins.Count > 0)
                    {
                        var vanilla = kept.Where(e => e.Data != null).ToList();
                        var world = new LeveledItem(patch.GetNextFormKey(), Fallout4Release.Fallout4) { EditorID = $"ITC_WorldPool_{anchor[3..]}", Flags = AllLevels, Entries = new() };
                        world.Entries.AddRange(vanilla.Select(e => Entry(e.Data!.Reference.FormKey, e.Data.Level, e.Data.Count)));
                        foreach (var (pool, count, from) in worldPieces)
                            for (var i = 0; i < Math.Max(1, (int)Math.Round((double)Math.Max(1, vanilla.Count) * count / members.Count)); i++)
                                world.Entries.Add(Entry(pool, from));
                        patch.LeveledItems.Add(world);
                        worldPools[anchor] = world.FormKey;
                    }
                    var vanillaLevels = kept.Select(e => e.Data?.Level ?? 1).DefaultIfEmpty((short)1).ToList();
                    foreach (var level in vanillaLevels)
                        kept.Add(Entry(top.FormKey, level));
                }
                copy.Entries = kept.ToExtendedList();
                report.Add($"ANCHOR {anchor}: {removedBroken} broken entries removed, pool of {members.Count}");
            }
            // World plugins' own lists: next to each pooled gun they hand out, the world pool of that gun's anchor at the
            // same level and count, so the base game's guns and every pool reach the converted worlds as an even pick
            // with the original gun.
            var anchorOf = pools.Where(kv => worldPools.ContainsKey(kv.Key))
                .SelectMany(kv => kv.Value.Select(m => (m.Unit.Form, Anchor: kv.Key))).ToDictionary(x => x.Form, x => worldPools[x.Anchor]);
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

            // 4. mod guns that plugins put straight into base game lists
            // only guns that entered a pool: a skipped gun keeps its own distribution
            var pooled = pools.Values.SelectMany(p => p).Select(m => m.Unit).ToList();
            var distributed = pooled.Select(u => u.Form).ToHashSet();
            foreach (var u in pooled)
                distributed.UnionWith(guns.ContainsKey(u.Form) ? new[] { u.Form } : GunsIn(u.Form, new HashSet<FormKey>()));
            foreach (var l in lists.Values.Where(l => !l.FormKey.ModKey.FileName.String.StartsWith("ITC_") && BaseMasters.Contains(l.FormKey.ModKey) && !anchors.ContainsValue(l.FormKey)))
            {
                var entries = l.Entries ?? Array.Empty<ILeveledItemEntryGetter>();
                bool Foreign(ILeveledItemEntryGetter e)
                {
                    var t = e.Data?.Reference.FormKey ?? FormKey.Null;
                    return distributed.Contains(t) || (lists.ContainsKey(t) && t.ModKey != l.FormKey.ModKey && !BaseMasters.Contains(t.ModKey)
                                                       && !skipPlugins.Contains(t.ModKey) && GunsIn(t, new HashSet<FormKey>()).Overlaps(distributed));
                }
                if (!entries.Any(Foreign))
                    continue;
                var copy = patch.LeveledItems.GetOrAddAsOverride(l);
                var before = copy.Entries!.Count;
                copy.Entries = copy.Entries.Where(e => !Foreign(e)).ToExtendedList();
                report.Add($"STRIP  {l.EditorID}: {before - copy.Entries.Count} mod gun entries removed");
            }

            // 5. injector quests of the mods we distribute and of the mods with excluded weapons, chunked like the pools
            var gunPlugins = pooled.Select(u => u.Plugin).Concat(excluded.Select(f => f.ModKey)).Where(p => !worldPlugins.Contains(p)).ToHashSet();
            var formLists = loadOrder.PriorityOrder.FormList().WinningOverrides().ToDictionary(f => f.FormKey);
            var questChunks = Chunk(gunPlugins, mods);
            var questMods = questChunks.Select((_, i) => new Fallout4Mod(ModKey.FromFileName($"{stem}_InjectorsOff{i + 1}.esp"), Fallout4Release.Fallout4) { IsSmallMaster = true }).ToList();
            var questChunkOf = questChunks.SelectMany((c, i) => c.Select(p => (p, i))).ToDictionary(x => x.p, x => x.i);
            foreach (var mod in mods.Where(m => gunPlugins.Contains(m.ModKey)))
            {
                var questMod = questMods[questChunkOf[mod.ModKey]];
                foreach (var q in mod.Quests)
                {
                    if (q.FormKey.ModKey != mod.ModKey || !cache.TryResolve<IQuestGetter>(q.FormKey, out var quest) || quest.VirtualMachineAdapter == null)
                        continue;
                    // An injector script is one whose own properties name a mod gun (or a list or form list holding one)
                    // and a base game leveled list. Only those scripts are removed, from the quest and its aliases;
                    // the quest, its other scripts, aliases and stage fragments stay.
                    bool Injects(IScriptEntryGetter s)
                    {
                        var links = s.EnumerateFormLinks().Select(f => f.FormKey).ToHashSet();
                        var expanded = new HashSet<FormKey>(links);
                        foreach (var f in links)
                            if (formLists.TryGetValue(f, out var fl))
                                expanded.UnionWith(fl.Items.Select(i => i.FormKey));
                        // an excluded weapon counts only when named directly: a list holding one loses it in step 7
                        return expanded.Any(f => distributed.Contains(f) || excluded.Contains(f) || (lists.ContainsKey(f) && !BaseMasters.Contains(f.ModKey) && GunsIn(f, new HashSet<FormKey>()).Overlaps(distributed)))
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
                        report.Add($"REVIEW {mod.ModKey} {quest.EditorID}: stage fragment script {vm.Script!.Name} names guns and base lists, quest has aliases or objectives; left as it is");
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

            // 6. excluded weapons out of every leveled list that holds them, on top of this patch's own changes to it.
            // Copies added to the world always stay: a mod's list reached from something placed in the world (a placed
            // reference of the list, a placed container or actor holding it, a quest alias that creates or carries it)
            // keeps its entries. Base game and DLC lists are the distribution itself and never count as placed.
            var placedLists = PlacedLists(mods, lists, cache);
            foreach (var l in lists.Values.Where(l => (l.Entries ?? Array.Empty<ILeveledItemEntryGetter>()).Any(e => excluded.Contains(e.Data?.Reference.FormKey ?? FormKey.Null))))
            {
                if (placedLists.Contains(l.FormKey))
                {
                    report.Add($"KEEP {l.EditorID}: hands out copies placed in the world, excluded weapons stay in it");
                    continue;
                }
                var copy = patch.LeveledItems.GetOrAddAsOverride(l);
                var before = copy.Entries!.Count;
                copy.Entries = copy.Entries.Where(e => !excluded.Contains(e.Data?.Reference.FormKey ?? FormKey.Null)).ToExtendedList();
                report.Add($"EXCLUDE {l.EditorID}: {before - copy.Entries.Count} excluded weapon entries removed");
            }
            foreach (var key in excluded)
                report.Add($"EXCLUDED {key.ModKey} {(cache.TryResolve<IWeaponGetter>(key, out var excludedWeapon) ? excludedWeapon.EditorID : key.ToString())}");

            // 7. random parts for every distributed mod gun
            var randomMods = RandomAttachments.Build(distributed.Where(guns.ContainsKey).Select(f => guns[f]).ToList(), cache, mods,
                loadOrder.PriorityOrder.ConstructibleObject().WinningOverrides(), stem, report);

            // pools first: the main patch has them as masters; every output loads after the inputs, pools before the main patch
            Directory.CreateDirectory(dir);
            var ordering = mods.Select(m => m.ModKey).Concat(poolMods.Select(m => m.ModKey)).ToList();
            var outputs = new List<string>();
            foreach (var mod in poolMods.Concat(questMods).Concat(randomMods).Where(m => m.EnumerateMajorRecords().Any()))
            {
                var path = Path.Combine(dir, mod.ModKey.FileName);
                mod.WriteToBinary(path, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(ordering) });
                outputs.Add($"{mod.ModKey.FileName} ({mod.EnumerateMajorRecords().Count()} records, {PluginHeader.Masters(path).Count} masters)");
            }
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(ordering) });
            outputs.Add($"{outName} ({patch.EnumerateMajorRecords().Count()} records, {PluginHeader.Masters(outPath).Count} masters)");
            File.WriteAllLines(reportPath, report);
            Console.WriteLine($"guns {guns.Count}, units {units.Count}, pooled {pools.Values.Sum(p => p.Count)} under {pools.Count} anchors, "
                              + $"injector quests {questMods.Sum(m => m.Quests.Count)}, random-part guns {randomMods.Sum(m => m.Weapons.Count)}; report {reportPath}");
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

    private static LeveledItemEntry Entry(FormKey item, short level, short count = 1) => new()
    {
        Data = new LeveledItemEntryData { Level = level, Count = count, Reference = new FormLink<IItemGetter>(item) },
    };

    // The round each [[weapon]] row of the Flying BRICKS patch files gives a gun: the round's editor ID and name for
    // ammo = "Plugin|ID", the caliber ID (wof_556, ...) for caliber = "...". Files are named <plugin>.toml.
    private static Dictionary<FormKey, string> FlyingBricksRounds(string folder, ILinkCache cache)
    {
        var rounds = new Dictionary<FormKey, string>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.toml"))
        {
            var plugin = ModKey.FromFileName(Path.GetFileNameWithoutExtension(file));
            string? id = null, round = null;
            var inWeapon = false;
            void Flush()
            {
                if (inWeapon && id != null && round != null)
                    rounds[new FormKey(plugin, Convert.ToUInt32(id, 16) & 0xFFFFFF)] = round;
                id = round = null;
            }
            foreach (var raw in File.ReadLines(file))
            {
                var line = raw.Trim();
                if (line.StartsWith("[["))
                {
                    Flush();
                    inWeapon = line == "[[weapon]]";
                    continue;
                }
                var m = Regex.Match(line, "^(id|ammo|caliber)\\s*=\\s*\"([^\"]*)\"");
                if (!m.Success || !inWeapon)
                    continue;
                if (m.Groups[1].Value == "id")
                    id = m.Groups[2].Value;
                else if (m.Groups[1].Value == "caliber")
                    round = m.Groups[2].Value;
                else
                {
                    var parts = m.Groups[2].Value.Split('|');
                    var key = new FormKey(ModKey.FromFileName(parts[0]), Convert.ToUInt32(parts[1], 16) & 0xFFFFFF);
                    round = cache.TryResolve<IAmmunitionGetter>(key, out var a) ? $"{a.EditorID} {a.Name?.String}" : m.Groups[2].Value;
                }
            }
            Flush();
        }
        return rounds;
    }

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

    private static bool IsExcluded(string editorId, ModKey plugin, Rules rules) =>
        (rules.Overrides.TryGetValue(editorId, out var byId) && byId == "exclude")
        || (rules.Overrides.TryGetValue(plugin.FileName.String, out var byPlugin) && byPlugin == "exclude");

    private static string Classify(Unit unit, string ammo, Rules rules)
    {
        if (rules.Overrides.TryGetValue(unit.EditorId, out var byId))
            return byId;
        if (rules.Overrides.TryGetValue(unit.Plugin.FileName.String, out var byPlugin))
            return byPlugin;
        var gun = unit.Gun;
        var kws = gun.Keywords?.Select(k => k.FormKey).ToHashSet() ?? new HashSet<FormKey>();
        var name = $"{gun.EditorID} {gun.Name?.String} {unit.EditorId}";
        var pipe = Regex.IsMatch(name, rules.PipeNames);
        // most mod guns mark full auto with the weapon flag or the assault rifle keyword, not WeaponTypeAutomatic
        var auto = kws.Contains(KwAutomatic) || kws.Contains(KwAssaultRifle) || gun.Flags.HasFlag(Weapon.Flag.Automatic);
        var bolt = gun.Flags.HasFlag(Weapon.Flag.BoltAction);
        var pistolAmmo = Regex.IsMatch(ammo, rules.PistolAmmo);

        if (kws.Contains(KwExplosive) || kws.Overlaps(SpecialTypes))
            return "skip";
        if (kws.Contains(KwGatlingLaser))
            return "LL_Minigun";
        if (kws.Contains(KwLaser))
            return Regex.IsMatch(name, "(?i)institute|synth") ? "LL_InstituteLaserGun" : "LL_LaserGun";
        if (kws.Contains(KwPlasma))
            return "LL_PlasmaGun";
        if (kws.Contains(KwGauss))
            return "LL_GaussRifle";
        if (kws.Contains(KwGamma))
            return "LL_GammaGun";
        if (kws.Contains(KwMinigun) || kws.Contains(KwHeavy))
            return auto ? "LL_Minigun" : "skip";
        if (kws.Contains(KwShotgun) || Regex.IsMatch(ammo, "(?i)shotgun|gauge|\\bga\\b|shell"))
            return auto || gun.Capacity > 2 ? "LL_CombatShotgun" : "LL_DoubleBarrelShotgun";
        // without a pistol or rifle keyword the round decides: a pistol round makes it a handgun
        var magnum = Regex.IsMatch(ammo, rules.MagnumAmmo);
        if (kws.Contains(KwPistol) || (!kws.Contains(KwRifle) && !kws.Contains(KwSniper) && (pistolAmmo || magnum)))
        {
            if (pipe)
                return Regex.IsMatch(name, "(?i)revolver") ? "LL_PipeRevolver" : "LL_PipeGun";
            if (auto)
                return "LL_SubmachineGun";
            return magnum ? "LL_44" : "LL_10mm";
        }
        if (pipe)
            return kws.Contains(KwSniper) || bolt || Regex.IsMatch(name, "(?i)bolt") ? "LL_PipeBoltAction" : "LL_PipeGun";
        if (kws.Contains(KwSniper) || bolt)
            return "LL_HuntingRifle";
        if (auto)
            return pistolAmmo ? "LL_SubmachineGun" : "LL_AssaultRifle";
        if (kws.Contains(KwRifle))
            return pistolAmmo ? "LL_SubmachineGun" : Regex.IsMatch(name, "(?i)bolt|lever|hunting|sniper|marksman") ? "LL_HuntingRifle" : "LL_CombatRifle";
        return "LL_CombatRifle";
    }
}
