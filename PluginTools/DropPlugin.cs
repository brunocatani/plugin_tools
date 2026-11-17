using System.Text.Json;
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
/// Writes listed records as they would be without one plugin, so an area can belong to one of two mods that
/// both rework it. For each entry ({"form": "123ABC:Fallout4.esm", "drop": "Some Mod.esp"}):
///
/// - a record the dropped plugin defines is disabled the way the Creation Kit community does it (initially
///   disabled, enable parent the player, moved below the world);
/// - a record the dropped plugin overrides, and that it currently wins, gets the version of the latest other
///   plugin that has it (another mod's edit, else the base game's);
/// - a record some later plugin wins is left out, since that plugin already decides it.
///
/// The cells and worldspaces holding the records are copied from their winning versions first, so the patch
/// changes nothing about them.
/// </summary>
public static class DropPlugin
{
    private static readonly FormKey PlayerRef = FormKey.Factory("000014:Fallout4.esm");
    private const float BelowWorld = -30000f;

    private sealed record Entry(string Form, string Drop);

    public static int Run(Mo2Profile mo2, string entriesPath, string outPath)
    {
        var outName = Path.GetFileName(outPath);
        var names = mo2.LoadOrder.Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }
        var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(entriesPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];

        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools drop-plugin";

            var tally = new Dictionary<string, int> { ["disabled"] = 0, ["restored"] = 0, ["skipped"] = 0 };
            var problems = new List<string>();
            foreach (var entry in entries)
            {
                var key = FormKey.Factory(entry.Form);
                var drop = ModKey.FromFileName(entry.Drop);
                // placed references only: resolving by type reads just that type from each plugin
                var result = Apply<IPlacedObject, IPlacedObjectGetter>(cache, patch, key, drop)
                             ?? Apply<IPlacedNpc, IPlacedNpcGetter>(cache, patch, key, drop);
                if (result == null)
                    problems.Add($"{key}: no placed object or actor with this id");
                else if (result.StartsWith("problem: "))
                    problems.Add($"{key}: {result[9..]}");
                else
                    tally[result]++;
            }
            int disabled = tally["disabled"], restored = tally["restored"], skipped = tally["skipped"];
            foreach (var p in problems)
                Console.WriteLine("  " + p);
            if (disabled + restored == 0)
            {
                Console.WriteLine("nothing to write");
                return problems.Count > 0 ? 3 : 0;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            patch.WriteToBinary(outPath, new BinaryWriteParameters
            {
                MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)),
            });
            var counts = patch.EnumerateMajorRecords().GroupBy(r => r.GetType().Name).Select(g => $"{g.Key} {g.Count()}");
            Console.WriteLine($"written {outPath}: {disabled} disabled, {restored} restored, {skipped} decided by a later plugin; " +
                              $"{string.Join(", ", counts)}; {PluginHeader.Masters(outPath).Count} masters");
            return problems.Count > 0 ? 3 : 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }

    /// <summary>"disabled", "restored", "skipped", "problem: ..." or null when no record of this type has the id.</summary>
    private static string? Apply<TMajor, TGetter>(ILinkCache<IFallout4Mod, IFallout4ModGetter> cache, Fallout4Mod patch, FormKey key, ModKey drop)
        where TMajor : class, IMajorRecord, TGetter
        where TGetter : class, IMajorRecordGetter
    {
        var contexts = cache.ResolveAllContexts<TMajor, TGetter>(key).ToList(); // newest first
        if (contexts.Count == 0)
            return null;
        var winner = contexts[0];
        if (key.ModKey == drop)
        {
            AddParents(cache, winner, patch);
            Disable(winner.GetOrAddAsOverride(patch));
            return "disabled";
        }
        if (winner.ModKey != drop)
            return "skipped";
        var previous = contexts.FirstOrDefault(c => c.ModKey != drop);
        if (previous == null)
            return $"problem: no version without {drop}";
        AddParents(cache, previous, patch);
        previous.GetOrAddAsOverride(patch);
        return "restored";
    }

    /// <summary>Copies the record's worldspace and cell from their winning versions before the record itself, so
    /// the record's own context (possibly an older version) does not bring older parents along.</summary>
    internal static void AddParents(ILinkCache<IFallout4Mod, IFallout4ModGetter> cache, IModContext ctx, Fallout4Mod patch)
    {
        var parents = new List<FormKey>();
        for (var p = ctx.Parent; p != null; p = p.Parent)
            if (p.Record is ICellGetter or IWorldspaceGetter)
                parents.Add(((IMajorRecordGetter)p.Record).FormKey);
        parents.Reverse(); // worldspace first, then cell
        foreach (var key in parents)
        {
            if (cache.TryResolveContext<IWorldspace, IWorldspaceGetter>(key, out var ws))
                ws.GetOrAddAsOverride(patch);
            else if (cache.TryResolveContext<ICell, ICellGetter>(key, out var cell))
                cell.GetOrAddAsOverride(patch);
        }
    }

    private static void Disable(IMajorRecord record)
    {
        var parent = new EnableParent { Reference = new FormLink<IPlacedGetter>(PlayerRef), Flags = 0 };
        switch (record)
        {
            case IPlacedObject o:
                o.EnableParent = parent;
                o.Position = o.Position with { Z = BelowWorld };
                break;
            case IPlacedNpc n:
                n.EnableParent = parent;
                n.Position = n.Position with { Z = BelowWorld };
                break;
        }
        record.MajorRecordFlagsRaw |= 0x800; // initially disabled
    }
}
