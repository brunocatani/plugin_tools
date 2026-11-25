using System.Text;
using System.Text.Json;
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
/// Puts modded weapons in place of others wherever the load order hands them out: the winning versions of leveled
/// item lists, NPC inventories, outfits, containers and placed objects that reference a mapped weapon are
/// overridden with the replacement. Each map entry ({"from", "to", "scope"}) applies everywhere ("all") or only to
/// records Fallout34.esm or FalloutNV34.esm define ("f34"), for a vanilla gun those plugins use in their own lists.
/// "replace" turns the weapon record itself into a copy of the replacement's winning version (keeping its form ID and
/// editor ID), so everything that hands it out, scripts included (a quest's AddItem, a start gift), gives the
/// replacement; its references stay as they are. The entry's "parts" (the replacement's own object mods) are fitted to
/// every template on their attach points, so a silenced or scoped variant stays one, and "keepName" keeps a unique's
/// name. "keepAmmo" keeps the weapon's round and NPC ammo list (darts, missiles, charge packs: a round the replacement's
/// mod does not know); a template part that sets the round is fitted as a copy without that. The weapon's object effect
/// stays when neither the replacement nor its template parts bring one. Flying BRICKS rows that address the replacement by ID ([[weapon]], [[damage]], [[default]]) are written again
/// for the copy, in a patch file named after the copy's plugin next to --out; where Flying BRICKS ships a file of that
/// name, a [[weapon]] row's exact ammunition is set on the copy instead; a file of that name in one of the other --patches
/// folders is carried into the written one, which hides it.
/// Placed objects get their winning worldspace and cell copied first, so the patch changes nothing else about them.
/// </summary>
public static class WeaponSwap
{
    private static readonly HashSet<ModKey> F34 = [ModKey.FromFileName("Fallout34.esm"), ModKey.FromFileName("FalloutNV34.esm")];

    private sealed record Entry(string From, string To, string Scope, string? Note, List<string>? Parts, bool KeepName, bool KeepAmmo);

    private static readonly HashSet<string> IdRows = ["[[weapon]]", "[[damage]]", "[[default]]"];

