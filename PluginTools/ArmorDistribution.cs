using System.Text.Json;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// The armor and clothing of every armor mod in one generated distribution (LeveledDistribution). Each piece joins
/// the vanilla list of what it covers, read from its biped slots: armor pieces the piecemeal lists raiders, gunners
/// and armor vendors draw from, full suits the armored-outfit lists, underarmor and clothes the wastelander and
/// clothing lists, headgear and face gear theirs. Power armor, creature parts and accessories (gloves, backpacks,
/// watches) are left to their mods.
/// </summary>
public sealed class ArmorDistribution : IDistributionKind
{
    private static readonly FormKey KwPowerArmor = new(ModKey.FromFileName("Fallout4.esm"), 0x04D8A1);
    private static readonly FormKey HumanRace = new(ModKey.FromFileName("Fallout4.esm"), 0x013746);

    private sealed class ArmorRules
    {
        // a body piece covering the armor slots counts as an armored suit from this armor rating, below it as clothes
        public float SuitArmorRating { get; set; } = 5;
    }

    private readonly ArmorRules rules;

    private ArmorDistribution(string rulesJson) =>
        rules = JsonSerializer.Deserialize<ArmorRules>(rulesJson, DistributionRules.Json)!;

    public static int Run(Mo2Profile mo2, string after, string rulesPath, string outPath, string reportPath)
    {
        var json = File.ReadAllText(rulesPath);
        return LeveledDistribution.Run(mo2, after, JsonSerializer.Deserialize<DistributionRules>(json, DistributionRules.Json)!,
            new ArmorDistribution(json), outPath, reportPath);
    }

    public string Command => "distribute-armor";
    public string Noun => "armor";
    public string PoolPrefix => "ITC_ArmorPool";
    public string WorldPrefix => "ITC_ArmorWorldPool";
    // armor mods' own lists are mostly outfit sets (torso, arms and legs together); each piece joins alone
    public bool ModListsAsUnits => false;

    public IEnumerable<IMajorRecordGetter> Records(IFallout4ModGetter mod) => mod.Armors;

    public IMajorRecordGetter? Resolve(ILinkCache cache, FormKey key) => cache.TryResolve<IArmorGetter>(key, out var a) ? a : null;

    // playable, named, worn by humans
    public bool Distributable(IMajorRecordGetter item)
    {
        var a = (IArmorGetter)item;
        return (a.MajorRecordFlagsRaw & 0x4) == 0 && !string.IsNullOrWhiteSpace(a.Name?.String)
               && (a.Race.IsNull || a.Race.FormKey == HumanRace) && a.BipedBodyTemplate != null;
    }

    public void Prepare(ILinkCache cache)
    {
    }

    // armor rating plus every resistance (energy, radiation)
    private static float Protection(IArmorGetter a) => a.ArmorRating + (a.Resistances?.Sum(r => (float)r.Value) ?? 0);

    public float Rank(IMajorRecordGetter item) => Protection((IArmorGetter)item);

    // Unprotective pieces (clothes, hats) from level 1; the rest by rank like the vanilla piecemeal lists: the weaker
    // half from 1, the next 30% from 9, the strongest 20% from 17.
    public short Level(double rank, IMajorRecordGetter item) =>
        Protection((IArmorGetter)item) <= 0 || rank < 0.5 ? (short)1 : rank < 0.8 ? (short)9 : (short)17;

    public string PoolName(string anchor) => anchor;

    public string Describe(IMajorRecordGetter item)
    {
        var a = (IArmorGetter)item;
        return $"\"{a.Name?.String}\" armor {a.ArmorRating}, protection {Protection(a)}, slots {a.BipedBodyTemplate?.FirstPersonFlags}";
    }

    public List<Fallout4Mod> Extra(List<IMajorRecordGetter> distributed, ILinkCache<IFallout4Mod, IFallout4ModGetter> cache,
        List<IFallout4ModDisposableGetter> mods, ILoadOrderGetter<IModListingGetter<IFallout4ModGetter>> loadOrder, string stem, List<string> report) => new();

    public string Classify(DistributionUnit unit)
    {
        var a = (IArmorGetter)unit.Item;
        if ((a.Keywords ?? []).Any(k => k.FormKey == KwPowerArmor))
            return "skip: power armor";
        var slots = a.BipedBodyTemplate!.FirstPersonFlags;
        bool Has(BipedObjectFlag f) => slots.HasFlag(f);
        var armorSlots = Has(BipedObjectFlag.TorsoArmor) || Has(BipedObjectFlag.LeftArmArmor) || Has(BipedObjectFlag.RightArmArmor)
                         || Has(BipedObjectFlag.LeftLegArmor) || Has(BipedObjectFlag.RightLegArmor);
        if (Has(BipedObjectFlag.Body))
        {
            // a body piece over the armor slots is worn alone; one under them takes armor pieces on top
            if (armorSlots)
                return a.ArmorRating >= rules.SuitArmorRating ? "Armor_Suit" : "Armor_Clothes";
            return Protection(a) > 0 ? "Armor_Underarmor" : "Armor_Clothes";
        }
        if (Has(BipedObjectFlag.TorsoArmor))
            return "Armor_Torso";
        if (Has(BipedObjectFlag.LeftArmArmor))
            return Has(BipedObjectFlag.RightArmArmor) ? "skip: covers both arms" : "Armor_ArmLeft";
        if (Has(BipedObjectFlag.RightArmArmor))
            return "Armor_ArmRight";
        if (Has(BipedObjectFlag.LeftLegArmor))
            return Has(BipedObjectFlag.RightLegArmor) ? "skip: covers both legs" : "Armor_LegLeft";
        if (Has(BipedObjectFlag.RightLegArmor))
            return "Armor_LegRight";
        if (Has(BipedObjectFlag.HairTop) || Has(BipedObjectFlag.HairLong) || Has(BipedObjectFlag.Headband))
            return "Armor_Helmet";
        if (Has(BipedObjectFlag.Eyes) || Has(BipedObjectFlag.Mouth) || Has(BipedObjectFlag.Beard))
            return "Armor_Facegear";
        return $"skip: accessory ({slots})";
    }
}
