using System.Text.RegularExpressions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Noggog;

namespace PluginTools;

/// <summary>
/// Gives distributed mod guns random parts, the way "Randomized Attachment Packed Vanilla Guns" does for the vanilla
/// guns: each object template include whose slot has more than one fitting part is replaced by a mod collection (an
/// OMOD whose includes are the choices, each marked "don't use all"), so the engine picks one part per slot when the gun
/// spawns. The choices for a slot are the parts the gun's own templates use there plus the craftable parts of the gun's
/// plugin that target one of its keywords (the workbench's test). A part only joins a slot's choices when it fires the
/// same round as the part the template names, so a gun keeps its authored round and Flying BRICKS patch. Legendary
/// parts never join, and cosmetic slots only mix the looks the gun's templates use. The overrides and collections are written to chunked light plugins whose masters stay under the
/// 254 limit.
/// </summary>
internal static class RandomAttachments
{
    private const int MasterLimit = 230;
    // new light plugin records run from 0x800 to 0xFFF
    private const int MaxNewRecords = 2000;
    private const int ModCollectionFlag = 0x80;
    private static readonly Regex Legendary = new("(?i)legendary");
    // A look (paint, material, skin, decals) is a named variant's identity: those slots only mix the looks the gun's own
    // templates already use, never every craftable finish.
    private static readonly Regex Cosmetic = new("(?i)paint|material|skin|decal|camo|finish|colou?r");

    // one slot of one template that becomes a collection: its choices and attach point
    private sealed record Swap(int Template, int Include, string Key);

    private sealed record Plan(IWeaponGetter Gun, List<Swap> Swaps, Dictionary<string, (FormKey AttachPoint, List<FormKey> Choices)> Collections);

