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
/// Ties interiors to the weather of the exterior they are entered from, generated against the load
/// order. A port of DISASTER ("Dynamic Interior Skies And Sounds Tied to Exterior Regions", xEdit
/// script by DoubleYou, Nexus 102278):
///
/// - every exterior door with a teleport leads into an interior; the exterior cell's weather region
///   (its own regions, else the worldspace's persistent cell, else the parent worldspace's) is a vote
///   for that interior, and the interior gets the most-voted region as its sky and weather region and
///   the Show Sky flag, with its image space's sky scale capped at 1;
/// - interiors that use sky lighting are left alone, because a weather with precipitation would rain
///   inside them;
/// - FXlight regions, wrongly assigned to exterior cells, are removed from them (Diamond City excepted);
/// - every weather of an assigned region has each sound split into an exterior sound (not in
///   interiors) and an interior copy 5 dB quieter, with reverb, in a new Interior Weather sound
///   category, silent in caves, vaults, subways, the Institute and nautical interiors.
/// </summary>
public static class InteriorWeather
{
    private static readonly FormKey ReverbStereoOutput = FormKey.Factory("0D78B8:Fallout4.esm"); // SOMStereo_verb
    private static readonly FormKey MasterSoundCategory = FormKey.Factory("0EB803:Fallout4.esm"); // AudioCategoryMaster
    private static readonly string[] SilentAcousticSpaces = { "IntCave", "IntInstitute", "IntNauticalA", "IntSubway", "IntVault" };
    private const string ExteriorNote = "Exterior Weather Sound";
    private const string InteriorNote = "Interior Weather Sound";
    private const float InteriorAttenuationDb = 5f;
    private const float CellSize = 4096f;

    private sealed class Interior
    {
        public required IModContext<IFallout4Mod, IFallout4ModGetter, ICell, ICellGetter> Context { get; init; }
        public Dictionary<FormKey, int> Votes { get; } = new();
    }

