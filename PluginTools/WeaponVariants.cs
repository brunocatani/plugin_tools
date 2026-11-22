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
/// New weapons built from an existing gun and a set of its parts: each variant is a copy of the base gun's winning
/// record with its own editor ID and name, and one object template, the base plugin's own default template with every
/// include whose attach point one of the variant's parts fills replaced by that part (a part filling an attach point
/// the template lacks is added). A weapon mod's level-gated part kits (the R91 kits of the G3 R91 expansion) become a
/// gun that spawns as that weapon, which a weapon swap can then hand out. The output's Flying BRICKS patch file gives
/// each variant the base gun's caliber.
/// A variant can also bring its own object mods (<c>mods</c>), which its parts name as <c>@EditorID</c>: a copy of a
/// part with another model (a body whose mesh has the connect points the variant's parts need, when an overhaul
/// replaced that part's mesh with one that lacks them), or a new part collection with its own picks and levels (when
/// an overhaul reused some of a kit's records as other parts).
/// </summary>
public static class WeaponVariants
{
    private sealed record Pick(string Mod, byte Level);
    private sealed record NewMod(string EditorId, string? Copy, string? Model, List<Pick>? Picks);
    private sealed record Spec(string Base, string EditorId, string Name, List<string> Parts, string Caliber, string? Note, List<NewMod>? Mods);

    /// <summary>Every include of the template on an attach point one of the parts fills becomes that part; a part
    /// whose attach point the template lacks is added.</summary>
    internal static void FitParts(ObjectTemplate<Weapon.Property> template, IReadOnlyDictionary<FormKey, FormKey> byPoint, Func<FormKey, FormKey> attachPoint)
    {
        var filled = new HashSet<FormKey>();
        foreach (var include in template.Includes)
        {
            var ap = attachPoint(include.Mod.FormKey);
            if (byPoint.TryGetValue(ap, out var part))
            {
                include.Mod.SetTo(part);
                include.DontUseAll = true;
                filled.Add(ap);
            }
        }
        foreach (var (ap, part) in byPoint.Where(kv => !filled.Contains(kv.Key)))
            template.Includes.Add(new ObjectTemplateInclude { Mod = part.ToLink<IAObjectModificationGetter>(), Optional = false, DontUseAll = true });
    }

    public static int Run(Mo2Profile mo2, string specPath, string outPath)
    {
        var outName = Path.GetFileName(outPath);
        var names = mo2.LoadOrder.Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }
        var specs = JsonSerializer.Deserialize<List<Spec>>(File.ReadAllText(specPath), DistributionRules.Json)!;
        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools weapon-variants";
            // a part collection has no item type, so it reads as the generic object mod; both carry the attach point
            FormKey AttachPoint(FormKey part) =>
                cache.TryResolve<IAObjectModificationGetter>(part, out var o) ? o.AttachPoint.FormKey : FormKey.Null;

