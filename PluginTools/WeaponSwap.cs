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
/// Puts modded weapons in place of others wherever the load order hands them out: the winning versions of leveled
/// item lists, NPC inventories, outfits, containers and placed objects that reference a mapped weapon are
/// overridden with the replacement. Each map entry ({"from", "to", "scope"}) applies everywhere ("all") or only to
/// records Fallout34.esm or FalloutNV34.esm define ("f34"), for a vanilla gun those plugins use in their own lists.
/// "replace" applies everywhere and also turns the weapon record itself into a copy of the replacement's winning
/// version (keeping its form ID and editor ID), so what scripts hand out by property (a quest's AddItem, a start
/// gift) is the replacement too.
/// Placed objects get their winning worldspace and cell copied first, so the patch changes nothing else about them.
/// </summary>
public static class WeaponSwap
{
    private static readonly HashSet<ModKey> F34 = [ModKey.FromFileName("Fallout34.esm"), ModKey.FromFileName("FalloutNV34.esm")];

    private sealed record Entry(string From, string To, string Scope, string? Note);

    private const int MaxMasters = 250; // the engine's limit is 254; the margin covers masters links of copied records add

    /// <summary>Plugins a placed copy needs as masters: the plugins defining the reference, its winning cell and
    /// worldspace, the replacement weapon, and every form those records link to.</summary>
    private static HashSet<ModKey> MastersOf(ILinkCache<IFallout4Mod, IFallout4ModGetter> cache, IModContext<IFallout4Mod, IFallout4ModGetter, IPlacedObject, IPlacedObjectGetter> ctx, FormKey to)
    {
        var records = new List<IMajorRecordGetter> { ctx.Record };
        for (var p = ctx.Parent; p != null; p = p.Parent)
        {
            if (p.Record is ICellGetter cell && cache.TryResolve<ICellGetter>(cell.FormKey, out var c))
                records.Add(c);
            else if (p.Record is IWorldspaceGetter ws && cache.TryResolve<IWorldspaceGetter>(ws.FormKey, out var w))
                records.Add(w);
        }
        var keys = new HashSet<ModKey> { to.ModKey };
        foreach (var r in records)
        {
            keys.Add(r.FormKey.ModKey);
            foreach (var link in r.EnumerateFormLinks())
                keys.Add(link.FormKey.ModKey);
        }
        keys.Remove(ModKey.Null);
        return keys;
    }

