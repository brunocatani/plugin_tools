using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// An armor that always shows a second model: the winning record of the armor gains a copy of an armor addon from a
/// plugin file (that plugin need not be installed), with the body slots and models given. With the armor's own slot
/// the copy never meets another item's slots, so nothing equipped over it hides it or is hidden by it: the Pip-Boy
/// glove worn by the Pip-Boy stays on the hand under any glove and after one is taken off.
/// </summary>
public static class AttachAddon
{
    public static int Run(Mo2Profile mo2, string armorKey, string sourcePath, string addonKey, uint slots, string editorId,
        string[] models, string outPath)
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
            using var source = Fallout4Mod.CreateFromBinaryOverlay(new ModPath(sourcePath), Fallout4Release.Fallout4);
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();

            if (!cache.TryResolve<IArmorGetter>(FormKey.Factory(armorKey), out var armor))
            {
                Console.WriteLine($"armor {armorKey} is not in the load order");
                return 2;
            }
            var addonFormKey = FormKey.Factory(addonKey);
            var sourceAddon = source.ArmorAddons.FirstOrDefault(a => a.FormKey == addonFormKey);
            if (sourceAddon == null)
            {
                Console.WriteLine($"armor addon {addonKey} is not in {sourcePath}");
                return 2;
            }
            // the copy may only point at records the load order has: the source plugin itself is not installed
            var foreign = sourceAddon.EnumerateFormLinks().Select(l => l.FormKey)
                .Where(k => !k.IsNull && k != addonFormKey && !cache.TryResolve<IMajorRecordGetter>(k, out _)).ToList();
            if (foreign.Count > 0)
            {
                Console.WriteLine($"{addonKey} points at records the load order lacks: " + string.Join(", ", foreign));
                return 2;
            }

            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools attach-addon";
            var addon = sourceAddon.Duplicate(patch.GetNextFormKey());
            addon.EditorID = editorId;
            addon.BodyTemplate = new BodyTemplate { FirstPersonFlags = (BipedObjectFlag)slots };
            // male world, female world, male first person, female first person
            Model? M(string path) => string.IsNullOrEmpty(path) ? null : new Model { File = path };
            addon.WorldModel = new GenderedItem<Model?>(M(models[0]), M(models[1]));
            addon.FirstPersonModel = new GenderedItem<Model?>(M(models[2]), M(models[3]));
            patch.ArmorAddons.Add(addon);

            var over = patch.Armors.GetOrAddAsOverride(armor);
            var addonModel = new ArmorAddonModel { AddonIndex = 0 };
            addonModel.ArmorAddon.SetTo(addon);
            over.Armatures.Add(addonModel);

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)) });
            Console.WriteLine($"{armor.EditorID} [{armor.FormKey}] from {armor.FormKey.ModKey} winner {cache.ResolveContext<IArmor, IArmorGetter>(armor.FormKey).ModKey}: "
                              + $"{over.Armatures.Count} addons, the last {editorId} [{addon.FormKey}] on slots 0x{slots:X8}");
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
