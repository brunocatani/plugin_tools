using PluginTools;

const string Usage = """
    plugin_tools compact <plugin> [--mo2 <instance folder> [--profile <name> ...]] [--check] [--map <file>]
        Renumbers the plugin's new records into the light range, sets the ESL flag and fixes every
        plugin in the MO2 profile's enabled mods that has it as a master. Works in place.
        --profile may be given several times: dependents are then fixed in the enabled mods of every
        named profile (profiles sharing mod folders, where each loads this same plugin file).
        --check reports what would change and what blocks it, without writing.
        --map writes the old and new local IDs of each renumbered record, one pair per line.

    plugin_tools remap-dependent <plugin> --map <master>=<map file> [--map <master>=<map file> ...]
        Applies earlier compactions to one plugin restored from its source: links to each named master's
        old IDs get the new IDs from that master's compact --map file. Writes only when an old ID is left.

    plugin_tools merge-leveled --mo2 <instance folder> [--profile <name>] --before <plugin> --out <file.esp> [--trace <EditorID>]
        Merges every leveled item and NPC list edited by two or more active plugins that load before
        <plugin> into one ESL-flagged patch. Place the patch directly before <plugin>.
        --trace prints every plugin's version of one list and the merged result.

    plugin_tools merge-records --mo2 <instance folder> [--profile <name>] --before <plugin> --out <file.esp> --types <SIG,SIG,...>
        Merges records of the given types (for example SNDR,MUSC,EXPL) edited by two or more active
        plugins that load before <plugin> into one ESL-flagged patch, field by field. Lists of form
        links merge their additions and removals. Place the patch directly before <plugin>.

    plugin_tools extract-records <plugin> [<plugin> ...] --types <SIG,...> --out <file.esp> [--mo2 <instance folder> [--profile <name>]]
        Copies the plugins' overrides of the given types (RACE, OMOD, KYWD, IDLE) into one new ESL-flagged
        plugin and nothing else; a later plugin wins a record several override. Fails when a plugin
        defines records of those types itself or has none. With --mo2, masters follow its load order.

    plugin_tools disaster --mo2 <instance folder> [--profile <name>] --before <plugin> --out <file.esp>
        Ties interiors to the weather region of the exterior they are entered from and splits those
        weathers' sounds into exterior and quieter interior versions (a port of the DISASTER xEdit
        script). Place the patch directly before <plugin>.

    plugin_tools strip-properties --mo2 <instance folder> [--profile <name>] --plugin <plugin> --properties <Name,...> --out <file.esp>
        Overrides every quest of <plugin> whose scripts have one of the named properties, from the
        quest's winning version, without those properties. Place the patch after the plugin and every
        plugin that overrides those quests.

    plugin_tools quiet-prompts --mo2 <instance folder> [--profile <name>] --spec <spec.json> --out <file.esp>
        Silences mods' setup prompts: the spec's quests are turned off ("off"), lose named scripts ("strip") or
        start with the game at a stage ("start"); its messages become corner notifications ("notify"). Entries
        of plugins the profile does not enable are skipped. Place the patch after every plugin that edits them.

    plugin_tools distribute-weapons --mo2 <instance folder> [--profile <name>] --after <plugin> --rules <rules.json> --out <file.esp> --report <file.txt>
        Replaces every weapon mod's own distribution: mod guns join pools anchored to the vanilla gun lists
        they resemble, Damn Apocalypse's broken guns are removed, mod guns other plugins put into base game
        lists are taken out and the mods' injector quests are turned off. Place the patch after <plugin>.

    plugin_tools distribute-armor --mo2 <instance folder> [--profile <name>] --after <plugin> --rules <rules.json> --out <file.esp> --report <file.txt>
        The same for armor and clothing: each piece joins the vanilla lists of what it covers (piecemeal
        torso, arms, legs, helmets, suits, underarmor, clothes, face gear). Place the patch after <plugin>.

    plugin_tools faction-gear --mo2 <instance folder> [--profile <name>] --before <plugin> --factions <factions.json> --weapon-rules <rules.json> --out <file.esp> --report <file.txt>
        After the distributions: every NPC inventory and outfit keeps only the generated lists' mod items its factions
        may carry (copies of its lists down to them); vendors and loot keep every item. Extra outputs <out>_2.esp ...
        when masters or records run out. Place the outputs directly before <plugin>.

    plugin_tools drop-plugin --mo2 <instance folder> [--profile <name>] --entries <entries.json> --out <file.esp>
        Writes the listed records as they would be without the plugin each entry names: records it adds
        are disabled, records it overrides and wins get the latest other version. Gives an area to one of
        two mods that both rework it. Place the patch after both.

    plugin_tools swap-weapons --mo2 <instance folder> [--profile <name>] --map <map.json> --patches <Flying BRICKS Patches folder>[,<add-on folder>...] --out <file.esp> --report <file.txt>
        Puts modded weapons in place of others in the winning leveled item lists, NPC inventories, outfits,
        containers and placed objects. Map entries: {"from", "to", "scope": "all" | "f34" | "replace", "parts",
        "keepName", "keepAmmo"}; "replace" turns the record itself into the replacement with those parts. Place the patch
        after every plugin that edits those records.

    plugin_tools vendor-mods --mo2 <instance folder> [--profile <name>] --out <file.esp> --report <file.txt>
        Gun vendors stock a few weapon mods that change at every restock: a mirror of each vendor's gun lists gives
        3 random mods of each gun it rolls. Lists in <stem>_ListsN.esp, mirrors in <stem>_RootsN.esp, containers in --out.

    plugin_tools weapon-variants --mo2 <instance folder> [--profile <name>] --spec <variants.json> --out <file.esp>
        New guns built from an existing gun and a set of its parts (a weapon mod's part kits): each spec entry is
        {"base", "editorId", "name", "parts": [part or kit IDs], "caliber"}; the base plugin's default template gets
        those parts at their attach points. Writes the Flying BRICKS patch file for them next to the plugin.

    plugin_tools npc-ammo --mo2 <instance folder> [--profile <name>] --patches <Flying BRICKS Patches folder> --out <file.esp> --report <file.txt>
        Every playable gun whose NPC ammo list cannot give its round gets one that can; guns with a Flying BRICKS
        [[weapon]] row are left to Flying BRICKS.

    plugin_tools mutant-anims --mo2 <instance folder> [--profile <name>] --swap <weapon swap plugin> --out <file.esp> --report <file.txt>
        Every gun super mutants can be given but have no animations for gets a block in an additive super mutant race:
        the animations of the weapon the swap plugin replaced, else those for its kind of gun.

    plugin_tools npc-faces --mo2 <instance folder> [--profile <name>] --after <plugin> --faces <plugin,plugin,...> [--outfits <plugin,...>] --out <file.esp> --report <file.txt>
        Every NPC a face plugin overrides keeps its last version from a plugin that is not a face plugin, with the
        appearance (head parts, colors, skin, morphs, tints, weight, height) and added scripts of the last face
        plugin that edits it; --outfits face plugins give the default outfit too. Reads the active plugins up to
        and including --after.

    plugin_tools equip-with --mo2 <instance folder> [--profile <name>] --armor <ID:plugin> --with <ID:plugin> --out <file.esp>
        The armor's winning record gains the script ITC_EquipWithScript: when the player equips the armor and
        carries none of the --with armor, the player gets one and wears it.

    plugin_tools dump-weapons --mo2 <instance folder> [--profile <name>] --out <file.json>
        Read-only. Writes every weapon the active plugins define (winning version): name, ammo, fire flags,
        animation type, keywords, models and each object template's parts with their models and attach points.

    plugin_tools link-lod <plugin> [<plugin> ...] --lod <folder> [--lod <folder> ...] --out <file.esp>
        Overrides every static whose model has <model>_lod.nif under a LOD folder's meshes\ with the Has
        Distant LOD flag and that model on LOD levels 0-2, for object LOD generation. Plugins in load order:
        each static is copied from its last version among them. Load the output after all of them.

    plugin_tools disable-refs <master> --ids <ids.txt> --out <file.esp>
        Overrides the master's placed objects listed by object ID (hex, one per line) as Initially Disabled
        and moved 30000 units down: the safe way to remove references a converted mod deleted.

    plugin_tools npc-gear --mo2 <instance folder> [--profile <name>] --out <file.json> [--trace <list EditorID>]
        Read-only. Every faction with the weapons and armor its NPCs can spawn with (through templates, outfits and
        leveled lists), each item with its plugin and whether a generated ITC list put it there.

    Without --profile, the profile selected in ModOrganizer.ini is used.
    """;

