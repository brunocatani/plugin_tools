using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// Copies plugins' overrides of the chosen record types into one new ESL-flagged plugin, leaving everything else
/// behind. Used to keep the part of a patch that cannot be expressed another way (race subgraph data of a Tactical
/// Reload patch) without the records it also overrides (weapons, whose keyword RobCo Patcher adds). When several
/// sources override the same record, the later source wins. Records a source itself defines cannot move to another
/// plugin without new IDs; their presence is an error. With an MO2 profile, masters follow its load order.
/// </summary>
public static class RecordExtract
{
    public static int Run(IReadOnlyList<string> sourcePaths, IReadOnlyList<string> signatures, string outPath, Mo2Profile? mo2)
    {
        var types = new List<Type>();
        foreach (var sig in signatures)
        {
            var t = sig.ToUpperInvariant() switch
            {
                "RACE" => typeof(IRaceGetter),
                "OMOD" => typeof(IAObjectModificationGetter),
                "KYWD" => typeof(IKeywordGetter),
                "IDLE" => typeof(IIdleAnimationGetter),
                _ => null,
            };
            if (t == null)
            {
                Console.WriteLine($"unsupported record type {sig}; supported: RACE, OMOD, KYWD, IDLE");
                return 2;
            }
            types.Add(t);
        }

        var patch = new Fallout4Mod(ModKey.FromFileName(Path.GetFileName(outPath)), Fallout4Release.Fallout4) { IsSmallMaster = true };
        patch.ModHeader.Author = "plugin_tools extract-records";
        var order = new List<ModKey>();
        var own = new List<string>();
        var copied = 0;
        foreach (var sourcePath in sourcePaths)
        {
            using var source = Fallout4Mod.CreateFromBinaryOverlay(new ModPath(sourcePath), Fallout4Release.Fallout4);
            order.AddRange(source.ModHeader.MasterReferences.Select(m => m.Master).Where(m => !order.Contains(m)));
            var here = 0;
            foreach (var type in types)
                foreach (var r in source.EnumerateMajorRecords(type))
                {
                    if (r.FormKey.ModKey == source.ModKey)
                    {
                        own.Add($"{source.ModKey.FileName}: {r.EditorID} [{r.FormKey}]");
                        continue;
                    }
                    var copy = r.DeepCopy();
                    patch.GetTopLevelGroup(copy.GetType()).SetUntyped(copy);
                    here++;
                }
            if (here == 0)
                own.Add($"{source.ModKey.FileName}: no record of the types {string.Join(",", signatures)}");
            copied += here;
        }
        if (own.Count > 0)
        {
            Console.WriteLine("cannot extract:\n  " + string.Join("\n  ", own));
            return 3;
        }
        if (mo2 != null)
            order = mo2.LoadOrder.Select(p => ModKey.FromFileName(p)).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(order) });
        Console.WriteLine($"written {outPath}: {copied} records from {sourcePaths.Count} plugins, {PluginHeader.Masters(outPath).Count} masters");
        return 0;
    }
}
