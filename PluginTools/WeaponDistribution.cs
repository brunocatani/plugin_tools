using System.Text.Json;
using System.Text.RegularExpressions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// The guns of every weapon mod in one generated distribution (LeveledDistribution): each gun is anchored to the
/// vanilla gun it resembles (LL_10mm, LL_AssaultRifle, ...), and every pooled gun spawns with random parts.
/// </summary>
public sealed class WeaponDistribution : IDistributionKind
{
    private static FormKey Kw(uint id) => new(ModKey.FromFileName("Fallout4.esm"), id);
    private static readonly FormKey KwBallistic = Kw(0x092A86), KwPlasma = Kw(0x092A85), KwLaser = Kw(0x092A84);
    private static readonly FormKey KwPistol = Kw(0x04A0A0), KwRifle = Kw(0x04A0A1), KwAutomatic = Kw(0x04A0A2), KwHeavy = Kw(0x04A0A3);
    private static readonly FormKey KwSniper = Kw(0x1E325D), KwShotgun = Kw(0x226454), KwGauss = Kw(0x226456), KwGamma = Kw(0x225762);
    private static readonly FormKey KwMinigun = Kw(0x22575D), KwGatlingLaser = Kw(0x22575E), KwExplosive = Kw(0x04C922), KwAssaultRifle = Kw(0x226455);
    // weapon types with no vanilla gun list to join: railway rifle, junk jet, syringer, broadsider, flamer, cryolater,
    // fat man, missile launcher, alien blaster, flare gun, laser musket
    private static readonly HashSet<FormKey> SpecialTypes = new uint[] { 0x225764, 0x225763, 0x225765, 0x225766, 0x225760, 0x22575F, 0x22575C, 0x22575B, 0x16968B, 0x225761, 0x226452 }
        .Select(Kw).ToHashSet();

    private sealed class WeaponRules
    {
        public string PistolAmmo { get; set; } = "";
        public string MagnumAmmo { get; set; } = "";
        public string PipeNames { get; set; } = "";
        public string FlyingBricksPatches { get; set; } = "";
    }

    private readonly WeaponRules rules;
    private ILinkCache cache = null!;
    private Dictionary<FormKey, string> fbRounds = new();

    private WeaponDistribution(string rulesJson) =>
        rules = JsonSerializer.Deserialize<WeaponRules>(rulesJson, DistributionRules.Json)!;

    public static int Run(Mo2Profile mo2, string after, string rulesPath, string outPath, string reportPath)
    {
        var json = File.ReadAllText(rulesPath);
        return LeveledDistribution.Run(mo2, after, JsonSerializer.Deserialize<DistributionRules>(json, DistributionRules.Json)!,
            new WeaponDistribution(json), outPath, reportPath);
    }

    public string Command => "distribute-weapons";
    public string Noun => "guns";
    public string PoolPrefix => "ITC_Pool";
    public string WorldPrefix => "ITC_WorldPool";
    public bool ModListsAsUnits => true;

    public IEnumerable<IMajorRecordGetter> Records(IFallout4ModGetter mod) => mod.Weapons;

    public IMajorRecordGetter? Resolve(ILinkCache cache, FormKey key) => cache.TryResolve<IWeaponGetter>(key, out var w) ? w : null;

    // a gun: playable, with a round and the ballistic, laser or plasma weapon type
    public bool Distributable(IMajorRecordGetter item)
    {
        var w = (IWeaponGetter)item;
        if ((w.MajorRecordFlagsRaw & 0x4) != 0 || w.Flags.HasFlag(Weapon.Flag.NotPlayable) || w.Ammo.IsNull)
            return false;
        var kws = w.Keywords?.Select(k => k.FormKey).ToHashSet() ?? new HashSet<FormKey>();
        return kws.Contains(KwBallistic) || kws.Contains(KwLaser) || kws.Contains(KwPlasma);
    }

    // A gun's round is the one Flying BRICKS gives it when a patch file names it: the record's own round is often a
    // placeholder (an SKS on 10mm).
    public void Prepare(ILinkCache linkCache)
    {
        cache = linkCache;
        fbRounds = FlyingBricksRounds(rules.FlyingBricksPatches, cache);
    }

    private string RoundOf(IWeaponGetter g) => fbRounds.TryGetValue(g.FormKey, out var r) ? r
        : cache.TryResolve<IAmmunitionGetter>(g.Ammo.FormKey, out var a) ? $"{a.EditorID} {a.Name?.String}" : "";

    // base damage plus every damage type (energy guns carry most of theirs there)
    private static float TotalDamage(IWeaponGetter gun) => gun.BaseDamage + (gun.DamageTypes?.Sum(d => (float)d.Value) ?? 0);

    public float Rank(IMajorRecordGetter item) => TotalDamage((IWeaponGetter)item);

    // the weaker half from level 1, the next 30% from 10, the strongest 20% from 20
    public short Level(double rank, IMajorRecordGetter item) => rank < 0.5 ? (short)1 : rank < 0.8 ? (short)10 : (short)20;

    public string PoolName(string anchor) => anchor[3..];

    public string Describe(IMajorRecordGetter item)
    {
        var g = (IWeaponGetter)item;
        return $"damage {TotalDamage(g)}, {RoundOf(g).Trim()}{(g.Flags.HasFlag(Weapon.Flag.Automatic) ? ", auto" : "")}";
    }

    public List<Fallout4Mod> Extra(List<IMajorRecordGetter> distributed, ILinkCache<IFallout4Mod, IFallout4ModGetter> linkCache,
        List<IFallout4ModDisposableGetter> mods, ILoadOrderGetter<IModListingGetter<IFallout4ModGetter>> loadOrder, string stem, List<string> report) =>
        RandomAttachments.Build(distributed.Cast<IWeaponGetter>().ToList(), linkCache, mods,
            loadOrder.PriorityOrder.ConstructibleObject().WinningOverrides(), stem, report);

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

    public string Classify(DistributionUnit unit)
    {
        var gun = (IWeaponGetter)unit.Item;
        var ammo = RoundOf(gun);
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