            var toml = new StringBuilder();
            toml.AppendLine($"# Flying BRICKS patch for {outName}, written by plugin_tools weapon-variants: each variant fires its base gun's round.");
            foreach (var spec in specs)
            {
                var baseKey = FormKey.Factory(spec.Base);
                if (!cache.TryResolve<IWeaponGetter>(baseKey, out var winner))
                {
                    Console.WriteLine($"{spec.EditorId}: base gun {spec.Base} is not in the load order");
                    return 2;
                }
                // the base plugin's own template: later plugins (random parts) replace its includes
                var origin = mods.First(m => m.ModKey == baseKey.ModKey).Weapons.First(w => w.FormKey == baseKey);
                var template = (origin.ObjectTemplates ?? Array.Empty<IObjectTemplateGetter<Weapon.Property>>()).FirstOrDefault(t => t.Default)
                               ?? origin.ObjectTemplates?.FirstOrDefault();
                if (template == null)
                {
                    Console.WriteLine($"{spec.EditorId}: {origin.EditorID} has no object template");
                    return 2;
                }
                // the weapon takes its ID before its own mods, so the ID a weapon swap names does not move when mods
                // are added
                var weaponKey = patch.GetNextFormKey();
                // the variant's own object mods: their attach points are known here, the cache cannot resolve them
                var own = new Dictionary<string, (FormKey Key, FormKey AttachPoint)>();
                foreach (var m in spec.Mods ?? new List<NewMod>())
                {
                    WeaponModification made;
                    if (m.Copy != null)
                    {
                        if (!cache.TryResolve<IWeaponModificationGetter>(FormKey.Factory(m.Copy), out var source))
                        {
                            Console.WriteLine($"{spec.EditorId}: {m.EditorId} copies {m.Copy}, which is not a weapon mod in the load order");
                            return 2;
                        }
                        made = source.Duplicate(patch.GetNextFormKey());
                        if (m.Model != null)
                            made.Model = new Model { File = m.Model };
                    }
                    else if (m.Picks is { Count: > 0 })
                    {
                        var points = m.Picks.Select(p => AttachPoint(FormKey.Factory(p.Mod))).Distinct().ToList();
                        if (points.Count != 1 || points[0].IsNull)
                        {
                            Console.WriteLine($"{spec.EditorId}: the picks of {m.EditorId} must be weapon mods on one attach point: "
                                              + string.Join(", ", m.Picks.Select(p => cache.TryResolve<IMajorRecordGetter>(FormKey.Factory(p.Mod), out var r) ? $"{r.EditorID} on {AttachPoint(r.FormKey)}" : $"{p.Mod} not found")));
                            return 2;
                        }
                        // flag 0x80 keeps the picked part when the gun is loaded from a save (RandomAttachments.cs)
                        made = new WeaponModification(patch.GetNextFormKey(), Fallout4Release.Fallout4)
                        {
                            MajorRecordFlagsRaw = PartLevels.ModCollectionFlag,
                            AttachPoint = points[0].ToLink<IKeywordGetter>(),
                            Includes = m.Picks.Select(p => new ObjectModInclude
                            {
                                Mod = FormKey.Factory(p.Mod).ToLink<IAObjectModificationGetter>(), MinimumLevel = p.Level, Optional = false, DoNotUseAll = true,
                            }).ToExtendedList(),
                        };
                    }
                    else
                    {
                        Console.WriteLine($"{spec.EditorId}: {m.EditorId} needs either copy or picks");
                        return 2;
                    }
                    made.EditorID = m.EditorId;
                    patch.ObjectModifications.Add(made);
                    own["@" + m.EditorId] = (made.FormKey, made.AttachPoint.FormKey);
                }

                var parts = spec.Parts.Select(p => own.TryGetValue(p, out var o) ? o.Key : FormKey.Factory(p)).ToList();
                var ownPoints = own.Values.ToDictionary(v => v.Key, v => v.AttachPoint);
                var byPoint = new Dictionary<FormKey, FormKey>();
                foreach (var p in parts)
                {
                    var ap = ownPoints.TryGetValue(p, out var o) ? o : AttachPoint(p);
                    if (ap.IsNull)
                    {
                        Console.WriteLine($"{spec.EditorId}: part {p} is not a weapon mod with an attach point ("
                                          + (cache.TryResolve<IMajorRecordGetter>(p, out var r) ? $"{r.GetType().Name} {r.EditorID}" : "not found") + ")");
                        return 2;
                    }
                    byPoint[ap] = p;
                }
                var copy = template.DeepCopy();
                copy.Name = spec.EditorId;
                copy.Default = true;
                FitParts(copy, byPoint, AttachPoint);

                var weapon = winner.Duplicate(weaponKey);
                weapon.EditorID = spec.EditorId;
                weapon.Name = spec.Name;
                weapon.ObjectTemplates = new ExtendedList<ObjectTemplate<Weapon.Property>> { copy };
                patch.Weapons.Add(weapon);
                toml.AppendLine().AppendLine("[[weapon]]").AppendLine($"id = \"{weapon.FormKey.ID:X6}\"")
                    .AppendLine($"caliber = \"{spec.Caliber}\"").AppendLine($"name = \"{spec.EditorId}\"");
                var ownNames = own.ToDictionary(kv => kv.Value.Key, kv => kv.Key.TrimStart('@'));
                Console.WriteLine($"{spec.EditorId} [{weapon.FormKey}] from {winner.EditorID}: "
                                  + string.Join(", ", copy.Includes.Select(i => ownNames.TryGetValue(i.Mod.FormKey, out var on) ? on
                                      : cache.TryResolve<IMajorRecordGetter>(i.Mod.FormKey, out var r) ? r.EditorID : i.Mod.FormKey.ToString())));
            }
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)) });
            var fb = Path.Combine(dir, "F4SE", "Plugins", "Flying_BRICKS", "Patches");
            Directory.CreateDirectory(fb);
            File.WriteAllText(Path.Combine(fb, outName + ".toml"), toml.ToString());
            Console.WriteLine($"written {outPath} ({patch.Weapons.Count} weapons, {patch.ObjectModifications.Count} object mods, {PluginHeader.Masters(outPath).Count} masters) and its Flying BRICKS patch file");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
