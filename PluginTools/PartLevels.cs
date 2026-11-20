using System.Text.RegularExpressions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;

namespace PluginTools;

/// <summary>
/// The player level from which a random weapon part may spawn. The base game's collections gate their parts by level
/// (a scope from 31, a receiver from 18); a part they use keeps the lowest level the base game gives it. Any other part
/// is placed by the perk rank its workbench recipe needs (Gun Nut 2, Science 3, ...): the level is the median level of
/// the base game's parts that need the same rank. A part no recipe makes spawns from level 0.
/// </summary>
internal sealed class PartLevels
{
    private static readonly HashSet<string> BaseMasters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Fallout4.esm", "DLCRobot.esm", "DLCworkshop01.esm", "DLCCoast.esm", "DLCworkshop02.esm", "DLCworkshop03.esm", "DLCNukaWorld.esm",
    };
    // the engine's flag for a mod collection record (see RandomAttachments)
    public const int ModCollectionFlag = 0x80;
    private static readonly Regex RankDigits = new(@"(\d+)$");

    private readonly Dictionary<FormKey, byte> vanilla = new();
    private readonly Dictionary<FormKey, int> rank = new();
    private readonly Dictionary<int, byte> byRank = new();

    public static bool IsBase(ModKey mod) => BaseMasters.Contains(mod.FileName.String);

    public PartLevels(ILinkCache cache, IEnumerable<IFallout4ModGetter> mods, IEnumerable<IConstructibleObjectGetter> recipes, List<string> report)
    {
        foreach (var mod in mods.Where(m => IsBase(m.ModKey)))
            foreach (var col in mod.ObjectModifications.Where(o => o.FormKey.ModKey == mod.ModKey && (o.MajorRecordFlagsRaw & ModCollectionFlag) != 0))
                foreach (var inc in col.Includes)
                    if (!vanilla.TryGetValue(inc.Mod.FormKey, out var l) || inc.MinimumLevel < l)
                        vanilla[inc.Mod.FormKey] = inc.MinimumLevel;

        // the highest perk rank a recipe asks for: a perk's rank is the number its editor ID ends with (GunNut02)
        foreach (var recipe in recipes)
        {
            var made = recipe.CreatedObject.FormKey;
            if (made.IsNull)
                continue;
            var r = 0;
            foreach (var link in recipe.Conditions.SelectMany(c => c.Data.EnumerateFormLinks()))
                if (cache.TryResolve<IPerkGetter>(link.FormKey, out var perk) && RankDigits.Match(perk.EditorID ?? "") is { Success: true } m)
                    r = Math.Max(r, int.Parse(m.Groups[1].Value));
            rank[made] = rank.TryGetValue(made, out var had) ? Math.Max(had, r) : r;
        }

        foreach (var g in vanilla.Where(v => rank.ContainsKey(v.Key)).GroupBy(v => rank[v.Key]).OrderBy(g => g.Key))
        {
            var sorted = g.Select(v => v.Value).OrderBy(v => v).ToList();
            byRank[g.Key] = sorted[sorted.Count / 2];
            report.Add($"PARTLEVEL rank {g.Key}: level {byRank[g.Key]} (median of {sorted.Count} base game parts)");
        }
    }

    public byte Of(FormKey part)
    {
        if (vanilla.TryGetValue(part, out var v))
            return v;
        if (!rank.TryGetValue(part, out var r))
            return 0;
        // a rank the base game never asks for takes the nearest lower one it does
        for (var k = r; k >= 0; k--)
            if (byRank.TryGetValue(k, out var l))
                return l;
        return 0;
    }

    /// <summary>
    /// Each choice's level. The gun's stock parts (its default template's) spawn from level 0, as the mod authored the
    /// gun; without one among the choices the lowest is set to 0, so a gun always finds a part for the slot.
    /// </summary>
    public List<byte> For(IReadOnlyList<FormKey> choices, IReadOnlySet<FormKey> stock)
    {
        var levels = choices.Select(c => stock.Contains(c) ? (byte)0 : Of(c)).ToList();
        if (levels.Count > 0 && !levels.Contains(0))
            levels[levels.IndexOf(levels.Min())] = 0;
        return levels;
    }
}