    public static List<Fallout4Mod> Build(IReadOnlyCollection<IWeaponGetter> guns, ILinkCache cache, IReadOnlyList<IFallout4ModDisposableGetter> mods,
                                          IEnumerable<IConstructibleObjectGetter> recipes, string stem, List<string> report)
    {
        var crafted = recipes.Select(r => r.CreatedObject.FormKey).Where(f => !f.IsNull).ToHashSet();
        var ownParts = mods.ToDictionary(m => m.ModKey,
            m => m.ObjectModifications.OfType<IWeaponModificationGetter>().Where(o => o.FormKey.ModKey == m.ModKey).Select(o => o.FormKey).ToList());

        string ApName(FormKey ap) => cache.TryResolve<IKeywordGetter>(ap, out var k) ? k.EditorID ?? "" : "";
        IWeaponModificationGetter? Part(FormKey key) =>
            cache.TryResolve<IAObjectModificationGetter>(key, out var o) && o is IWeaponModificationGetter w && !w.AttachPoint.IsNull ? w : null;
        FormKey RoundOf(IWeaponModificationGetter part) =>
            part.Properties.OfType<IObjectModFormLinkIntPropertyGetter<Weapon.Property>>().FirstOrDefault(p => p.Property == Weapon.Property.Ammo)?.Record.FormKey
            ?? FormKey.Null;

        // 1. plans: which template includes become which collections
        var plans = new List<Plan>();
        foreach (var gun in guns.OrderBy(g => g.FormKey.ModKey.FileName.String).ThenBy(g => g.EditorID))
        {
            if (gun.ObjectTemplates == null || gun.ObjectTemplates.Count == 0)
                continue;
            var kws = gun.Keywords?.Select(k => k.FormKey).ToHashSet() ?? new HashSet<FormKey>();
            var inTemplates = gun.ObjectTemplates.SelectMany(t => t.Includes).Select(i => i.Mod.FormKey).ToHashSet();
            var candidates = inTemplates.Concat(ownParts.GetValueOrDefault(gun.FormKey.ModKey) ?? new List<FormKey>())
                .Distinct().Select(Part).OfType<IWeaponModificationGetter>()
                .Where(p => !Legendary.IsMatch(p.EditorID ?? "") && !Legendary.IsMatch(ApName(p.AttachPoint.FormKey)))
                .Where(p => inTemplates.Contains(p.FormKey)
                            || (!Cosmetic.IsMatch(ApName(p.AttachPoint.FormKey)) && crafted.Contains(p.FormKey)
                                && p.TargetOmodKeywords != null && p.TargetOmodKeywords.Any(k => kws.Contains(k.FormKey))))
                .ToList();
            var bySlot = candidates.GroupBy(p => p.AttachPoint.FormKey).ToDictionary(g => g.Key, g => g.ToList());

            var plan = new Plan(gun, new List<Swap>(), new Dictionary<string, (FormKey, List<FormKey>)>());
            for (var t = 0; t < gun.ObjectTemplates.Count; t++)
            {
                var includes = gun.ObjectTemplates[t].Includes;
                for (var i = 0; i < includes.Count; i++)
                {
                    var part = Part(includes[i].Mod.FormKey);
                    if (part == null || !bySlot.TryGetValue(part.AttachPoint.FormKey, out var slot))
                        continue;
                    var round = RoundOf(part);
                    var choices = slot.Where(c => RoundOf(c) == round).Select(c => c.FormKey).OrderBy(f => f.ToString()).ToList();
                    if (choices.Count < 2)
                        continue;
                    var key = string.Join(",", choices);
                    plan.Collections.TryAdd(key, (part.AttachPoint.FormKey, choices));
                    plan.Swaps.Add(new Swap(t, i, key));
                }
            }
            if (plan.Swaps.Count == 0)
            {
                report.Add($"RANDOM none        {gun.FormKey.ModKey} {gun.EditorID}: no slot with two parts on the same round");
                continue;
            }
            plans.Add(plan);
            report.Add($"RANDOM {plan.Collections.Count,2} slots {plan.Swaps.Count,3} includes  {gun.FormKey.ModKey} {gun.EditorID}: "
                       + string.Join(", ", plan.Collections.Values.Select(c => $"{ApName(c.AttachPoint)} x{c.Choices.Count}")));
        }

        // 2. chunks by gun plugin in load order: masters (all the gun records and their parts name) under the limit,
        // new records under the light plugin range
        var order = mods.Select((m, i) => (m.ModKey, i)).ToDictionary(x => x.ModKey, x => x.i);
        var outputs = new List<Fallout4Mod>();
        var chunkMasters = new HashSet<ModKey>();
        var chunkRecords = 0;
        foreach (var byPlugin in plans.GroupBy(p => p.Gun.FormKey.ModKey).OrderBy(g => order[g.Key]))
        {
            var masters = byPlugin.SelectMany(p => p.Gun.EnumerateFormLinks().Select(l => l.FormKey.ModKey)
                    .Concat(p.Collections.Values.SelectMany(c => c.Choices.Select(f => f.ModKey).Append(c.AttachPoint.ModKey))))
                .Append(byPlugin.Key).Where(k => !k.IsNull).ToHashSet();
            var records = byPlugin.Sum(p => p.Collections.Count + 1);
            if (outputs.Count == 0 || chunkMasters.Union(masters).Count() > MasterLimit || chunkRecords + records > MaxNewRecords)
            {
                var next = new Fallout4Mod(ModKey.FromFileName($"{stem}_Random{outputs.Count + 1}.esp"), Fallout4Release.Fallout4) { IsSmallMaster = true };
                next.ModHeader.Author = "plugin_tools distribute-weapons";
                outputs.Add(next);
                chunkMasters = new HashSet<ModKey>();
                chunkRecords = 0;
            }
            chunkMasters.UnionWith(masters);
            chunkRecords += records;
            var output = outputs[^1];

            // 3. records: the collections first, so the template includes can name their form keys
            foreach (var plan in byPlugin)
            {
                var placed = new Dictionary<string, FormKey>();
                var n = 0;
                foreach (var (key, (attachPoint, choices)) in plan.Collections)
                {
                    // The Mod Collection record flag (0x80) is what makes the engine keep the part it picked when the
                    // gun is loaded from a save. Without it a spawned gun looks right, but every load drops the picked
                    // part and everything attached to it, leaving an invisible gun with the base name. Written raw:
                    // Mutagen 0.53.1's MajorFlag.ModCollection is 0x40, while the Creation Kit's collections (vanilla
                    // randomizer, weapon mods' own modcol records) carry 0x80.
                    var collection = new WeaponModification(output.GetNextFormKey(), Fallout4Release.Fallout4)
                    {
                        MajorRecordFlagsRaw = ModCollectionFlag,
                        EditorID = $"ITC_RandomParts_{Regex.Replace(plan.Gun.EditorID ?? plan.Gun.FormKey.ID.ToString("X6"), "[^A-Za-z0-9_]", "")}_{++n}",
                        AttachPoint = attachPoint.ToLink<IKeywordGetter>(),
                        Includes = choices.Select(c => new ObjectModInclude
                        {
                            Mod = c.ToLink<IAObjectModificationGetter>(), MinimumLevel = 0, Optional = false, DoNotUseAll = true,
                        }).ToExtendedList(),
                    };
                    output.ObjectModifications.Add(collection);
                    placed[key] = collection.FormKey;
                }
                var weapon = output.Weapons.GetOrAddAsOverride(plan.Gun);
                foreach (var swap in plan.Swaps)
                {
                    var include = weapon.ObjectTemplates![swap.Template].Includes[swap.Include];
                    include.Mod = placed[swap.Key].ToLink<IAObjectModificationGetter>();
                    include.DontUseAll = true;
                }
            }
        }
        return outputs;
    }
}
