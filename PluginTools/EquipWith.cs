using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;

namespace PluginTools;

/// <summary>
/// An armor that puts a second item on the player: the winning record of the armor gains the script
/// ITC_EquipWithScript, whose With property is the second armor. When the player equips the first armor and carries
/// none of the second, the script gives one and equips it, as a start equips its clothes. The second item stays a
/// normal item on its own slots: another item on those slots replaces it as usual.
/// </summary>
public static class EquipWith
{
    const string ScriptName = "ITC_EquipWithScript";

    public static int Run(Mo2Profile mo2, string armorKey, string withKey, string outPath)
    {
        var outName = Path.GetFileName(outPath);
        var names = mo2.LoadOrder.Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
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
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();

            if (!cache.TryResolve<IArmorGetter>(FormKey.Factory(armorKey), out var armor))
            {
                Console.WriteLine($"armor {armorKey} is not in the load order");
                return 2;
            }
            if (!cache.TryResolve<IArmorGetter>(FormKey.Factory(withKey), out var with))
            {
                Console.WriteLine($"armor {withKey} is not in the load order");
                return 2;
            }

            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools equip-with";
            var over = patch.Armors.GetOrAddAsOverride(armor);
            over.VirtualMachineAdapter ??= new VirtualMachineAdapter();
            over.VirtualMachineAdapter.Scripts.RemoveAll(s => s.Name == ScriptName);
            var property = new ScriptObjectProperty { Name = "With", Flags = ScriptProperty.Flag.Edited, Alias = -1 };
            property.Object.SetTo(with.FormKey);
            over.VirtualMachineAdapter.Scripts.Add(new ScriptEntry { Name = ScriptName, Properties = { property } });

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)) });
            Console.WriteLine($"{armor.EditorID} [{armor.FormKey}] winner {cache.ResolveContext<IArmor, IArmorGetter>(armor.FormKey).ModKey}: "
                              + $"{ScriptName} equips {with.EditorID} [{with.FormKey}]");
            Console.WriteLine($"written {outPath} ({PluginHeader.Masters(outPath).Count} masters)");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
