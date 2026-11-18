using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;

namespace PluginTools;

/// <summary>
/// Removes placed objects the safe way: each listed reference of the master is overridden as Initially Disabled and
/// moved 30000 units down (what xEdit's "undelete and disable" writes). Deleting a placed reference instead can crash
/// the game when something still points at it. Used for references a converted mod deleted in its source game
/// (Taller DC removes vanilla buildings its towers replace), which Fallout 34's converter does not carry over.
/// The list file holds one object ID (hex, without load-order index) per line.
/// </summary>
public static class DisableRefs
{
    public static int Run(string masterPath, string idsPath, string outPath)
    {
        using var master = Fallout4Mod.CreateFromBinaryOverlay(new ModPath(masterPath), Fallout4Release.Fallout4);
        var wanted = File.ReadAllLines(idsPath).Select(l => l.Trim()).Where(l => l.Length > 0)
            .Select(l => new FormKey(master.ModKey, Convert.ToUInt32(l, 16))).ToHashSet();
        var cache = master.ToImmutableLinkCache();
        var patch = new Fallout4Mod(ModKey.FromFileName(Path.GetFileName(outPath)), Fallout4Release.Fallout4) { IsSmallMaster = true };
        patch.ModHeader.Author = "plugin_tools disable-refs";
        var done = new HashSet<FormKey>();
        foreach (var ctx in master.EnumerateMajorRecordContexts<IPlacedObject, IPlacedObjectGetter>(cache))
        {
            if (!wanted.Contains(ctx.Record.FormKey))
                continue;
            var r = ctx.GetOrAddAsOverride(patch);
            r.MajorRecordFlagsRaw |= (int)PlacedObject.DefaultMajorFlag.InitiallyDisabled;
            r.EnableParent = null;
            r.Position = r.Position with { Z = r.Position.Z - 30000f };
            done.Add(ctx.Record.FormKey);
        }
        foreach (var missing in wanted.Except(done))
            Console.WriteLine($"not a placed object of {master.ModKey.FileName}: {missing.ID:X6}");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        patch.WriteToBinary(outPath, new BinaryWriteParameters
        {
            MastersListOrdering = new MastersListOrderingByLoadOrder(
                master.ModHeader.MasterReferences.Select(m => m.Master).Append(master.ModKey).ToList()),
        });
        Console.WriteLine($"written {outPath}: {done.Count} of {wanted.Count} references disabled");
        return 0;
    }
}
