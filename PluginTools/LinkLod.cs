using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;

namespace PluginTools;

/// <summary>
/// Gives statics their distant LOD: every static of the masters whose model has a converted LOD model beside it
/// (<c>&lt;model&gt;_lod.nif</c> under one of the LOD folders' <c>meshes\</c>) is overridden with the Has Distant LOD
/// flag and that model on the first three LOD levels (LOD4, LOD8, LOD16), which is what Fallout 4's object LOD
/// generation reads. Fallout 3 and New Vegas instead flag such statics Visible When Distant and find
/// <c>_lod.nif</c> by name; Fallout 34's converter keeps neither, so its worlds get no object LOD without this.
/// </summary>
public static class LinkLod
{
    const int LodLevels = 3;

    public static int Run(IReadOnlyList<string> masterPaths, IReadOnlyList<string> lodFolders, string outPath)
    {
        var lodModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in lodFolders)
        {
            var meshes = Path.Combine(folder, "meshes");
            foreach (var f in Directory.EnumerateFiles(meshes, "*_lod.nif", SearchOption.AllDirectories))
                lodModels.Add(Path.GetRelativePath(meshes, f));
        }

        var patch = new Fallout4Mod(ModKey.FromFileName(Path.GetFileName(outPath)), Fallout4Release.Fallout4) { IsSmallMaster = true };
        patch.ModHeader.Author = "plugin_tools link-lod";
        var order = new List<ModKey>();
        foreach (var masterPath in masterPaths)
        {
            using var master = Fallout4Mod.CreateFromBinaryOverlay(new ModPath(masterPath), Fallout4Release.Fallout4);
            order.AddRange(master.ModHeader.MasterReferences.Select(m => m.Master).Where(m => !order.Contains(m)));
            order.Add(master.ModKey);
            int linked = 0, total = 0;
            foreach (var s in master.Statics)
            {
                total++;
                var model = s.Model?.File.Replace('/', '\\');
                if (model == null || !model.EndsWith(".nif", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (model.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase))
                    model = model[7..];
                var lod = model[..^4] + "_lod.nif";
                if (!lodModels.Contains(lod))
                    continue;
                var copy = s.DeepCopy();
                copy.MajorRecordFlagsRaw |= (int)Static.MajorFlag.HasDistantLod;
                copy.DistantLods.Clear();
                copy.DistantLods.AddRange(Enumerable.Range(0, 4).Select(i => new DistantLod { Mesh = i < LodLevels ? lod : "" }));
                patch.Statics.Add(copy);
                linked++;
            }
            Console.WriteLine($"{master.ModKey.FileName}: {linked} of {total} statics linked to an LOD model");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(order) });
        Console.WriteLine($"written {outPath}: {patch.Statics.Count} statics, {lodModels.Count} LOD models available");
        return 0;
    }
}
