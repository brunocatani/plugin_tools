using System.Text.Json;
using System.Text.RegularExpressions;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>Which faction group may carry which kind of mod item (the --factions file of faction-gear).</summary>
public sealed class FactionGearRules
{
    public sealed class Brand
    {
        public string Name { get; set; } = "";
        public string Match { get; set; } = "";
    }

    public sealed class Group
    {
        public string Name { get; set; } = "";
        public string Match { get; set; } = "";
        public string Brand { get; set; } = "";
        // "branded" (items of its brand) and item kinds (military, civilian, scavenged, energy)
        public List<string> Allow { get; set; } = new();
    }

    public List<Brand> Brands { get; set; } = new();
    // weapon anchor -> kind of the guns that join it
    public Dictionary<string, string> WeaponKinds { get; set; } = new();
    public string ArmorMilitary { get; set; } = "";
    public string ArmorScavenged { get; set; } = "";
    // in priority order: an NPC belongs to the first group one of its factions matches
    public List<Group> Groups { get; set; } = new();
    public List<string> OtherAllow { get; set; } = new();

    public static FactionGearRules Load(string path) =>
        JsonSerializer.Deserialize<FactionGearRules>(File.ReadAllText(path), DistributionRules.Json)!;
}

/// <summary>
/// Gives each distributed item a tag (its faction brand, else its kind) and each NPC-reached leveled list or outfit the
/// tags it may hand out: the tags every faction group reaching it allows. Groups come from the NPCs' factions, traced
/// through templates by <see cref="NpcReach"/>; a container counts the NPCs of each group whose paired variants reach it
/// (factions and gear from the same actor or template entry), or of every variant when none is paired. A container
/// several groups share takes the group most of its NPCs belong to: the vanilla templates and outfits are made for one
/// faction and borrowed by a few others (a gunner kit on a caravan guard), and those few follow the kit. A tie keeps
/// only what the tied groups all allow.
/// </summary>
public sealed class FactionGear
{
    public const string Other = "other";
    private readonly FactionGearRules rules;
    private readonly List<(string Name, Regex Match)> brands;
    private readonly List<(FactionGearRules.Group Group, Regex Match)> groups;
    private readonly Regex military, scavenged;
    // container -> group -> the NPCs of that group reaching it
    private readonly Dictionary<FormKey, Dictionary<string, HashSet<FormKey>>> pairedGroups = new(), allGroups = new();
    private readonly Dictionary<string, HashSet<string>> groupTags = new();

    public FactionGearRules Rules => rules;

    public FactionGear(FactionGearRules rules, ILinkCache cache, IEnumerable<INpcGetter> npcs)
    {
        this.rules = rules;
        brands = rules.Brands.Select(b => (b.Name, new Regex(b.Match))).ToList();
        groups = rules.Groups.Select(g => (g, new Regex(g.Match))).ToList();
        military = new Regex(rules.ArmorMilitary);
        scavenged = new Regex(rules.ArmorScavenged);
        foreach (var (g, _) in groups)
            groupTags[g.Name] = g.Allow.Select(a => a == "branded" ? BrandTag(g.Brand) : a).ToHashSet();
        groupTags[Other] = rules.OtherAllow.ToHashSet();

        var factionGroup = new Dictionary<FormKey, string?>();
        string? GroupOf(FormKey faction)
        {
            if (factionGroup.TryGetValue(faction, out var known))
                return known;
            var edid = cache.TryResolve<IFactionGetter>(faction, out var f) ? f.EditorID ?? "" : "";
            return factionGroup[faction] = groups.FirstOrDefault(g => g.Match.IsMatch(edid)).Group?.Name;
        }
        var order = groups.Select((g, i) => (g.Group.Name, i)).ToDictionary(x => x.Name, x => x.i);
        var reach = new NpcReach(cache);
        foreach (var npc in npcs)
            foreach (var v in reach.Actor(npc.FormKey))
            {
                // the first group in priority order among the variant's factions (an Outcast is also in a Brotherhood faction)
                var group = v.Factions.Select(GroupOf).Where(g => g != null).OrderBy(g => order[g!]).FirstOrDefault() ?? Other;
                foreach (var c in v.Gear.Containers)
                {
                    Note(allGroups, c, group, npc.FormKey);
                    if (v.Paired)
                        Note(pairedGroups, c, group, npc.FormKey);
                }
            }
    }

    private static void Note(Dictionary<FormKey, Dictionary<string, HashSet<FormKey>>> map, FormKey container, string group, FormKey npc)
    {
        if (!map.TryGetValue(container, out var byGroup))
            map[container] = byGroup = new Dictionary<string, HashSet<FormKey>>();
        if (!byGroup.TryGetValue(group, out var set))
            byGroup[group] = set = new HashSet<FormKey>();
        set.Add(npc);
    }

    public static string BrandTag(string brand) => "brand:" + brand;

    /// <summary>The item's brand tag when its name, else its editor ID, else its plugin names a faction; else the kind.</summary>
    public string Tag(string name, string editorId, string plugin, string kind)
    {
        foreach (var text in new[] { name, editorId, plugin })
            foreach (var (brand, match) in brands)
                if (match.IsMatch(text))
                    return BrandTag(brand);
        return kind;
    }

    /// <summary>Armor kind from its name and editor ID.</summary>
    public string ArmorKind(string name, string editorId) =>
        military.IsMatch(name) || military.IsMatch(editorId) ? "military"
        : scavenged.IsMatch(name) || scavenged.IsMatch(editorId) ? "scavenged" : "civilian";

    /// <summary>The groups that reach a container with their NPC counts (empty when no NPC does).</summary>
    public IReadOnlyDictionary<string, int> GroupsOf(FormKey container) =>
        (pairedGroups.TryGetValue(container, out var p) ? p : allGroups.TryGetValue(container, out var a) ? a : new Dictionary<string, HashSet<FormKey>>())
        .ToDictionary(kv => kv.Key, kv => kv.Value.Count);

    /// <summary>The tags a container may hand out: its main group's, or what tied main groups all allow; null when no NPC reaches it.</summary>
    public HashSet<string>? TagsFor(FormKey container)
    {
        var reached = GroupsOf(container);
        if (reached.Count == 0)
            return null;
        var most = reached.Values.Max();
        var main = reached.Where(kv => kv.Value == most).Select(kv => kv.Key).ToList();
        var tags = new HashSet<string>(groupTags[main[0]]);
        foreach (var g in main.Skip(1))
            tags.IntersectWith(groupTags[g]);
        return tags;
    }
}