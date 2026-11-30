# plugin_tools

Command-line tools for Fallout 4 and Fallout 4 VR plugins, built on [Mutagen](https://github.com/Mutagen-Modding/Mutagen). No xEdit needed.

**A personal tool.** The author will not release it on Nexus Mods, so do not expect it there: what is in this repository is all that is provided, with no packaged release and no support, and you use it at your own risk.

## Commands

### compact

```text
plugin_tools compact <plugin> [--mo2 <instance folder> [--profile <name> ...]] [--check] [--map <file>]
```

Turns a full plugin into a light (ESL-flagged) one in place:

- renumbers the plugin's new records into the light range: 0x800-0xFFF when they fit (2048 records), otherwise 0x001-0xFFF;
- rewrites every reference to them, inside the plugin and in every plugin of the profile's enabled mods that has it as a master. With `--profile` given several times (profiles of one instance sharing mod folders), dependents enabled in any of those profiles are rewritten; name only profiles that load this same plugin file;
- renames loose FaceGen files named after renumbered NPCs;
- sets the ESL flag and re-reads the result to verify it.

`--map` writes each renumbered record's old and new local ID (`000F99 000800`, one pair per line) after a verified run, so files that name the plugin's forms by ID elsewhere, such as Flying BRICKS patch files or RobCo Patcher lines, can be rewritten. No file is written when no ID changed.

The run stops before writing anything when something outside the plugin may hold the old IDs: a compiled script or config file that names the plugin (scripts can call `GetFormFromFile` with a fixed ID), FaceGen packed in a BA2, or a localized plugin. `--check` prints the plan and the blockers without writing.

IDs below 0x800 load in Fallout 4 VR only with Daytripper4's `ExtendedFormRange`. A compacted plugin needs a new game.

Exit codes: 0 done or nothing to do, 2 too many records for a light plugin, 3 blocked, 4 verification failed.

### remap-dependent

```text
plugin_tools remap-dependent <plugin> --map <master>=<map file> [--map <master>=<map file> ...]
```

Applies earlier compactions to one plugin that was restored from its source while its masters stay compacted. Every link and record that names one of a master's old IDs gets the new ID from that master's `compact --map` file, with the same rewrite `compact` applies to dependents, so the result is identical to compacting with the plugin in place. A plugin with no old ID left is not written.

### merge-leveled

```text
plugin_tools merge-leveled --mo2 <instance folder> [--profile <name>] --before <plugin> --out <file.esp> [--trace <EditorID>]
```

Reads the profile's active plugins up to `--before` and writes one ESL-flagged patch that merges every leveled item and leveled NPC list edited by two or more of them. Place the patch directly before `--before`, so that plugin and everything after it still win. Rerun it after every change to the plugin list; a previous copy of the patch is ignored as input.

Each plugin's changes are taken relative to its own masters' versions of the list (what its author saw):

- an entry with more copies than in every master version is an addition, added once even when several plugins add it;
- an entry with fewer copies than in any master version is a removal;
- list fields (chance none, max count, flags, global, epic loot chance) take the last change;
- entries are matched by item, level and count, and the newest changed copy keeps its per-entry data.

Lists that would exceed 255 entries are reported and left to the last plugin. `--trace` prints every plugin's version of one list and the merged result.

### merge-records

```text
plugin_tools merge-records --mo2 <instance folder> [--profile <name>] --before <plugin> --out <file.esp> --types <SIG,SIG,...>
```

Like `merge-leveled`, for records of the listed types: `SNDR`, `SOPM`, `KSSM`, `SNCT`, `ASPC`, `REVB`, `AECH`, `MUSC`, `MUST`, `EXPL`, `IPCT`, `IPDS`, `REGN`, `WEAP` (a reanimation mod's animation keyword and a randomizer's object templates both survive), `FURN` (one mod's furniture keywords and markers and another's use conditions both survive). Every record edited by two or more active plugins before `--before` is merged field by field into one ESL-flagged patch:

- each plugin's version is compared with its parent, the latest earlier version from one of its own masters (else the defining plugin's);
- a top-level field the plugin changed is taken from it, and later plugins win where several changed the same field;
- lists of form links (music tracks, keyword-mapped sounds) merge additions and removals, so two plugins that each add tracks both keep them;
- other lists are taken whole: sound-file lists are replacements, and conditions and ordered data depend on their order.

