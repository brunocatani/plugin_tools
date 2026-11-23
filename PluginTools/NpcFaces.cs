using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;

namespace PluginTools;

/// <summary>
/// Face mods override whole NPC records, so a face mod made on an older version of its master puts back that
/// version's packages, scripts, outfits and stats, and a later plugin that edits the same NPC drops the face. For
/// every NPC a face plugin overrides, the patch takes the last version from a plugin that is not a face plugin and
/// gives it the appearance of the last face plugin that edits it: head parts, hair and facial hair colors, head
/// texture, skin, texture lighting, morphs, face morphs, tint layers, body morph regions, morph intensity, weight
/// and height, plus the scripts the face plugin adds (LooksMenu overlay helpers); for the --outfits plugins also the
/// default outfit, where it is part of the look (a body skin that replaces it, a costume). The face plugins stay active: their
/// archives hold the FaceGen head meshes and tints that match this appearance.
///
/// Inputs are the active plugins up to and including --after, so the generated patches after it (which copy the
/// winning NPC records, faction gear) read this patch's version.
/// </summary>
public static class NpcFaces
{
    public static int Run(Mo2Profile mo2, string after, IReadOnlyList<string> faces, IReadOnlyList<string> outfits,
                          string outPath, string reportPath)
    {
        // face plugins whose default outfit is part of the look (a body skin that replaces the outfit, a costume)
        var outfitSet = new HashSet<string>(outfits, StringComparer.OrdinalIgnoreCase);
        var outName = Path.GetFileName(outPath);
        var order = mo2.LoadOrder.ToList();
        var stop = order.FindIndex(p => p.Equals(after, StringComparison.OrdinalIgnoreCase));
        if (stop < 0)
        {
            Console.WriteLine($"{after} is not an active plugin in {mo2.ProfileDir}");
            return 2;
        }
        var names = order.Take(stop + 1).Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
        var faceSet = new HashSet<string>(faces, StringComparer.OrdinalIgnoreCase);
        var inactive = faces.Where(f => !names.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (inactive.Count > 0)
        {
            Console.WriteLine($"face plugins not active before {after}: {string.Join(", ", inactive)}");
            return 2;
        }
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

            var targets = new List<FormKey>();
            foreach (var mod in mods.Where(m => faceSet.Contains(m.ModKey.FileName)))
                foreach (var npc in mod.Npcs)
                    if (npc.FormKey.ModKey != mod.ModKey && !targets.Contains(npc.FormKey))
                        targets.Add(npc.FormKey);

            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools npc-faces";
            var report = new List<string>();
            foreach (var key in targets)
            {
                // contexts come winner first
                var contexts = cache.ResolveAllContexts<INpc, INpcGetter>(key).ToList();
                var face = contexts.First(c => faceSet.Contains(c.ModKey.FileName)).Record;
                var baseCtx = contexts.First(c => !faceSet.Contains(c.ModKey.FileName));
                var faceMod = contexts.First(c => faceSet.Contains(c.ModKey.FileName)).ModKey;
                var npc = patch.Npcs.GetOrAddAsOverride(baseCtx.Record);

                npc.HeadParts.Clear();
                npc.HeadParts.AddRange(face.HeadParts.Select(h => h.FormKey.ToLink<IHeadPartGetter>()));
                npc.HairColor.SetTo(face.HairColor.FormKeyNullable);
                npc.FacialHairColor.SetTo(face.FacialHairColor.FormKeyNullable);
                npc.HeadTexture.SetTo(face.HeadTexture.FormKeyNullable);
                npc.Skin.SetTo(face.Skin.FormKeyNullable);
                npc.TextureLighting = face.TextureLighting;
                npc.Morphs.Clear();
                npc.Morphs.AddRange(face.Morphs.Select(m => m.DeepCopy()));
                npc.FaceMorphs.Clear();
                npc.FaceMorphs.AddRange(face.FaceMorphs.Select(m => m.DeepCopy()));
                npc.FaceTintingLayers.Clear();
                npc.FaceTintingLayers.AddRange(face.FaceTintingLayers.Select(m => m.DeepCopy()));
                npc.BodyMorphRegionValues = face.BodyMorphRegionValues?.DeepCopy();
                npc.FacialMorphIntensity = face.FacialMorphIntensity;
                npc.Weight = face.Weight?.DeepCopy();
                npc.HeightMin = face.HeightMin;
                npc.HeightMax = face.HeightMax;
                var withOutfit = outfitSet.Contains(faceMod.FileName);
                if (withOutfit)
                    npc.DefaultOutfit.SetTo(face.DefaultOutfit.FormKeyNullable);

                var added = new List<string>();
                foreach (var script in face.VirtualMachineAdapter?.Scripts ?? [])
                {
                    npc.VirtualMachineAdapter ??= new VirtualMachineAdapter();
                    if (npc.VirtualMachineAdapter.Scripts.Any(s => s.Name.Equals(script.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    npc.VirtualMachineAdapter.Scripts.Add(script.DeepCopy());
                    added.Add(script.Name);
                }
                report.Add($"{npc.EditorID,-36} [{key}]  face {faceMod.FileName}{(withOutfit ? " (with outfit)" : "")}  rest {baseCtx.ModKey.FileName}"
                           + (added.Count > 0 ? $"  scripts +{string.Join(", +", added)}" : ""));
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            Directory.CreateDirectory(dir);
            patch.WriteToBinary(outPath, new BinaryWriteParameters { MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)) });
            File.WriteAllLines(reportPath, report.OrderBy(l => l, StringComparer.OrdinalIgnoreCase));
            Console.WriteLine($"{targets.Count} NPCs get the face of {string.Join(", ", faces)}; written {outPath} "
                              + $"({PluginHeader.Masters(outPath).Count} masters); report {reportPath}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
