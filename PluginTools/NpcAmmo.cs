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
/// An NPC carrying a gun gets ammunition from the gun's NPC ammo list. Authors copy guns from others and keep the
/// list of the gun they copied (the Manwell rifle fires .308 and gave .44), so NPCs dropped rounds their gun does not
/// fire. Every playable gun whose NPC ammo list cannot give its round gets one that can: the list most guns firing
/// that round already use, else a copy of its own list with the round in place of the ammunition it held. Guns with
/// a Flying BRICKS [[weapon]] row are left alone, since Flying BRICKS gives them their caliber's list at load.
/// </summary>
public static class NpcAmmo
{
    public static int Run(Mo2Profile mo2, string patchesDir, string outPath, string reportPath)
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
            var lists = loadOrder.PriorityOrder.LeveledItem().WinningOverrides().ToDictionary(l => l.FormKey);

            // guns Flying BRICKS patches: "<plugin>.toml" files with [[weapon]] rows of hex IDs
            var patched = new HashSet<FormKey>();
            foreach (var file in Directory.EnumerateFiles(patchesDir, "*.toml"))
            {
                var plugin = ModKey.FromFileName(Path.GetFileNameWithoutExtension(file));
                var block = "";
                foreach (var raw in File.ReadLines(file))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("[["))
                        block = line;
                    else if (block == "[[weapon]]" && Regex.Match(line, "^id\\s*=\\s*\"([0-9A-Fa-f]+)\"") is { Success: true } m)
                        patched.Add(new FormKey(plugin, Convert.ToUInt32(m.Groups[1].Value, 16)));
                }
            }

            // the ammunition a leveled list can give, through its sublists
            var ammoCache = new Dictionary<FormKey, HashSet<FormKey>>();
            HashSet<FormKey> AmmoIn(FormKey list, HashSet<FormKey> path)
            {
                if (ammoCache.TryGetValue(list, out var known))
                    return known;
                var found = new HashSet<FormKey>();
                if (!path.Add(list) || !lists.TryGetValue(list, out var l))
                    return found;
                foreach (var e in l.Entries ?? Array.Empty<ILeveledItemEntryGetter>())
                {
                    var t = e.Data?.Reference.FormKey ?? FormKey.Null;
                    if (cache.TryResolve<IAmmunitionGetter>(t, out _))
                        found.Add(t);
                    else if (lists.ContainsKey(t))
                        found.UnionWith(AmmoIn(t, path));
                }
                path.Remove(list);
                return ammoCache[list] = found;
            }

            // the round a gun spawns firing: its default template's part that sets the ammunition (a receiver), through
            // the parts it includes, else the record's own round, which such a gun only carries as a placeholder
            FormKey? PartRound(FormKey part, int depth)
            {
                if (depth > 8 || !cache.TryResolve<IWeaponModificationGetter>(part, out var omod))
                    return null;
                var own = omod.Properties.OfType<IObjectModFormLinkIntPropertyGetter<Weapon.Property>>()
                    .FirstOrDefault(p => p.Property == Weapon.Property.Ammo)?.Record.FormKey;
                if (own is { IsNull: false })
                    return own;
                foreach (var include in omod.Includes ?? Array.Empty<IObjectModIncludeGetter>())
                    if (PartRound(include.Mod.FormKey, depth + 1) is { } nested)
                        return nested;
                return null;
            }
            FormKey? TemplateRound(IObjectTemplateGetter<Weapon.Property> template)
            {
                foreach (var include in template.Includes)
                    if (PartRound(include.Mod.FormKey, 0) is { } round)
                        return round;
                return null;
            }
            // A gun spawns from any of its templates, and a vanilla gun's templates fire different rounds (the hunting
            // rifle: .308, .50, .38, .45), so every round one of them fires is its own; its round for a new list is
            // the one its default template fires, else the record's.
            HashSet<FormKey> RoundsOf(IWeaponGetter w)
            {
                var rounds = new HashSet<FormKey> { w.Ammo.FormKey };
                foreach (var t in w.ObjectTemplates ?? Array.Empty<IObjectTemplateGetter<Weapon.Property>>())
                    if (TemplateRound(t) is { } r)
                        rounds.Add(r);
                return rounds;
            }
            FormKey RoundOf(IWeaponGetter w) =>
                w.ObjectTemplates?.FirstOrDefault(t => t.Default) is { } d && TemplateRound(d) is { } r ? r : w.Ammo.FormKey;

            var guns = loadOrder.PriorityOrder.Weapon().WinningOverrides()
                .Where(w => (w.MajorRecordFlagsRaw & 0x4) == 0 && !w.Flags.HasFlag(Weapon.Flag.NotPlayable) && !w.Ammo.IsNull && !w.NpcAddAmmoList.IsNull)
                .Select(w => (Gun: w, Round: RoundOf(w), Rounds: RoundsOf(w)))
                .ToList();
            // for each round, the NPC ammo lists of the guns that fire it and whose list gives it, by how many use each
            var usedFor = new Dictionary<FormKey, Dictionary<FormKey, int>>();
            foreach (var (w, round, _) in guns.Where(g => AmmoIn(g.Gun.NpcAddAmmoList.FormKey, new HashSet<FormKey>()).Contains(g.Round)))
            {
                var byList = usedFor.GetOrAdd(round);
                byList[w.NpcAddAmmoList.FormKey] = byList.GetValueOrDefault(w.NpcAddAmmoList.FormKey) + 1;
            }

            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools npc-ammo";
            var made = new Dictionary<(FormKey Ammo, FormKey Old), FormKey>();
            var report = new List<string>();
            foreach (var (w, ammo, rounds) in guns.Where(g => !patched.Contains(g.Gun.FormKey)))
            {
                var old = w.NpcAddAmmoList.FormKey;
                // a list that gives no ammunition at all means the NPC drops none, which gives no wrong round; one that
                // gives a round any of the gun's templates fires is the author's choice for a gun of several calibers
                var gives = AmmoIn(old, new HashSet<FormKey>());
                if (gives.Count == 0 || gives.Overlaps(rounds))
                    continue;
                var ammoName = cache.TryResolve<IAmmunitionGetter>(ammo, out var a) ? a.EditorID ?? ammo.ToString() : ammo.ToString();
                FormKey list;
                string how;
                if (usedFor.TryGetValue(ammo, out var byList))
                {
                    list = byList.OrderByDescending(kv => kv.Value).First().Key;
                    how = $"{lists[list].EditorID}, used by {byList[list]} guns firing it";
                }
                else if (!made.TryGetValue((ammo, old), out list))
                {
                    // the gun's own list with the round in place of every ammunition entry or ammunition list it held
                    var source = lists[old];
                    var copy = new LeveledItem(patch.GetNextFormKey(), Fallout4Release.Fallout4)
                    {
                        EditorID = $"ITC_NPCAmmo_{Regex.Replace(ammoName, "[^A-Za-z0-9]", "")}_{Regex.Replace(source.EditorID ?? "", "[^A-Za-z0-9]", "")}",
                        ChanceNone = source.ChanceNone,
                        MaxCount = source.MaxCount,
                        Flags = source.Flags,
                        Entries = new(),
                    };
                    foreach (var e in source.Entries ?? Array.Empty<ILeveledItemEntryGetter>())
                    {
                        if (e.Data is not { } d)
                            continue;
                        var t = d.Reference.FormKey;
                        var isAmmo = cache.TryResolve<IAmmunitionGetter>(t, out _) || (lists.ContainsKey(t) && AmmoIn(t, new HashSet<FormKey>()).Count > 0);
                        var entry = new LeveledItemEntry { Data = new LeveledItemEntryData { Level = d.Level, Count = d.Count, ChanceNone = d.ChanceNone } };
                        entry.Data.Reference.SetTo(isAmmo ? ammo : t);
                        copy.Entries.Add(entry);
                    }
                    patch.LeveledItems.Add(copy);
                    list = made[(ammo, old)] = copy.FormKey;
                    how = $"new {copy.EditorID}";
                }
                else
                    how = "new list made for another gun";
                patch.Weapons.GetOrAddAsOverride(w).NpcAddAmmoList.SetTo(list);
                report.Add($"{w.FormKey.ModKey.FileName,-48} {w.EditorID} ({w.Name?.String}) fires {ammoName}; list {lists.GetValueOrDefault(old)?.EditorID ?? old.ToString()} -> {how}");
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)) });
            File.WriteAllLines(reportPath, report.OrderBy(l => l));
            Console.WriteLine($"{report.Count} guns get an NPC ammo list that gives their round, {made.Count} lists made; "
                              + $"{patched.Count} guns left to Flying BRICKS -> {outPath} ({PluginHeader.Masters(outPath).Count} masters)");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