Records whose merge equals the last plugin's version are left out. Rerun it after every change to the plugin list; a previous copy of the patch is ignored as input.

### extract-records

```text
plugin_tools extract-records <plugin> [<plugin> ...] --types <SIG,...> --out <file.esp> [--mo2 <instance folder> [--profile <name>]]
```

Copies the plugins' overrides of the listed types (`RACE`, `OMOD`, `KYWD`, `IDLE`) into one new ESL-flagged plugin and leaves everything else behind, for example the race subgraph data of a Tactical Reload patch without its weapon overrides. A later plugin wins a record several of them override. It fails when a plugin defines records of those types itself (they cannot move to another plugin without new IDs) or has none of them. With `--mo2`, the masters follow that profile's load order.

### disaster

```text
plugin_tools disaster --mo2 <instance folder> [--profile <name>] --before <plugin> --out <file.esp>
```

A port of DISASTER (Dynamic Interior Skies And Sounds Tied to Exterior Regions, an xEdit script by DoubleYou, Nexus 102278), generated against the profile's load order up to `--before`:

- every exterior door with a teleport votes for its interior with the weather region of the exterior cell it stands in (the cell's regions, else the worldspace's persistent cell, else the parent worldspace's); the interior gets the most-voted region as its sky and weather region and the Show Sky flag, with its image space's sky scale capped at 1. Interiors with Use Sky Lighting are skipped, as weather with precipitation would rain inside them;
- FXlight regions are removed from exterior cells (Diamond City excepted);
- each sound of the assigned regions' weathers is split into an exterior sound and an interior copy that is 5 dB quieter, uses reverb, belongs to a new Interior Weather sound category and is silent in caves, vaults, subways, the Institute and nautical interiors.

It needs regions that carry weather lists. Weather overhauls that empty region weather lists (NAC X does) leave most interiors without a region to match, and DISASTER's rule then removes the interiors' own regions. The output reports how many interiors found no exterior weather region; check it before installing the patch. On the base game and DLC it produces the same records as the published DISASTER.esp.

### strip-properties

```text
plugin_tools strip-properties --mo2 <instance folder> [--profile <name>] --plugin <plugin> --properties <Name,...> --out <file.esp>
```

Writes one ESL-flagged patch that overrides every quest of `--plugin` whose scripts have one of the named properties, without those properties. Each quest is copied from its winning version in the profile, so other plugins' changes to it are kept; load the patch after all of them. A script that checks an unset object property skips what it would do with it, so this turns off single targets of an injection script: Munitions' ammo injection quests stop adding to `LLI_Vendor_Ammo_WeaponStore` with `--properties LLI_Vendor_Ammo_WeaponStore`.

### quiet-prompts

```text
plugin_tools quiet-prompts --mo2 <instance folder> [--profile <name>] --spec <spec.json> --out <file.esp>
```

Writes one ESL-flagged patch that silences mods' setup prompts without editing their scripts. The spec is JSON with `quests` and `messages` arrays; each entry names a record by `plugin` and `edid` and gives an `action`:

- quest `off`: the quest no longer starts with the game and loses all its scripts and stage fragments, so a stage another script sets runs nothing;
- quest `strip` with `scripts`: only the named scripts are removed, for a quest that also does work the mod needs;
- quest `start` with `stage`: the quest starts with the game and runs that stage on start;
- message `notify`: a message box without buttons becomes a corner notification.

An entry with a `profiles` array applies only in those MO2 profiles. Records are copied from their winning versions in the profile; load the patch after every plugin that edits them. Entries of plugins the profile does not enable are skipped; an enabled plugin without the named record, a missing stage or script, or a message with buttons stops the command without writing.

### distribute-weapons

```text
plugin_tools distribute-weapons --mo2 <instance folder> [--profile <name>] --after <plugin> --rules <rules.json> --out <file.esp> --report <file.txt>
```

Replaces the distribution of every weapon mod that loads up to `--after` with one generated distribution. A gun is a playable, new weapon record with a round and the Ballistic, Laser or Plasma weapon type keyword. A mod that groups its guns in its own leveled lists joins through those lists, when a list holds nothing but the mod's own guns and own sublists; a list that also holds armor, another mod's records or base game lists would carry them into the pool, so that mod's guns join one by one.

- **Anchors.** Each gun is matched to the vanilla gun list it resembles (`LL_10mm`, `LL_AssaultRifle`, ...) by weapon type keywords, fire mode, bolt action and round. The round comes from the Flying BRICKS patch files when one names the gun, since many records carry a placeholder round.
- **Pools.** Inside each anchor's pool the weaker half of the guns by damage roll from level 1, the next 30% from level 10 and the strongest 20% from level 20. A mod with more than four guns in a pool gets its own sublist, held about sqrt(n) times.
- **Anchor lists.** The anchor holds the pool once per vanilla entry at that entry's level, so mod guns and the vanilla gun are an even pick at every level, wherever the game sends that vanilla gun.
- **Broken guns.** Damn Apocalypse's broken-gun entries are removed from the anchors and from the other lists the rules name.
- **Other mods' list entries.** Base game lists other than the anchors lose the entries that put pooled guns in directly.
- **Injector scripts.** A script on one of those mods' quests or quest aliases is removed when its properties name a pooled gun (or a list or form list holding one) and a base game leveled list. A quest that injects from its stage fragment, and has no aliases or objectives, stops starting with the game, and its fragment loses its properties.
- **World plugins.** A converted game with its own worlds (the rules' `worldPlugins`, such as Fallout 34's masters) keeps its guns in its own worlds: they join no pool, so its gear never reaches the base game's NPCs (`HOME` lines in the report). Each of its lists that holds one of its guns gets an entry at the same level and count for that gun's anchor's world pool (`ITC_WorldPool_<anchor>`). The world pool holds the anchor's own entries and flat lists of every pooled gun, so the base game's guns and every pool reach the converted worlds. It has no weighted sublists: the game walks every path through nested leveled lists while it loads, and the anchor's top pool under a converted game's deeply nested vendor lists made millions of paths, so the load never finished. In the converted worlds every gun of an anchor weighs the same. Its quests keep their scripts.
- **Excluded weapons.** An override of `"exclude"` (by editor ID or by plugin) takes a weapon of any kind, gun, melee or grenade, out of the distribution: it joins no pool, leveled lists lose their entries for it, and an injector script that names it directly is removed like the pooled guns' injectors. Copies added to the world stay: a placed reference of the weapon is never touched, and a mod's list reached from something placed in the world (a placed reference of the list or one rolling its version from it, a placed container or actor, a quest alias that creates or carries it) keeps its entries (`KEEP` in the report). A profile uses it for weapons it does not want while their plugin stays loaded.
- **Random parts.** Every pooled gun spawns with random parts. In each of its object templates, a part whose slot has two or more fitting parts is replaced by a mod collection of them, so the game picks one per slot. The fitting parts are the ones the gun's own templates use in that slot, plus its plugin's craftable parts that target one of the gun's keywords. A part joins only when it fires the same round as the part it replaces, so the gun keeps its round. Legendary parts never join, and cosmetic slots (paint, material, skin, decals) only mix the looks the gun's own templates use, so a named variant keeps its finish.

A plugin holds at most 254 masters, so the pools, the quest overrides and the random-part guns are split into numbered `_Pools`, `_InjectorsOff` and `_Random` plugins next to `--out`. Load them right after `--after`: the pools first, then the quest plugins, then `--out`, then the `_Random` plugins. The rules file names the skipped plugins and editor-ID patterns, the round patterns, the anchors, the lists with broken guns, the Flying BRICKS patch folder and per-gun or per-plugin overrides. The report lists each gun's anchor, level, damage and round, every list changed and every script removed.

Random parts carry the player level from which the engine may pick each one, as the base game's own collections do: a part the base game's collections use keeps the lowest level they give it, any other part takes the median level of the base game's parts whose recipe needs the same perk rank (Gun Nut 2, Science 3, ...), and the gun's stock parts spawn from level 0. Collections of other mods that leave every part at level 0 (Randomized Attachment Packed Vanilla Guns) are overridden with the same levels. The report's `PARTLEVEL` lines give the levels per rank and every collection overridden.

### vendor-mods

```text
plugin_tools vendor-mods --mo2 <instance folder> [--profile <name>] --out <file.esp> --report <file.txt>
```

Gun vendors stock a few weapon mods as loose mod items (the misc item a mod becomes when it is taken off at a bench), new ones at every restock. Every vendor container that stocks guns (its items reach a playable gun through its lists) gets a mirror of its gun lists: the same tree with the same flags, chances, levels and counts, each gun replaced by a list that rolls 3 random mods of that gun (its object templates' parts, through mod collections, and every mod whose target keywords name one of its keywords). A restock rolls the mirror like the guns, so it brings a few mods for each of about as many guns as the vendor stocks at once, modded guns included; the two rolls are separate, so the mods are for the vendor's kind of guns, not always the guns on its shelf. No vendor carries the whole catalogue: tens of thousands of items, whose restock froze the game for 5 to 11 seconds on the bench. Item lists go into `<stem>_Lists1.esp`, `<stem>_Lists2.esp`... split by the plugin that defines each item (up to 230 masters and 2000 records each), mirrors and roots into `<stem>_Roots1.esp`..., the container overrides into `--out`. Legendary mods, mod collections and mods without a named loose mod item are left out. The report lists each container with its kind and size, any specialist the load order lacks and any vendor whose buy/sell list would refuse loose mods. Load the outputs after every plugin that edits those containers.

### npc-ammo

```text
plugin_tools npc-ammo --mo2 <instance folder> [--profile <name>] --patches <Flying BRICKS Patches folder> --out <file.esp> --report <file.txt>
```

An NPC carrying a gun gets ammunition from the gun's NPC ammo list, and authors often keep the list of the gun they copied (the Manwell rifle fires .308 and gave .44). Every playable gun whose NPC ammo list cannot give the round it fires gets one that can: the list most guns firing that round already use, else a copy of its own list with the round in place of its ammunition entries. A gun spawns from any of its object templates, and a vanilla gun's templates fire different rounds (the hunting rifle .308, .50, .38 and .45), so a list that gives any round the record or one of its templates fires is kept; a new list gives the round the default template sets (its receiver), else the record's own. A gun with a Flying BRICKS `[[weapon]]` row is left alone, since Flying BRICKS gives it its caliber's list at load, and a list that gives no ammunition at all stays (the NPC drops none). The output is light; build it after every plugin that overrides guns and load it after them. The report lists each gun, its round, its old list and the new one.

### npc-gear

```text
plugin_tools npc-gear --mo2 <instance folder> [--profile <name>] --out <file.json> [--trace <list EditorID>]
```

Read-only. Every faction with the weapons and armor its NPCs can spawn with in the final load order: an NPC's factions and inventory come from its template actors when its template flags say so, its inventory is its items and default outfit, expanded through outfits and leveled item lists. A leveled NPC list gives each entry's factions and gear separately; an NPC taking its factions from one leveled template and its inventory from another gets every combination, marked unpaired. Each item carries its plugin and whether a list defined by an ITC plugin (a distribution pool) put it there. `<file>.lists.json` gives every leveled list and outfit the factions that reach it; `--trace` prints every NPC reaching one list.

### weapon-variants

```text
plugin_tools weapon-variants --mo2 <instance folder> [--profile <name>] --spec <variants.json> --out <file.esp>
```

New guns built from an existing gun and a set of its parts, for weapon mods that ship part kits for a variant but no weapon record (the G3 R91 expansion's R91 kits). Each spec entry is `{"base": "<ID:plugin>", "editorId", "name", "parts": ["<ID:plugin>", ...], "caliber"}`. The variant copies the base gun's winning record with its own editor ID and name and one object template: the base plugin's own default template (not a later plugin's random parts), with every include whose attach point one of the parts fills replaced by that part; a part for an attach point the template lacks is added. Part collections read as generic object mods, so the attach point is read from either kind. An entry may add its own object mods in `"mods"`, named in `parts` as `"@<editorId>"`: `{"editorId", "copy": "<ID:plugin>", "model": "<mesh path>"}` copies a part with another mesh (a body whose mesh has the connect points the variant's parts need, when an overhaul replaced it with a mesh that lacks them); `{"editorId", "picks": [{"mod": "<ID:plugin>", "level": <n>}, ...]}` makes a part collection on the picks' one attach point (when an overhaul reused some of a kit's records as other parts). The weapon always takes the plugin's first ID, so a weapon swap's target does not move when mods are added. Writes `F4SE\Plugins\Flying_BRICKS\Patches\<out>.toml` next to the plugin: each variant with its `caliber`.

### equip-with

```text
plugin_tools equip-with --mo2 <instance folder> [--profile <name>] --armor <ID:plugin> --with <ID:plugin> --out <file.esp>
```

An armor that puts a second item on the player, the way a start puts its clothes on. The armor's winning record gains the script `ITC_EquipWithScript` (an `OnEquipped` event), with the `--with` armor as its `With` property: when the player equips the armor and carries none of the second, the script gives one and equips it. The compiled script ships with the patch in the mod's `Scripts` folder. The second item stays a normal item on its own slots, so another item on those slots replaces it as usual. The output is light and carries the armor's winning record forward, so it loads after that plugin.

An armor addon cannot do this job: the game draws an armor's addon only on a slot the armor itself claims, and only one addon per slot, so a second model on the Pip-Boy's slot replaces the Pip-Boy's own.

### mutant-anims

```powershell
plugin_tools mutant-anims --mo2 <instance folder> [--profile <name>] --swap <weapon swap plugin> --out <file.esp> --report <file.txt>
```

Super mutants animate a gun only when a block of their race's subgraph data has target keywords that are all on it; anything else leaves them in the unarmed stance. Weapon mods give their guns a keyword of their own with blocks for humans only. Every gun the NPCs of the super mutant races can be given (inventories, leveled lists, templates) that no block covers, in any of its object templates, gets the blocks of an existing group aimed at its own keyword, in one additive race (`SADD` = `SuperMutantRace`): the group of the weapon `--swap` replaced, else the one for its kind (missile launcher, minigun or gatling laser, pistol, shotgun, laser, plasma, bolt or lever action, any other as the assault rifle). Humans and the player are not affected, and a keyword that a covered gun also carries is never used. Load it anywhere after the plugins that define the keywords. The report lists each keyword, its group and its guns.

### npc-faces

```text
plugin_tools npc-faces --mo2 <instance folder> [--profile <name>] --after <plugin> --faces <plugin,plugin,...> [--outfits <plugin,...>] --out <file.esp> --report <file.txt>
```

Face mods override whole NPC records. One made on an older version of its master puts back that version's packages, scripts, outfits and stats, and a later plugin that edits the same NPC drops the face. For every NPC a `--faces` plugin overrides, the patch takes the last version from a plugin that is not a face plugin and gives it the appearance of the last face plugin that edits it: head parts, hair and facial hair colors, head texture, skin, texture lighting, morphs, face morphs, tint layers, body morph regions, morph intensity, weight and height, plus the scripts the face plugin adds (LooksMenu overlay helpers). For the `--outfits` face plugins the default outfit counts as appearance too, where it is part of the look (a body skin that replaces the outfit, a costume); other face plugins' outfits are left to the other mods, since a face mod's outfit is often a stale copy. The face plugins stay active: their archives hold the FaceGen head meshes and tints that match this appearance, so where two face plugins edit one NPC, the later one must also load later. Inputs are the active plugins up to and including `--after`; the output is light and loads after them, before the generated patches that copy winning NPC records. The report lists each NPC with the plugin its appearance and the plugin the rest come from.

### faction-gear

```text
plugin_tools faction-gear --mo2 <instance folder> [--profile <name>] --before <plugin> --factions <factions.json> --weapon-rules <rules.json> --out <file.esp> --report <file.txt>
```

Runs after `distribute-weapons` and `distribute-armor`, whose generated lists hang under the vanilla type lists every faction shares. Every item in a generated list gets a tag: its faction brand when its name, editor ID or plugin matches one of the file's `brands` (name first), else its kind: a gun takes the kind of the anchor whose pools hold it (`weaponKinds`, anchors from the weapon rules), an armor piece is military or scavenged when its name matches `armorMilitary` or `armorScavenged`, else civilian.

An NPC belongs to the first of the file's `groups` (in order) that one of its factions matches by editor ID, else to "other" (`otherAllow`). Every NPC inventory and outfit the NPCs use gets the tags of its main group: the group most of the NPCs using it belong to, counting only NPCs whose factions and gear come from the same actor or template entry. A tie keeps only what the tied groups all allow. Each inventory and outfit then points to copies of its lists down to the generated ones, keeping only items of its tags; vanilla items stay, and lists nothing filters stay shared. Vendors, containers and loot are no NPC inventory, so they keep every item.

The outputs are light plugins: `<out>`, then `<out>_2.esp` and on when masters (230) or records (4000) run out; an earlier run's extra outputs are deleted. Place them directly before `<plugin>`. The report gives the number of items per tag, the inventories and outfits per group and tag set, and every inventory or outfit several groups share with their NPC counts.

### distribute-armor

```text
plugin_tools distribute-armor --mo2 <instance folder> [--profile <name>] --after <plugin> --rules <rules.json> --out <file.esp> --report <file.txt>
```

The same distribution for armor and clothing, with the same pools, chunked plugins, world plugins, stripped base-list entries, injector removal and exclusions as `distribute-weapons`. Each playable piece worn by humans joins its anchor by its biped slots:

- a body piece over the armor slots: `Armor_Suit` from the rules' `suitArmorRating`, else `Armor_Clothes`;
- a body piece under them: `Armor_Underarmor` when it protects, else `Armor_Clothes`;
- an armor slot alone: `Armor_Torso`, `Armor_ArmLeft`, `Armor_ArmRight`, `Armor_LegLeft`, `Armor_LegRight`;
- the head: `Armor_Helmet`; eyes, mouth or beard alone: `Armor_Facegear`.

Power armor and accessories (hands only, backpacks, rings, watches) are skipped. Pieces rank by armor rating plus resistances: unprotective pieces roll from level 1, the rest from 1, 9 or 17 like the vanilla piecemeal lists. A mod's own lists never join as one unit, since they are mostly outfit sets. `extraAnchors` names further vanilla lists that hold the same pool as an anchor's main list (vendor and raider headgear next to the piecemeal helmets).

### drop-plugin

```text
plugin_tools drop-plugin --mo2 <instance folder> [--profile <name>] --entries <entries.json> --out <file.esp>
```

Writes listed placed objects and actors as they would be without one plugin. Used to give an area to one of two mods that both rework it. Each entry names a record and the plugin to drop:

```json
[{"form": "035D09:Fallout4.esm", "drop": "Hunkered Down.esp"}]
```

- A record the dropped plugin adds is disabled: initially disabled, enable parent the player, moved below the world.
- A record the dropped plugin overrides and currently wins gets the version of the latest other plugin that has it, another mod's edit or else the base game's.
- A record a later plugin wins is left out.

The cells and worldspaces holding the records are copied from their winning versions, so the patch changes nothing else. The patch is ESL-flagged; load it after both mods. Rerun it after the load order changes.

### swap-weapons

```text
plugin_tools swap-weapons --mo2 <instance folder> [--profile <name>] --map <map.json> --patches <Flying BRICKS Patches folder>[,<add-on folder>...] --out <file.esp> --report <file.txt>
```

Puts modded weapons in place of others wherever the load order hands them out: the winning leveled item lists, NPC inventories, outfits, containers and placed objects that reference a mapped weapon are overridden with the replacement. Map entries:

```json
[{"from": "103F4A:Fallout34.esm", "to": "00081C:F4NV-N99.esp", "scope": "replace", "parts": ["000842:F4NV-N99.esp"], "keepName": false}]
```

`scope` is `all` (every record), `f34` (only records `Fallout34.esm` or `FalloutNV34.esm` define) or `replace`: the `from` weapon record itself becomes a copy of the replacement's winning version, keeping its form ID and editor ID, so everything that hands it out, scripts included (a quest's `AddItem`, a start gift), gives the replacement, and its references stay as they are. A replacement's `parts` (the replacement gun's own object mods) are fitted to every object template on their attach points, so a silenced or scoped variant stays one; `keepName` keeps the original name for a unique; `keepAmmo` keeps the original round and NPC ammo list, and a template part that sets the round is fitted as a copy without that. The original's projectile comes along when the replacement sets none of its own, and its capacity when the replacement ran on a fusion core. A legendary part gets its attach point on the weapon, and a gun without object templates gets one for its parts. The original's object effect stays when neither the replacement nor its template parts bring one. A part no template offers an attach point for is reported as `UNFIT`. Flying BRICKS rows that address the replacement gun by ID (`[[weapon]]`, `[[damage]]`, `[[default]]`, read from `--patches`) are written again for the copy, in a patch file named after the copy's plugin under `F4SE\Plugins\Flying_BRICKS\Patches` next to `--out`; when Flying BRICKS ships a file of that name, a `[[weapon]]` row's exact ammunition is set on the copy and other rows are reported. A file of that name in one of the other `--patches` folders would be hidden by the written one, so its rows are carried into it, except those of the replaced weapons. An entry whose replacement plugin is not active is skipped and reported. Placed objects get their winning worldspace and cell copied first and go into `_Placed1`, `_Placed2`... plugins next to `--out`, a new one whenever the next copy would pass the master limit. Generated plugins built from the swap must not be read: list them in `--ignore <plugin,...>`, which every `--mo2` command takes. Load them all after every plugin that edits those records. The report lists each swap with its reference count, and swaps nothing references.

### dump-weapons

```text
plugin_tools dump-weapons --mo2 <instance folder> [--profile <name>] --out <file.json>
```

Read-only. Writes one JSON row per weapon each plugin of the profile defines: plugin, form key, editor ID, name, playable, automatic and bolt-action flags, animation type, round, keywords, world and first-person models, and every object template with its parts. A part lists its model, attach point, slots, optional and don't-use-all flags and the parts a collection includes.

## Build

Requires the .NET 9 SDK.

```text
dotnet build PluginTools/PluginTools.csproj -c Release
```

`nuget.config` restores packages into `.nuget/` inside the repository.

## Credits

- **Noggog** and the Mutagen contributors for [Mutagen](https://github.com/Mutagen-Modding/Mutagen), the library every command reads and writes plugins with.
- **DoubleYou** for DISASTER, the xEdit script the `disaster` command ports.

## License

[Personal Mod License](LICENSE). You may reuse its code in your own mods and tools; you may not release it or bundle it into your own mod, mod list or pack without the author's explicit permission.
