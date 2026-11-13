# plugin_tools

Command-line tools for Fallout 4 and Fallout 4 VR plugins, built on [Mutagen](https://github.com/Mutagen-Modding/Mutagen). No xEdit needed.

## Commands

### compact

```text
plugin_tools compact <plugin> [--mo2 <instance folder> [--profile <name>]] [--check]
```

Turns a full plugin into a light (ESL-flagged) one in place:

- renumbers the plugin's new records into the light range: 0x800-0xFFF when they fit (2048 records), otherwise 0x001-0xFFF;
- rewrites every reference to them, inside the plugin and in every plugin of the profile's enabled mods that has it as a master;
- renames loose FaceGen files named after renumbered NPCs;
- sets the ESL flag and re-reads the result to verify it.

The run stops before writing anything when something outside the plugin may hold the old IDs: a compiled script or config file that names the plugin (scripts can call `GetFormFromFile` with a fixed ID), FaceGen packed in a BA2, or a localized plugin. `--check` prints the plan and the blockers without writing.

IDs below 0x800 load in Fallout 4 VR only with Daytripper4's `ExtendedFormRange`. A compacted plugin needs a new game.

Exit codes: 0 done or nothing to do, 2 too many records for a light plugin, 3 blocked, 4 verification failed.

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

Like `merge-leveled`, for records of the listed types: `SNDR`, `SOPM`, `KSSM`, `SNCT`, `ASPC`, `REVB`, `AECH`, `MUSC`, `MUST`, `EXPL`, `IPCT`, `IPDS`, `REGN`. Every record edited by two or more active plugins before `--before` is merged field by field into one ESL-flagged patch:

- each plugin's version is compared with its parent, the latest earlier version from one of its own masters (else the defining plugin's);
- a top-level field the plugin changed is taken from it, and later plugins win where several changed the same field;
- lists of form links (music tracks, keyword-mapped sounds) merge additions and removals, so two plugins that each add tracks both keep them;
- other lists are taken whole: sound-file lists are replacements, and conditions and ordered data depend on their order.

Records whose merge equals the last plugin's version are left out. Rerun it after every change to the plugin list; a previous copy of the patch is ignored as input.

## Build

Requires the .NET 9 SDK.

```text
dotnet build PluginTools/PluginTools.csproj -c Release
```

`nuget.config` restores packages into `.nuget/` inside the repository.
