# AGENTS.md - plugin_tools

Command-line .NET tool for Fallout 4 / Fallout 4 VR plugins: ESL compaction (`compact`), a merged leveled-list patch (`merge-leveled`), a field-level merged patch for other record types (`merge-records`), the interior weather patch (`disaster`) quest overrides without named script properties (`strip-properties`), a generated weapon distribution (`distribute-weapons`) and placed records as they would be without one plugin (`drop-plugin`). User-facing behaviour is in `README.md`.

## Layout

- `PluginTools/Program.cs`: argument handling.
- `PluginTools/Mo2Profile.cs`: reads an MO2 instance (`ModOrganizer.ini`, the profile's `modlist.txt` and `plugins.txt`) and resolves each plugin to the file that wins in MO2's virtual Data folder.
- `PluginTools/Compactor.cs`: compaction. Mutagen's `RemapLinks` rewrites reference fields; `BinaryRenumber.cs` renumbers record headers and parent-ID group labels and reports any old ID left in record data.
- `PluginTools/LeveledMerge.cs`: the leveled-list merge.
- `PluginTools/InteriorWeather.cs`: the DISASTER port (`disaster`). Reads winning cells, door references and regions through Mutagen's link cache; overrides go through mod contexts so exterior cells land in their worldspace.
- `PluginTools/ScriptProperties.cs`: `strip-properties`, quest overrides without named script properties.
- `PluginTools/WeaponDistribution.cs`: `distribute-weapons`, gun pools on the vanilla gun lists and injector-script removal.
- `PluginTools/DropPlugin.cs`: `drop-plugin`. Resolves records by placed type (objects, then actors): resolving by `IMajorRecord` makes Mutagen read every record type of every plugin, and some plugins' navmesh info maps fail to parse.
- `PluginTools/RecordMerge.cs`: the field-level merge. Fields are the record class's public read-write properties, found by reflection; the supported types are a fixed signature table.
- `PluginTools/PluginHeader.cs`, `PluginTools/Ba2Reader.cs`: minimal readers for plugin headers and general BA2 archives.

## Build

`dotnet build PluginTools/PluginTools.csproj -c Release`. Mutagen is pinned to one version in the project file; `nuget.config` keeps restored packages in `.nuget/` (ignored).

## Invariants

- Do not use Mutagen's remove-and-duplicate (`ModCompaction`, `DuplicateIntoAsNewRecord`) to renumber records: it leaves placed references inside cells with their old IDs. Renumbering goes through `BinaryRenumber`.
- Compaction keeps the master list exactly (content and order) and fails closed on anything outside plugin records that can hold form IDs.
- Mutagen rewrites subrecords in its definition order. That is safe for the record types checked so far (race subgraph entries are closed by `SRAF`, so order inside an entry does not matter; quests written by `strip-properties` from Munitions keep every subrecord but VMAD byte for byte and in order); a new record type with order-dependent subrecords must be checked before relying on it.
- Deleted records are written without data, as the Creation Kit does.
- The merged patches never include the plugin given by `--before` or anything after it.
- `disaster` must reproduce the published DISASTER.esp on the base game and DLC (same weather, image space, sound and sound category records); check that after changing it.
- A generated OMOD that is meant as a mod collection carries the record flag `0x80`, written raw: Mutagen's `AObjectModification.MajorFlag.ModCollection` is `0x40`, while Creation Kit collections carry `0x80`. Without the flag a freshly spawned item looks right, but every save load drops the parts picked from the collection and everything attached to them, so a gun comes back invisible with its base name. Check a generated collection's flags against a Creation Kit one, never against Mutagen's enum.
- `merge-records` merges only lists of form links as sets. String lists (sound files) are replacements and stay whole; merging them would leave two plugins' replacement files side by side.
