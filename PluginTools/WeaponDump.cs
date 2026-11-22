using System.Text.Json;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// Read-only: every weapon record the active plugins of a profile define, as its winning version, with what is
/// needed to identify and draw it: name, ammo, fire flags, animation type, keywords, models, and each object
/// template's parts (model, attach point, the slots it offers) so the default assembly can be rebuilt.
/// </summary>
public static class WeaponDump
{
    public static int Run(Mo2Profile mo2, string outPath)
    {
        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in mo2.LoadOrder)
                if (mo2.Resolve(n) is { } path)
                    mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(path), Fallout4Release.Fallout4));
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();

            string Edid(FormKey key) => cache.TryResolve<IMajorRecordGetter>(key, out var r) ? r.EditorID ?? key.ToString() : key.ToString();
            // a collection's parts are its includes; depth guards against a collection that includes itself
            object? Part(FormKey key, bool optional = false, bool dontUseAll = false, int depth = 0)
            {
                if (depth > 6 || !cache.TryResolve<IAObjectModificationGetter>(key, out var omod))
                    return null;
                return new
                {
                    form = key.ToString(),
                    edid = omod.EditorID,
                    name = omod.Name?.String,
                    model = omod.Model?.File,
                    attachPoint = omod is IWeaponModificationGetter wm && !wm.AttachPoint.IsNull ? Edid(wm.AttachPoint.FormKey) : null,
                    slots = omod.AttachParentSlots?.Select(s => Edid(s.FormKey)).ToList(),
                    optional,
                    dontUseAll,
                    includes = omod.Includes?.Select(i => Part(i.Mod.FormKey, i.Optional, i.DoNotUseAll, depth + 1)).Where(p => p != null).ToList(),
                };
            }

            // the ammunition a leveled list can give, through its sublists
            List<string> AmmoIn(FormKey list, HashSet<FormKey> seen)
            {
                var found = new List<string>();
                if (!seen.Add(list) || !cache.TryResolve<ILeveledItemGetter>(list, out var l))
                    return found;
                foreach (var e in l.Entries ?? Array.Empty<ILeveledItemEntryGetter>())
                {
                    var target = e.Data?.Reference.FormKey ?? FormKey.Null;
                    if (cache.TryResolve<IAmmunitionGetter>(target, out var a))
                        found.Add(a.FormKey.ToString());
                    else
                        found.AddRange(AmmoIn(target, seen));
                }
                return found.Distinct().ToList();
            }

            var rows = new List<object>();
            foreach (var mod in mods)
            {
                foreach (var own in mod.Weapons.Where(w => w.FormKey.ModKey == mod.ModKey))
                {
                    if (!cache.TryResolve<IWeaponGetter>(own.FormKey, out var w))
                        continue;
                    IAmmunitionGetter? ammo = null;
                    if (!w.Ammo.IsNull)
                        cache.TryResolve(w.Ammo.FormKey, out ammo);
                    rows.Add(new
                    {
                        plugin = mod.ModKey.FileName.String,
                        form = w.FormKey.ToString(),
                        edid = w.EditorID,
                        name = w.Name?.String,
                        playable = (w.MajorRecordFlagsRaw & 0x4) == 0 && !w.Flags.HasFlag(Weapon.Flag.NotPlayable),
                        automatic = w.Flags.HasFlag(Weapon.Flag.Automatic),
                        boltAction = w.Flags.HasFlag(Weapon.Flag.BoltAction),
                        animationType = w.AnimationType.ToString(),
                        ammo = ammo == null ? null : new { form = ammo.FormKey.ToString(), edid = ammo.EditorID, name = ammo.Name?.String },
                        npcAmmoList = w.NpcAddAmmoList.IsNull ? null : new
                        {
                            form = w.NpcAddAmmoList.FormKey.ToString(),
                            edid = Edid(w.NpcAddAmmoList.FormKey),
                            ammo = AmmoIn(w.NpcAddAmmoList.FormKey, new HashSet<FormKey>()),
                        },
                        keywords = w.Keywords?.Select(k => Edid(k.FormKey)).ToList(),
                        model = w.Model?.File,
                        firstPerson = w.FirstPersonModel?.File,
                        templates = w.ObjectTemplates?.Select(t => new
                        {
                            name = t.Name?.String,
                            isDefault = t.Default,
                            parts = t.Includes.Select(i => Part(i.Mod.FormKey, i.Optional, i.DontUseAll)).Where(p => p != null).ToList(),
                        }).ToList(),
                    });
                }
            }
            File.WriteAllText(outPath, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{rows.Count} weapons from {mods.Count} plugins -> {outPath}");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