    /// <summary>Flying BRICKS rows that address a weapon by ID, by (plugin base name, ID): each row's lines after its
    /// header.</summary>
    private static Dictionary<(string Plugin, uint Id), List<(string Header, List<string> Lines)>> WeaponRows(string patchesDir)
    {
        var rows = new Dictionary<(string, uint), List<(string, List<string>)>>();
        foreach (var file in Directory.EnumerateFiles(patchesDir, "*.toml"))
        {
            // "<plugin>.<ext>.toml" applies to every extension of the plugin's base name
            var plugin = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file)).ToLowerInvariant();
            string? header = null;
            List<string>? lines = null;
            void Close()
            {
                var id = lines?.Select(l => System.Text.RegularExpressions.Regex.Match(l, "^id\\s*=\\s*\"([0-9A-Fa-f]+)\"")).FirstOrDefault(m => m.Success);
                if (header != null && IdRows.Contains(header) && id != null)
                    rows.GetOrAdd((plugin, Convert.ToUInt32(id.Groups[1].Value, 16) & 0xFFFFFF)).Add((header, lines!));
            }
            foreach (var raw in File.ReadLines(file))
            {
                var line = raw.Trim();
                if (line.StartsWith("[["))
                {
                    Close();
                    header = line;
                    lines = [];
                }
                else if (lines != null && line.Length > 0 && !line.StartsWith('#'))
                    lines.Add(line);
            }
            Close();
        }
        return rows;
    }

    /// <summary>A patch file's rows without those that address one of the weapons by ID.</summary>
    private static string CarriedRows(string file, IReadOnlySet<uint> weapons)
    {
        var kept = new StringBuilder();
        foreach (var block in System.Text.RegularExpressions.Regex.Split(File.ReadAllText(file).Replace("\r\n", "\n"), @"(?m)^(?=\[\[)"))
        {
            var header = block.Split('\n')[0].Trim();
            var id = System.Text.RegularExpressions.Regex.Match(block, "(?m)^id\\s*=\\s*\"([0-9A-Fa-f]+)\"");
            if (!(IdRows.Contains(header) && id.Success && weapons.Contains(Convert.ToUInt32(id.Groups[1].Value, 16) & 0xFFFFFF)))
                kept.Append(block.TrimEnd('\n')).Append("\n\n");
        }
        return kept.ToString();
    }

    private static readonly FormKey LegendaryPoint = FormKey.Factory("1E32C8:Fallout4.esm");

    private const int MaxMasters = 250; // the engine's limit is 254; the margin covers masters links of copied records add

    /// <summary>Plugins a placed copy needs as masters: the plugins defining the reference, its winning cell and
    /// worldspace, the replacement weapon, and every form those records link to.</summary>
    private static HashSet<ModKey> MastersOf(ILinkCache<IFallout4Mod, IFallout4ModGetter> cache, IModContext<IFallout4Mod, IFallout4ModGetter, IPlacedObject, IPlacedObjectGetter> ctx, FormKey to)
    {
        var records = new List<IMajorRecordGetter> { ctx.Record };
        for (var p = ctx.Parent; p != null; p = p.Parent)
        {
            if (p.Record is ICellGetter cell && cache.TryResolve<ICellGetter>(cell.FormKey, out var c))
                records.Add(c);
            else if (p.Record is IWorldspaceGetter ws && cache.TryResolve<IWorldspaceGetter>(ws.FormKey, out var w))
                records.Add(w);
        }
        var keys = new HashSet<ModKey> { to.ModKey };
        foreach (var r in records)
        {
            keys.Add(r.FormKey.ModKey);
            foreach (var link in r.EnumerateFormLinks())
                keys.Add(link.FormKey.ModKey);
        }
        keys.Remove(ModKey.Null);
        return keys;
    }

    public static int Run(Mo2Profile mo2, string mapPath, IReadOnlyList<string> patchesDirs, string outPath, string reportPath)
    {
        var patchesDir = patchesDirs[0];
        var outName = Path.GetFileName(outPath);
        var stem = Path.GetFileNameWithoutExtension(outName);
        // its own earlier outputs are no input: their copies already hold the replacements
        bool Own(string p) => p.Equals(outName, StringComparison.OrdinalIgnoreCase)
                              || System.Text.RegularExpressions.Regex.IsMatch(p, $"^{System.Text.RegularExpressions.Regex.Escape(stem)}_Placed\\d+\\.esp$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var names = mo2.LoadOrder.Where(p => !Own(p)).ToList();
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }
        var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(mapPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];

        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var active = mods.Select(m => m.ModKey).ToHashSet();
            var report = new List<string>();

            // a swap whose target plugin is not active would hand out nothing: it is skipped and reported
            var map = new Dictionary<FormKey, (FormKey To, bool F34Only)>();
            foreach (var e in entries)
            {
                var to = FormKey.Factory(e.To);
                if (!active.Contains(to.ModKey))
                {
                    report.Add($"SKIP   {e.Note ?? e.From}: {to.ModKey} is not active");
                    continue;
                }
                if (e.Scope != "replace")
                    map[FormKey.Factory(e.From)] = (to, e.Scope == "f34");
            }

            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools swap-weapons";
            var used = new Dictionary<FormKey, int>();

            // the replacement for one reference in a record, or null when it stays
            FormKey? Swap(IMajorRecordGetter owner, FormKey item)
            {
                if (!map.TryGetValue(item, out var s) || (s.F34Only && !F34.Contains(owner.FormKey.ModKey)))
                    return null;
                used[item] = used.GetValueOrDefault(item) + 1;
                return s.To;
            }

            var tally = new Dictionary<string, int>();
            void Count(string kind) => tally[kind] = tally.GetValueOrDefault(kind) + 1;

            foreach (var list in loadOrder.PriorityOrder.LeveledItem().WinningOverrides())
            {
                if (!(list.Entries ?? []).Any(e => e.Data != null && Swap(list, e.Data.Reference.FormKey) != null))
                    continue;
                var copy = patch.LeveledItems.GetOrAddAsOverride(list);
                foreach (var e in copy.Entries!)
                    if (e.Data != null && Swap(list, e.Data.Reference.FormKey) is { } to)
                        e.Data.Reference.SetTo(to);
                Count("leveled lists");
            }
            foreach (var npc in loadOrder.PriorityOrder.Npc().WinningOverrides())
            {
                if (!(npc.Items ?? []).Any(i => Swap(npc, i.Item.Item.FormKey) != null))
                    continue;
                var copy = patch.Npcs.GetOrAddAsOverride(npc);
                foreach (var i in copy.Items!)
                    if (Swap(npc, i.Item.Item.FormKey) is { } to)
                        i.Item.Item.SetTo(to);
                Count("NPCs");
            }
            foreach (var cont in loadOrder.PriorityOrder.Container().WinningOverrides())
            {
                if (!(cont.Items ?? []).Any(i => Swap(cont, i.Item.Item.FormKey) != null))
                    continue;
                var copy = patch.Containers.GetOrAddAsOverride(cont);
                foreach (var i in copy.Items!)
                    if (Swap(cont, i.Item.Item.FormKey) is { } to)
                        i.Item.Item.SetTo(to);
                Count("containers");
            }
            foreach (var outfit in loadOrder.PriorityOrder.Outfit().WinningOverrides())
            {
                if (!(outfit.Items ?? []).Any(i => Swap(outfit, i.FormKey) != null))
                    continue;
                var copy = patch.Outfits.GetOrAddAsOverride(outfit);
                for (var i = 0; i < copy.Items!.Count; i++)
                    if (Swap(outfit, copy.Items[i].FormKey) is { } to)
                        copy.Items[i] = new FormLink<IOutfitTargetGetter>(to);
                Count("outfits");
            }
            // placed copies sit in cells many plugins edit, and each copied cell brings its masters: they go into
            // _PlacedN plugins, a new one whenever the next copy would take the current one past the master limit
            var placedMods = new List<(Fallout4Mod Mod, HashSet<ModKey> Masters)>();
            foreach (var ctx in loadOrder.PriorityOrder.PlacedObject().WinningContextOverrides(cache))
            {
                if (Swap(ctx.Record, ctx.Record.Base.FormKey) is not { } to)
                    continue;
                var needs = MastersOf(cache, ctx, to);
                var target = placedMods.FirstOrDefault(p => p.Masters.Union(needs).Count() < MaxMasters);
                if (target.Mod == null)
                {
                    target = (new Fallout4Mod(ModKey.FromFileName($"{stem}_Placed{placedMods.Count + 1}.esp"), Fallout4Release.Fallout4)
                        { IsSmallMaster = true }, new HashSet<ModKey>());
                    target.Mod.ModHeader.Author = "plugin_tools swap-weapons";
                    placedMods.Add(target);
                }
                target.Masters.UnionWith(needs);
                DropPlugin.AddParents(cache, ctx, target.Mod);
                ctx.GetOrAddAsOverride(target.Mod).Base.SetTo(to);
                Count("placed objects");
            }

            var fbRows = WeaponRows(patchesDir);
            var rowsFor = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
            FormKey AttachPoint(FormKey part) =>
                cache.TryResolve<IAObjectModificationGetter>(part, out var o) ? o.AttachPoint.FormKey : FormKey.Null;
            // the attach points a part offers, a collection's parts included
            void OfferedSlots(FormKey part, HashSet<FormKey> slots)
            {
                if (!cache.TryResolve<IAObjectModificationGetter>(part, out var o))
                    return;
                slots.UnionWith((o.AttachParentSlots ?? []).Select(s => s.FormKey));
                foreach (var inner in o.Includes)
                    OfferedSlots(inner.Mod.FormKey, slots);
            }
            // an object mod that sets the weapon's round, copied without that (one copy each); null for any other part
            var roundless = new Dictionary<FormKey, FormKey>();
            FormKey? WithoutRound(FormKey part)
            {
                if (roundless.TryGetValue(part, out var made))
                    return made;
                if (!cache.TryResolve<IWeaponModificationGetter>(part, out var omod)
                    || !omod.Properties.OfType<IObjectModFormLinkIntPropertyGetter<Weapon.Property>>().Any(p => p.Property == Weapon.Property.Ammo))
                    return null;
                var copy = (WeaponModification)omod.Duplicate(patch.GetNextFormKey());
                copy.EditorID = $"ITC_{omod.EditorID}_KeepRound";
                copy.Properties.RemoveWhere(p => p is ObjectModFormLinkIntProperty<Weapon.Property> { Property: Weapon.Property.Ammo });
                patch.ObjectModifications.Add(copy);
                return roundless[part] = copy.FormKey;
            }
            foreach (var e in entries.Where(e => e.Scope == "replace"))
            {
                var from = FormKey.Factory(e.From);
                var to = FormKey.Factory(e.To);
                if (!active.Contains(to.ModKey))
                    continue;
                if (!cache.TryResolve<IWeaponGetter>(from, out var old) || !cache.TryResolve<IWeaponGetter>(to, out var with))
                {
                    report.Add($"SKIP   replace {e.Note ?? e.From}: weapon not found");
                    continue;
                }
                var copy = with.Duplicate(from);
                copy.EditorID = old.EditorID;
                if (e.KeepName)
                    copy.Name = old.Name?.String;
                var byPoint = new Dictionary<FormKey, FormKey>();
                foreach (var part in (e.Parts ?? []).Select(p => FormKey.Factory(p)))
                {
                    var ap = AttachPoint(part);
                    if (ap.IsNull)
                    {
                        Console.WriteLine($"{e.Note ?? e.From}: part {part} is not a weapon mod with an attach point");
                        return 2;
                    }
                    byPoint[ap] = part;
                }
                // a legendary effect's attach point is the weapon's own; a gun without templates gets one for its parts
                if (byPoint.ContainsKey(LegendaryPoint) && copy.AttachParentSlots?.Any(s => s.FormKey == LegendaryPoint) != true)
                    (copy.AttachParentSlots ??= []).Add(LegendaryPoint.ToLink<IKeywordGetter>());
                if (copy.ObjectTemplates is not { Count: > 0 } && byPoint.Count > 0)
                {
                    var made = new ObjectTemplate<Weapon.Property> { Default = true, AddonIndex = -1 };
                    foreach (var part in byPoint.Values)
                        made.Includes.Add(new ObjectTemplateInclude { Mod = part.ToLink<IAObjectModificationGetter>(), Optional = false, DontUseAll = true });
                    copy.ObjectTemplates = [made];
                }
                // an empty template spawns the bare gun: a part alone there has nothing to mount on
                foreach (var template in (copy.ObjectTemplates ?? []).Where(t => t.Includes.Count > 0))
                    WeaponVariants.FitParts(template, byPoint, AttachPoint);
                // a part mounts only on an attach point the gun or one of its fitted parts offers
                foreach (var template in (copy.ObjectTemplates ?? []).Where(t => t.Includes.Count > 0))
                {
                    var slots = (copy.AttachParentSlots ?? []).Select(s => s.FormKey).ToHashSet();
                    foreach (var include in template.Includes)
                        OfferedSlots(include.Mod.FormKey, slots);
                    foreach (var (ap, part) in byPoint.Where(p => !slots.Contains(p.Key)))
                        report.Add($"UNFIT  {e.Note ?? e.From}: {part} needs attach point {(cache.TryResolve<IKeywordGetter>(ap, out var k) ? k.EditorID : ap.ToString())}, which {with.EditorID}'s template {template.Name?.String} does not offer");
                }
                if (e.KeepAmmo)
                {
                    // one fusion core is hundreds of shots: a gun that gives it up takes the original capacity too
                    if (cache.TryResolve<IAmmunitionGetter>(copy.Ammo.FormKey, out var core) && core.Health > 0)
                        copy.Capacity = old.Capacity;
                    copy.Ammo.SetTo(old.Ammo.FormKeyNullable);
                    copy.NpcAddAmmoList.SetTo(old.NpcAddAmmoList.FormKeyNullable);
                    if (copy.ExtraData is { ProjectileOverride.IsNull: true } shot && old.ExtraData is { } was)
                        shot.ProjectileOverride.SetTo(was.ProjectileOverride.FormKey);
                    foreach (var include in (copy.ObjectTemplates ?? []).SelectMany(t => t.Includes))
                        if (WithoutRound(include.Mod.FormKey) is { } part)
                            include.Mod.SetTo(part);
                }

                // a weapon's own effect (a charged blade, the arc welder's shock) stays when the replacement brings none
                var effect = "";
                if (copy.ObjectEffect.IsNull && !old.ObjectEffect.IsNull
                    && !(copy.ObjectTemplates ?? []).SelectMany(t => t.Includes).Any(i => cache.TryResolve<IWeaponModificationGetter>(i.Mod.FormKey, out var o)
                        && o.Properties.Any(p => p.Property == Weapon.Property.Enchantments)))
                {
                    copy.ObjectEffect.SetTo(old.ObjectEffect.FormKey);
                    copy.EnchantmentAmount = old.EnchantmentAmount;
                    effect = cache.TryResolve<IMajorRecordGetter>(old.ObjectEffect.FormKey, out var ench) ? ench.EditorID ?? "" : old.ObjectEffect.FormKey.ToString();
                }

                // the replacement's Flying BRICKS rows, again for the copy's ID; one that keeps its round takes none of
                // the replacement's caliber
                var rows = (fbRows.GetValueOrDefault((to.ModKey.Name.ToLowerInvariant(), to.ID)) ?? [])
                    .Where(r => !e.KeepAmmo || r.Header != "[[weapon]]").ToList();
                var shipped = File.Exists(Path.Combine(patchesDir, from.ModKey.FileName + ".toml"));
                foreach (var (header, lines) in rows)
                {
                    var ammo = lines.Select(l => System.Text.RegularExpressions.Regex.Match(l, "^ammo\\s*=\\s*\"([^|\"]+)\\|([0-9A-Fa-f]+)\"")).FirstOrDefault(m => m.Success);
                    if (shipped && header == "[[weapon]]" && ammo != null)
                        copy.Ammo.SetTo(new FormKey(ModKey.FromFileName(ammo.Groups[1].Value), Convert.ToUInt32(ammo.Groups[2].Value, 16) & 0xFFFFFF));
                    else if (shipped)
                        report.Add($"SKIP   Flying BRICKS {header} of {to} for {from}: Flying BRICKS ships {from.ModKey.FileName}.toml");
                    else
                    {
                        var sb = rowsFor.GetOrAdd(from.ModKey.FileName);
                        sb.AppendLine().AppendLine(header).AppendLine($"id = \"{from.ID:X6}\"");
                        foreach (var l in lines.Where(l => !l.StartsWith("id") && !l.StartsWith("name")))
                            sb.AppendLine(l);
                        sb.AppendLine($"name = \"{old.EditorID} as {with.EditorID}\"");
                    }
                }
                patch.Weapons.Set(copy);
                string Round(FormKey k) => cache.TryResolve<IAmmunitionGetter>(k, out var a) ? a.EditorID ?? k.ToString() : "none";
                report.Add($"REPLACE {from} {old.EditorID} is now {to} {with.EditorID}" + (e.KeepName ? $" named {old.Name?.String}" : "")
                           + $"; round {Round(old.Ammo.FormKey)}" + (copy.Ammo.FormKey == old.Ammo.FormKey ? "" : $" -> {Round(copy.Ammo.FormKey)}") + (effect.Length > 0 ? $"; keeps its effect {effect}" : "")
                           + (byPoint.Count > 0 ? " with " + string.Join(", ", byPoint.Values.Select(p => cache.TryResolve<IMajorRecordGetter>(p, out var r) ? r.EditorID : p.ToString())) : "")
                           + (rows.Count > 0 ? $"; {rows.Count} Flying BRICKS rows" : ""));
                Count("weapons replaced");
            }

            foreach (var (from, (to, _)) in map.OrderBy(m => m.Key.ToString()))
                report.Add(used.TryGetValue(from, out var n) ? $"SWAP   {from} -> {to}: {n} references" : $"UNUSED {from} -> {to}: no reference");
            File.WriteAllLines(reportPath, report);
            var summary = string.Join(", ", tally.Select(t => $"{t.Value} {t.Key}"));
            if (tally.Count == 0)
            {
                Console.WriteLine("nothing to write; report " + reportPath);
                return 0;
            }
            var folder = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(folder);
            // the number of _Placed plugins follows the load order, so earlier ones go first
            foreach (var old in Directory.GetFiles(folder, $"{stem}_Placed*.esp"))
                File.Delete(old);
            var written = new List<string>();
            foreach (var mod in placedMods.Select(p => p.Mod).Prepend(patch))
            {
                var path = Path.Combine(folder, mod.ModKey.FileName);
                mod.WriteToBinary(path, new BinaryWriteParameters
                {
                    MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)),
                });
                written.Add($"{mod.ModKey.FileName} ({PluginHeader.Masters(path).Count} masters)");
            }
            var fb = Path.Combine(folder, "F4SE", "Plugins", "Flying_BRICKS", "Patches");
            if (Directory.Exists(fb))
                Directory.Delete(fb, true);
            foreach (var (plugin, sb) in rowsFor)
            {
                // this file hides one of the same name in the --patches add-on folders, so it carries that one's rows,
                // except the replaced weapons' own
                var replaced = entries.Where(e => e.Scope == "replace").Select(e => FormKey.Factory(e.From))
                    .Where(k => k.ModKey.FileName.String.Equals(plugin, StringComparison.OrdinalIgnoreCase)).Select(k => k.ID).ToHashSet();
                var addOn = patchesDirs.Skip(1).Select(d => Path.Combine(d, plugin + ".toml")).FirstOrDefault(File.Exists);
                var carried = addOn == null ? "" : CarriedRows(addOn, replaced);
                Directory.CreateDirectory(fb);
                File.WriteAllText(Path.Combine(fb, plugin + ".toml"),
                    $"# Flying BRICKS patch for {plugin}, written by plugin_tools swap-weapons: its weapons replaced by modded guns keep those guns' rows.\n"
                    + carried + sb);
                written.Add($"Flying BRICKS {plugin}.toml" + (addOn == null ? "" : $" (with {System.Text.RegularExpressions.Regex.Count(carried, @"^\[\[", System.Text.RegularExpressions.RegexOptions.Multiline)} rows of {addOn})"));
            }
            Console.WriteLine($"written {string.Join(", ", written)}: {summary}; report {reportPath}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