if (args.Length == 0)
{
    Console.WriteLine(Usage);
    return 1;
}

string? Option(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

// --ignore <plugin,plugin,...>: active plugins a command does not read
Mo2Profile? LoadMo2() => Option("--mo2") is { } root
    ? Mo2Profile.Load(root, Option("--profile"), Option("--ignore")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    : null;

// every --profile value, or the selected profile when none is given; empty without --mo2
List<Mo2Profile> LoadMo2Profiles()
{
    if (Option("--mo2") is not { } root)
        return new List<Mo2Profile>();
    var names = args.Select((a, i) => (a, i)).Where(x => x.a == "--profile" && x.i + 1 < args.Length)
        .Select(x => args[x.i + 1]).ToList();
    return names.Count == 0
        ? new List<Mo2Profile> { Mo2Profile.Load(root, null) }
        : names.Select(n => Mo2Profile.Load(root, n)).ToList();
}

switch (args[0])
{
    case "compact" when args.Length >= 2:
        return Compactor.Run(args[1], LoadMo2Profiles(), args.Contains("--check"), Option("--map"));
    case "remap-dependent" when args.Length >= 4 && args.Contains("--map"):
        return Compactor.RemapDependent(args[1], args.Select((a, i) => (a, i)).Where(x => x.a == "--map" && x.i + 1 < args.Length)
            .Select(x => args[x.i + 1].Split('=', 2)).Select(p => (p[0], p[1])).ToList());
    case "merge-leveled" when Option("--mo2") != null && Option("--before") != null && Option("--out") != null:
        LeveledMerge.Trace = Option("--trace");
        return LeveledMerge.Run(LoadMo2()!, Option("--before")!, Option("--out")!);
    case "merge-records" when Option("--mo2") != null && Option("--before") != null && Option("--out") != null && Option("--types") != null:
        return RecordMerge.Run(LoadMo2()!, Option("--before")!, Option("--out")!,
            Option("--types")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    case "extract-records" when args.Length >= 2 && Option("--types") != null && Option("--out") != null:
    {
        // sources: the arguments before the first option
        var sources = args.Skip(1).TakeWhile(a => !a.StartsWith("--")).ToList();
        return RecordExtract.Run(sources, Option("--types")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Option("--out")!, LoadMo2());
    }
    case "disaster" when Option("--mo2") != null && Option("--before") != null && Option("--out") != null:
        return InteriorWeather.Run(LoadMo2()!, Option("--before")!, Option("--out")!);
    case "strip-properties" when Option("--mo2") != null && Option("--plugin") != null && Option("--properties") != null && Option("--out") != null:
        return ScriptProperties.Run(LoadMo2()!, Option("--plugin")!,
            Option("--properties")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), Option("--out")!);
    case "quiet-prompts" when Option("--mo2") != null && Option("--spec") != null && Option("--out") != null:
        return QuietPrompts.Run(LoadMo2()!, Option("--spec")!, Option("--out")!);
    case "distribute-armor" when Option("--mo2") != null && Option("--after") != null && Option("--rules") != null && Option("--out") != null && Option("--report") != null:
        return ArmorDistribution.Run(LoadMo2()!, Option("--after")!, Option("--rules")!, Option("--out")!, Option("--report")!);
    case "distribute-weapons" when Option("--mo2") != null && Option("--after") != null && Option("--rules") != null && Option("--out") != null && Option("--report") != null:
        return WeaponDistribution.Run(LoadMo2()!, Option("--after")!, Option("--rules")!, Option("--out")!, Option("--report")!);
    case "faction-gear" when Option("--mo2") != null && Option("--before") != null && Option("--factions") != null && Option("--weapon-rules") != null && Option("--out") != null && Option("--report") != null:
        return FactionFilter.Run(LoadMo2()!, Option("--before")!, Option("--factions")!, Option("--weapon-rules")!, Option("--out")!, Option("--report")!);
    case "swap-weapons" when Option("--mo2") != null && Option("--map") != null && Option("--patches") != null && Option("--out") != null && Option("--report") != null:
        return WeaponSwap.Run(LoadMo2()!, Option("--map")!, Option("--patches")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), Option("--out")!, Option("--report")!);
    case "vendor-mods" when Option("--mo2") != null && Option("--out") != null && Option("--report") != null:
        return VendorMods.Run(LoadMo2()!, Option("--out")!, Option("--report")!);
    case "npc-gear" when Option("--mo2") != null && Option("--out") != null:
        return NpcGear.Run(LoadMo2()!, Option("--out")!, Option("--trace"));
    case "weapon-variants" when Option("--mo2") != null && Option("--spec") != null && Option("--out") != null:
        return WeaponVariants.Run(LoadMo2()!, Option("--spec")!, Option("--out")!);
    case "npc-ammo" when Option("--mo2") != null && Option("--patches") != null && Option("--out") != null && Option("--report") != null:
        return NpcAmmo.Run(LoadMo2()!, Option("--patches")!, Option("--out")!, Option("--report")!);
    case "mutant-anims" when Option("--mo2") != null && Option("--swap") != null && Option("--out") != null && Option("--report") != null:
        return MutantAnims.Run(LoadMo2()!, Option("--swap")!, Option("--out")!, Option("--report")!);
    case "npc-faces" when Option("--mo2") != null && Option("--after") != null && Option("--faces") != null && Option("--out") != null && Option("--report") != null:
        return NpcFaces.Run(LoadMo2()!, Option("--after")!, Option("--faces")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            (Option("--outfits") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Option("--out")!, Option("--report")!);
    case "equip-with" when Option("--mo2") != null && Option("--armor") != null && Option("--with") != null && Option("--out") != null:
        return EquipWith.Run(LoadMo2()!, Option("--armor")!, Option("--with")!, Option("--out")!);
    case "dump-weapons" when Option("--mo2") != null && Option("--out") != null:
        return WeaponDump.Run(LoadMo2()!, Option("--out")!);
    case "link-lod" when args.Length >= 2 && Option("--lod") != null && Option("--out") != null:
        return LinkLod.Run(args.Skip(1).TakeWhile(a => !a.StartsWith("--")).ToList(),
            args.Select((a, i) => (a, i)).Where(x => x.a == "--lod" && x.i + 1 < args.Length).Select(x => args[x.i + 1]).ToList(),
            Option("--out")!);
    case "disable-refs" when args.Length >= 2 && Option("--ids") != null && Option("--out") != null:
        return DisableRefs.Run(args[1], Option("--ids")!, Option("--out")!);
    case "drop-plugin" when Option("--mo2") != null && Option("--entries") != null && Option("--out") != null:
        return DropPlugin.Run(LoadMo2()!, Option("--entries")!, Option("--out")!);
    default:
        Console.WriteLine(Usage);
        return 1;
}