    public static int Run(Mo2Profile mo2, string mapPath, string outPath, string reportPath)
    {
        var outName = Path.GetFileName(outPath);
        var stem = Path.GetFileNameWithoutExtension(outName);
        // its own earlier outputs are no input: their copies already hold the replacements
        bool Own(string p) => p.Equals(outName, StringComparison.OrdinalIgnoreCase)
                              || System.Text.RegularExpressions.Regex.IsMatch(p, $"^{System.Text.RegularExpressions.Regex.Escape(stem)}_Placed\\d+\\.esp$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var names = mo2.LoadOrder.Where(p => !Own(p)).ToList();
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }
        var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(mapPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];

        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var active = mods.Select(m => m.ModKey).ToHashSet();
            var report = new List<string>();

            // a swap whose target plugin is not active would hand out nothing: it is skipped and reported
            var map = new Dictionary<FormKey, (FormKey To, bool F34Only)>();
            foreach (var e in entries)
            {
                var to = FormKey.Factory(e.To);
                if (!active.Contains(to.ModKey))
                {
                    report.Add($"SKIP   {e.Note ?? e.From}: {to.ModKey} is not active");
                    continue;
                }
                map[FormKey.Factory(e.From)] = (to, e.Scope == "f34");
            }

            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools swap-weapons";
            var used = new Dictionary<FormKey, int>();

            // the replacement for one reference in a record, or null when it stays
            FormKey? Swap(IMajorRecordGetter owner, FormKey item)
            {
                if (!map.TryGetValue(item, out var s) || (s.F34Only && !F34.Contains(owner.FormKey.ModKey)))
                    return null;
                used[item] = used.GetValueOrDefault(item) + 1;
                return s.To;
            }

            var tally = new Dictionary<string, int>();
            void Count(string kind) => tally[kind] = tally.GetValueOrDefault(kind) + 1;

            foreach (var list in loadOrder.PriorityOrder.LeveledItem().WinningOverrides())
            {
                if (!(list.Entries ?? []).Any(e => e.Data != null && Swap(list, e.Data.Reference.FormKey) != null))
                    continue;
                var copy = patch.LeveledItems.GetOrAddAsOverride(list);
                foreach (var e in copy.Entries!)
                    if (e.Data != null && Swap(list, e.Data.Reference.FormKey) is { } to)
                        e.Data.Reference.SetTo(to);
                Count("leveled lists");
            }
            foreach (var npc in loadOrder.PriorityOrder.Npc().WinningOverrides())
            {
                if (!(npc.Items ?? []).Any(i => Swap(npc, i.Item.Item.FormKey) != null))
                    continue;
                var copy = patch.Npcs.GetOrAddAsOverride(npc);
                foreach (var i in copy.Items!)
                    if (Swap(npc, i.Item.Item.FormKey) is { } to)
                        i.Item.Item.SetTo(to);
                Count("NPCs");
            }
            foreach (var cont in loadOrder.PriorityOrder.Container().WinningOverrides())
            {
                if (!(cont.Items ?? []).Any(i => Swap(cont, i.Item.Item.FormKey) != null))
                    continue;
                var copy = patch.Containers.GetOrAddAsOverride(cont);
                foreach (var i in copy.Items!)
                    if (Swap(cont, i.Item.Item.FormKey) is { } to)
                        i.Item.Item.SetTo(to);
                Count("containers");
            }
            foreach (var outfit in loadOrder.PriorityOrder.Outfit().WinningOverrides())
            {
                if (!(outfit.Items ?? []).Any(i => Swap(outfit, i.FormKey) != null))
                    continue;
                var copy = patch.Outfits.GetOrAddAsOverride(outfit);
                for (var i = 0; i < copy.Items!.Count; i++)
                    if (Swap(outfit, copy.Items[i].FormKey) is { } to)
                        copy.Items[i] = new FormLink<IOutfitTargetGetter>(to);
                Count("outfits");
            }
            // placed copies sit in cells many plugins edit, and each copied cell brings its masters: they go into
            // _PlacedN plugins, a new one whenever the next copy would take the current one past the master limit
            var placedMods = new List<(Fallout4Mod Mod, HashSet<ModKey> Masters)>();
            foreach (var ctx in loadOrder.PriorityOrder.PlacedObject().WinningContextOverrides(cache))
            {
                if (Swap(ctx.Record, ctx.Record.Base.FormKey) is not { } to)
                    continue;
                var needs = MastersOf(cache, ctx, to);
                var target = placedMods.FirstOrDefault(p => p.Masters.Union(needs).Count() < MaxMasters);
                if (target.Mod == null)
                {
                    target = (new Fallout4Mod(ModKey.FromFileName($"{stem}_Placed{placedMods.Count + 1}.esp"), Fallout4Release.Fallout4)
                        { IsSmallMaster = true }, new HashSet<ModKey>());
                    target.Mod.ModHeader.Author = "plugin_tools swap-weapons";
                    placedMods.Add(target);
                }
                target.Masters.UnionWith(needs);
                DropPlugin.AddParents(cache, ctx, target.Mod);
                ctx.GetOrAddAsOverride(target.Mod).Base.SetTo(to);
                Count("placed objects");
            }

            foreach (var e in entries.Where(e => e.Scope == "replace"))
            {
                var from = FormKey.Factory(e.From);
                if (!map.TryGetValue(from, out var s) || !cache.TryResolve<IWeaponGetter>(from, out var old)
                    || !cache.TryResolve<IWeaponGetter>(s.To, out var with))
                {
                    report.Add($"SKIP   replace {e.Note ?? e.From}: weapon not found");
                    continue;
                }
                var copy = with.Duplicate(from);
                copy.EditorID = old.EditorID;
                patch.Weapons.Set(copy);
                report.Add($"REPLACE {from} {old.EditorID} is now a copy of {s.To} {with.EditorID}");
                Count("weapons replaced");
            }

            foreach (var (from, (to, _)) in map.OrderBy(m => m.Key.ToString()))
                report.Add(used.TryGetValue(from, out var n) ? $"SWAP   {from} -> {to}: {n} references" : $"UNUSED {from} -> {to}: no reference");
            File.WriteAllLines(reportPath, report);
            var summary = string.Join(", ", tally.Select(t => $"{t.Value} {t.Key}"));
            if (tally.Count == 0)
            {
                Console.WriteLine("nothing to write; report " + reportPath);
                return 0;
            }
            var folder = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(folder);
            // the number of _Placed plugins follows the load order, so earlier ones go first
            foreach (var old in Directory.GetFiles(folder, $"{stem}_Placed*.esp"))
                File.Delete(old);
            var written = new List<string>();
            foreach (var mod in placedMods.Select(p => p.Mod).Prepend(patch))
            {
                var path = Path.Combine(folder, mod.ModKey.FileName);
                mod.WriteToBinary(path, new BinaryWriteParameters
                {
                    MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)),
                });
                written.Add($"{mod.ModKey.FileName} ({PluginHeader.Masters(path).Count} masters)");
            }
            Console.WriteLine($"written {string.Join(", ", written)}: {summary}; report {reportPath}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
