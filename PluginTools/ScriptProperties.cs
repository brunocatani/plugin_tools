using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// Overrides a plugin's quests without some of their script properties. A script that checks an unset object
/// property skips what it would do with it, so this turns off one target of an injection script without
/// touching the others: Munitions' ammo injection quests, for example, stop adding their lists to
/// LLI_Vendor_Ammo_WeaponStore when that property is gone. Each quest is overridden from its winning version in
/// the profile, so other plugins' changes to it are kept.
/// </summary>
public static class ScriptProperties
{
    public static int Run(Mo2Profile mo2, string plugin, string[] properties, string outPath)
    {
        var outName = Path.GetFileName(outPath);
        var names = mo2.LoadOrder.Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!names.Any(p => p.Equals(plugin, StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine($"{plugin} is not an active plugin in {mo2.ProfileDir}");
            return 2;
        }
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }

        var wanted = new HashSet<string>(properties, StringComparer.OrdinalIgnoreCase);
        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var source = mods.First(m => m.ModKey.FileName.String.Equals(plugin, StringComparison.OrdinalIgnoreCase));
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools strip-properties";

            var removed = 0;
            foreach (var quest in source.Quests)
            {
                if (quest.FormKey.ModKey != source.ModKey || !cache.TryResolve<IQuestGetter>(quest.FormKey, out var winner))
                    continue;
                if (winner.VirtualMachineAdapter?.Scripts.Any(s => s.Properties.Any(p => wanted.Contains(p.Name))) != true)
                    continue;
                var copy = patch.Quests.GetOrAddAsOverride(winner);
                foreach (var script in copy.VirtualMachineAdapter!.Scripts)
                {
                    var before = script.Properties.Count;
                    script.Properties.RemoveAll(p => wanted.Contains(p.Name));
                    removed += before - script.Properties.Count;
                }
                Console.WriteLine($"  {quest.EditorID} [{quest.FormKey}]: winner {cache.ResolveContext<IQuest, IQuestGetter>(quest.FormKey).ModKey}");
            }
            if (patch.Quests.Count == 0)
            {
                Console.WriteLine($"no quest of {plugin} has the properties {string.Join(", ", properties)}; nothing written");
                return 0;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            patch.WriteToBinary(outPath, new BinaryWriteParameters
            {
                MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)),
            });
            Console.WriteLine($"written {outPath}: {patch.Quests.Count} quests, {removed} properties removed; {PluginHeader.Masters(outPath).Count} masters");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