    public static int Run(Mo2Profile mo2, string before, string outPath)
    {
        var outName = Path.GetFileName(outPath);
        var stop = mo2.LoadOrder.ToList().FindIndex(p => p.Equals(before, StringComparison.OrdinalIgnoreCase));
        if (stop < 0)
        {
            Console.WriteLine($"{before} is not an active plugin in {mo2.ProfileDir}");
            return 2;
        }
        var names = mo2.LoadOrder.Take(stop).Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }

        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            Console.WriteLine($"inputs: {mods.Count} plugins, {names[0]} .. {names[^1]}; patch loads before {before}");
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools disaster";
            new Builder(cache, patch).Build(loadOrder);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            patch.WriteToBinary(outPath, new BinaryWriteParameters
            {
                MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)),
            });
            var counts = patch.EnumerateMajorRecords().GroupBy(r => r.GetType().Name).Select(g => $"{g.Key} {g.Count()}");
            Console.WriteLine($"written {outPath}: {string.Join(", ", counts)}; {PluginHeader.Masters(outPath).Count} masters");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }

    private sealed class Builder(ILinkCache<IFallout4Mod, IFallout4ModGetter> cache, Fallout4Mod patch)
    {
        // exterior cells by worldspace and grid, and each worldspace's persistent cell
        private readonly Dictionary<(FormKey World, int X, int Y), ICellGetter> _exterior = new();
        private readonly Dictionary<FormKey, ICellGetter> _persistent = new();
        private readonly HashSet<FormKey> _topCells = new();
        private readonly Dictionary<FormKey, Interior> _interiors = new();
        private readonly HashSet<FormKey> _silentCells = new();
        private readonly Dictionary<FormKey, FormKey> _skyImageSpaces = new();
        private readonly Dictionary<FormKey, ISoundDescriptorGetter?> _splitSounds = new();
        private SoundCategory? _interiorCategory;

        public void Build(ILoadOrderGetter<IModListingGetter<IFallout4ModGetter>> loadOrder)
        {
            // a worldspace's persistent cell is its top cell (it carries a grid like any other cell)
            foreach (var listing in loadOrder.ListedOrder)
                foreach (var ws in listing.Mod?.Worldspaces ?? Enumerable.Empty<IWorldspaceGetter>())
                    if (ws.TopCell != null)
                        _topCells.Add(ws.TopCell.FormKey);

            var fxCells = new List<IModContext<IFallout4Mod, IFallout4ModGetter, ICell, ICellGetter>>();
            foreach (var ctx in loadOrder.PriorityOrder.Cell().WinningContextOverrides(cache))
            {
                var cell = ctx.Record;
                if (cell.Flags.HasFlag(Cell.Flag.IsInteriorCell))
                    continue;
                var world = WorldspaceOf(ctx);
                if (world == null)
                    continue;
                if (_topCells.Contains(cell.FormKey))
                    _persistent[world.Value] = cell;
                else if (cell.Grid != null)
                    _exterior[(world.Value, cell.Grid.Point.X, cell.Grid.Point.Y)] = cell;
                if (!_topCells.Contains(cell.FormKey) && (cell.Regions ?? []).Any(r => EditorId<IRegionGetter>(r.FormKey).Contains("FXlight", StringComparison.OrdinalIgnoreCase)))
                    fxCells.Add(ctx);
            }
            var withRegions = _exterior.Values.Count(c => c.Regions is { Count: > 0 });
            var weatherRegions = _exterior.Values.SelectMany(c => c.Regions ?? []).Select(r => r.FormKey).Distinct()
                .Count(k => cache.TryResolve<IRegionGetter>(k, out var r) && r.Weather != null);
            Console.WriteLine($"exterior cells: {_exterior.Count} ({withRegions} with regions, {weatherRegions} distinct weather regions), worldspaces: {_persistent.Count}");

            var fxRemoved = 0;
            foreach (var ctx in fxCells)
            {
                if (EditorId<IWorldspaceGetter>(WorldspaceOf(ctx)!.Value).Contains("DiamondCityFX", StringComparison.OrdinalIgnoreCase))
                    continue;
                var cell = ctx.GetOrAddAsOverride(patch);
                fxRemoved += cell.Regions!.RemoveAll(r => EditorId<IRegionGetter>(r.FormKey).Contains("FXlight", StringComparison.OrdinalIgnoreCase));
            }
            Console.WriteLine($"FXlight regions removed from exterior cells: {fxRemoved}");

            CollectDoors(loadOrder);
            var regions = AssignInteriors();
            SplitWeatherSounds(regions);
        }

        /// <summary>Votes every interior entered from an exterior door for the door's exterior weather region.</summary>
        private void CollectDoors(ILoadOrderGetter<IModListingGetter<IFallout4ModGetter>> loadOrder)
        {
            var doors = 0;
            foreach (var ctx in loadOrder.PriorityOrder.PlacedObject().WinningContextOverrides(cache))
            {
                var door = ctx.Record;
                if (door.TeleportDestination == null || ctx.Parent?.Record is not ICellGetter parentCell || !_topCells.Contains(parentCell.FormKey))
                    continue;
                var world = WorldspaceOf(ctx);
                if (world == null
                    || !cache.TryResolveContext<IPlacedObject, IPlacedObjectGetter>(door.TeleportDestination.Door.FormKey, out var target)
                    || target.Parent?.Record is not ICellGetter targetCell
                    || !cache.TryResolveContext<ICell, ICellGetter>(targetCell.FormKey, out var interiorCtx))
                    continue;
                var interior = interiorCtx.Record;
                if (!interior.Flags.HasFlag(Cell.Flag.IsInteriorCell) || interior.Flags.HasFlag(Cell.Flag.UseSkyLighting))
                    continue;
                doors++;
                var acoustic = EditorId<IAcousticSpaceGetter>(interior.AcousticSpace.FormKeyNullable);
                if (SilentAcousticSpaces.Any(s => acoustic.Contains(s, StringComparison.OrdinalIgnoreCase)))
                    _silentCells.Add(interior.FormKey);

                if (!_interiors.TryGetValue(interior.FormKey, out var entry))
                    _interiors[interior.FormKey] = entry = new Interior { Context = interiorCtx };
                var x = (int)Math.Floor(door.Position.X / CellSize);
                var y = (int)Math.Floor(door.Position.Y / CellSize);
                if (WeatherRegionAt(world.Value, x, y) is { } region)
                    entry.Votes[region] = entry.Votes.GetValueOrDefault(region) + 1;
            }
            Console.WriteLine($"exterior doors into interiors: {doors}, interiors reached: {_interiors.Count}, silent interiors: {_silentCells.Count}");
        }

        /// <summary>Gives each interior its exterior region; returns the regions assigned.</summary>
        private HashSet<FormKey> AssignInteriors()
        {
            var assigned = new HashSet<FormKey>();
            int changed = 0, skyAdded = 0, correct = 0, unknown = 0;
            foreach (var (_, entry) in _interiors)
            {
                var cell = entry.Context.Record;
                var original = cell.SkyAndWeatherFromRegion.FormKeyNullable;
                if (original != null && entry.Votes.ContainsKey(original.Value))
                {
                    correct++;
                    continue;
                }
                if (entry.Votes.Count == 0)
                    unknown++;
                FormKey? region = entry.Votes.Count == 0 ? null : entry.Votes.MaxBy(v => v.Value).Key;
                if (region != null)
                {
                    var edid = EditorId<IRegionGetter>(region);
                    if (edid.Contains("FXlight", StringComparison.OrdinalIgnoreCase) || edid.Contains("FXDiamondSky", StringComparison.OrdinalIgnoreCase))
                        region = null;
                }
                if (original == null && region == null)
                    continue;

                changed++;
                var over = entry.Context.GetOrAddAsOverride(patch);
                over.SkyAndWeatherFromRegion.SetTo(region);
                if (region != null)
                    assigned.Add(region.Value);
                if (over.Flags.HasFlag(Cell.Flag.ShowSky))
                    continue;
                over.Flags |= Cell.Flag.ShowSky;
                skyAdded++;
                if (over.ImageSpace.FormKeyNullable is { } imageSpace)
                    over.ImageSpace.SetTo(SkyImageSpace(imageSpace));
            }
            Console.WriteLine($"interiors given their exterior region: {changed} ({skyAdded} newly showing the sky); regions assigned: {assigned.Count}");
            Console.WriteLine($"interiors left as they are: {correct} already have their exterior region, {unknown} with no exterior weather region found");
            return assigned;
        }

        /// <summary>The image space to use once the sky shows: a copy with sky scale 1 when it is brighter.</summary>
        private FormKey SkyImageSpace(FormKey source)
        {
            if (_skyImageSpaces.TryGetValue(source, out var known))
                return known;
            var result = source;
            if (cache.TryResolve<IImageSpaceGetter>(source, out var imageSpace) && imageSpace.HdrSkyScale > 1f)
            {
                var copy = (ImageSpace)imageSpace.Duplicate(patch.GetNextFormKey());
                copy.EditorID = (imageSpace.EditorID ?? "ImageSpace") + "_Sky";
                copy.HdrSkyScale = 1f;
                patch.ImageSpaces.Add(copy);
                result = copy.FormKey;
            }
            _skyImageSpaces[source] = result;
            return result;
        }

        private void SplitWeatherSounds(HashSet<FormKey> regions)
        {
            var weathers = new HashSet<FormKey>();
            foreach (var key in regions)
                if (cache.TryResolve<IRegionGetter>(key, out var region) && region.Weather != null)
                    foreach (var w in region.Weather.Weathers ?? [])
                        weathers.Add(w.Weather.FormKey);

            int weathersChanged = 0;
            foreach (var key in weathers)
            {
                if (!cache.TryResolveContext<IWeather, IWeatherGetter>(key, out var ctx))
                    continue;
                IWeather? over = null;
                var sounds = ctx.Record.Sounds ?? [];
                for (var i = 0; i < sounds.Count; i++)
                {
                    var replacement = SplitSound(sounds[i].Sound.FormKey);
                    if (replacement == null || replacement.FormKey == sounds[i].Sound.FormKey)
                        continue;
                    over ??= ctx.GetOrAddAsOverride(patch);
                    over.Sounds![i].Sound.SetTo(replacement.FormKey);
                }
                if (over != null)
                    weathersChanged++;
            }
            Console.WriteLine($"weathers of assigned regions: {weathers.Count}, with split sounds: {weathersChanged}; sounds split: {_splitSounds.Values.Count(v => v != null)}");
        }

        /// <summary>
        /// Splits one weather sound into exterior and interior versions. Returns the sound the weather
        /// should play (a new compound sound, or the original compound with interior children added),
        /// or null when the sound is left as it is.
        /// </summary>
        private ISoundDescriptorGetter? SplitSound(FormKey key)
        {
            if (_splitSounds.TryGetValue(key, out var known))
                return known;
            ISoundDescriptorGetter? result = null;
            if (cache.TryResolveContext<ISoundDescriptor, ISoundDescriptorGetter>(key, out var ctx) && !IsSplit(ctx.Record))
            {
                if (ctx.Record.Data is ISoundDescriptorCompoundDataGetter)
                {
                    ISoundDescriptor? compound = null;
                    foreach (var child in ctx.Record.Descriptors ?? [])
                    {
                        if (!cache.TryResolveContext<ISoundDescriptor, ISoundDescriptorGetter>(child.FormKey, out var childCtx) || IsSplit(childCtx.Record))
                            continue;
                        var interior = SplitInto(childCtx);
                        compound ??= ctx.GetOrAddAsOverride(patch);
                        compound.Descriptors!.Add(interior.ToLinkGetter());
                    }
                    result = compound;
                }
                else
                {
                    var interior = SplitInto(ctx);
                    var compound = new SoundDescriptor(patch.GetNextFormKey(), Fallout4Release.Fallout4)
                    {
                        EditorID = (ctx.Record.EditorID ?? "Sound") + "_Compound",
                        Data = new SoundDescriptorCompoundData(),
                        Descriptors = new ExtendedList<IFormLinkGetter<ISoundDescriptorGetter>> { ctx.Record.ToLinkGetter(), interior.ToLinkGetter() },
                    };
                    compound.Category.SetTo(ctx.Record.Category.FormKeyNullable);
                    patch.SoundDescriptors.Add(compound);
                    result = compound;
                }
            }
            _splitSounds[key] = result;
            return result;
        }

        /// <summary>Keeps the sound for exteriors and returns a new, quieter interior copy.</summary>
        private SoundDescriptor SplitInto(IModContext<IFallout4Mod, IFallout4ModGetter, ISoundDescriptor, ISoundDescriptorGetter> ctx)
        {
            var exterior = ctx.GetOrAddAsOverride(patch);
            SetInteriorCondition(exterior, 0f);
            exterior.Notes = ExteriorNote;

            var interior = (SoundDescriptor)ctx.Record.Duplicate(patch.GetNextFormKey());
            interior.EditorID = (ctx.Record.EditorID ?? "Sound") + "_Interior";
            SetInteriorCondition(interior, 1f);
            foreach (var cell in _silentCells)
                interior.Conditions.Add(Condition(Mutagen.Bethesda.Fallout4.Condition.Function.GetInCell, 0f, cell));
            if (interior.Data is SoundDescriptorStandardData data)
                data.StaticAttenuation += InteriorAttenuationDb;
            if (EditorId<ISoundOutputModelGetter>(interior.OutputModel.FormKeyNullable).Equals("SOMStereo", StringComparison.OrdinalIgnoreCase))
                interior.OutputModel.SetTo(ReverbStereoOutput);
            interior.Category.SetTo(InteriorCategory().FormKey);
            interior.Notes = InteriorNote;
            patch.SoundDescriptors.Add(interior);
            return interior;
        }

        private SoundCategory InteriorCategory()
        {
            if (_interiorCategory != null)
                return _interiorCategory;
            _interiorCategory = new SoundCategory(patch.GetNextFormKey(), Fallout4Release.Fallout4)
            {
                EditorID = "AudioCategoryInteriorWeather_XCCM",
                Name = "Interior Weather Sounds",
                Flags = SoundCategory.Flag.ShouldAppearOnMenu | SoundCategory.Flag.MuteWhenSubmerged,
                StaticVolumeMultiplier = 1f,
                DefaultMenuVolume = 0.65f,
                MinFrequencyMultiplier = 1f,
            };
            _interiorCategory.Parent.SetTo(MasterSoundCategory);
            patch.SoundCategories.Add(_interiorCategory);
            return _interiorCategory;
        }

        private static bool IsSplit(ISoundDescriptorGetter sound) =>
            (sound.Notes == ExteriorNote || sound.Notes == InteriorNote)
            && sound.Conditions.Any(c => c.Data is IFunctionConditionDataGetter f && f.Function == Mutagen.Bethesda.Fallout4.Condition.Function.IsInInterior);

        /// <summary>Sets IsInInterior == value, reusing an IsInInterior condition the sound already has.</summary>
        private static void SetInteriorCondition(ISoundDescriptor sound, float value)
        {
            var existing = sound.Conditions.FirstOrDefault(c => c.Data is IFunctionConditionDataGetter f && f.Function == Mutagen.Bethesda.Fallout4.Condition.Function.IsInInterior);
            if (existing != null)
                sound.Conditions.Remove(existing);
            sound.Conditions.Add(Condition(Mutagen.Bethesda.Fallout4.Condition.Function.IsInInterior, value, null));
        }

        private static ConditionFloat Condition(Condition.Function function, float value, FormKey? parameter)
        {
            var data = new FunctionConditionData { Function = function, RunOnType = Mutagen.Bethesda.Fallout4.Condition.RunOnType.Subject };
            if (parameter != null)
                data.ParameterOneRecord.SetTo(parameter.Value);
            return new ConditionFloat { CompareOperator = CompareOperator.EqualTo, ComparisonValue = value, Data = data };
        }

        /// <summary>
        /// Weather region of an exterior cell: from its own regions, else the worldspace's persistent
        /// cell, else the parent worldspace's persistent cell.
        /// </summary>
        private FormKey? WeatherRegionAt(FormKey world, int x, int y)
        {
            if (_exterior.TryGetValue((world, x, y), out var cell) && cell.Regions is { Count: > 0 })
                return WeatherRegionOf(cell);
            if (_persistent.TryGetValue(world, out var top) && top.Regions is { Count: > 0 })
                return WeatherRegionOf(top);
            if (cache.TryResolve<IWorldspaceGetter>(world, out var ws) && ws.Parent?.Worldspace.FormKey is { } parent
                && _persistent.TryGetValue(parent, out var parentTop) && parentTop.Regions is { Count: > 0 })
                return WeatherRegionOf(parentTop);
            return null;
        }

        /// <summary>
        /// The cell's weather region, as DISASTER picks it: among regions with weather data (FXlight
        /// skipped), the highest-priority one without the Override flag, else the highest priority.
        /// </summary>
        private FormKey? WeatherRegionOf(ICellGetter cell)
        {
            FormKey? best = null;
            var bestPriority = 0;
            var haveNonOverride = false;
            foreach (var link in cell.Regions ?? [])
            {
                if (!cache.TryResolve<IRegionGetter>(link.FormKey, out var region) || region.Weather == null
                    || (region.EditorID ?? "").Contains("FXlight", StringComparison.OrdinalIgnoreCase))
                    continue;
                var nonOverride = !region.Weather.Flags.HasFlag(RegionData.RegionDataFlag.Override);
                int priority = region.Weather.Priority;
                if (nonOverride)
                {
                    if (!haveNonOverride || priority > bestPriority)
                        (best, bestPriority) = (region.FormKey, priority);
                    haveNonOverride = true;
                }
                else if (!haveNonOverride && priority > bestPriority)
                    (best, bestPriority) = (region.FormKey, priority);
            }
            return best;
        }

        private string EditorId<T>(FormKey? key) where T : class, IMajorRecordGetter =>
            key != null && cache.TryResolve<T>(key.Value, out var r) ? r.EditorID ?? "" : "";

        private static FormKey? WorldspaceOf(IModContext ctx)
        {
            for (var p = ctx.Parent; p != null; p = p.Parent)
                if (p.Record is IWorldspaceGetter w)
                    return w.FormKey;
            return null;
        }
    }
}
