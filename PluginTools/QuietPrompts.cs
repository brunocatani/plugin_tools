using System.Text.Json;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Fallout4;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;

namespace PluginTools;

/// <summary>
/// Silences mods' setup prompts (leveled list, crafting and "give me one" questions) without editing their scripts.
/// The spec names quests and messages by plugin and editor ID, each with an action:
///   quest "off":   no longer starts with the game and loses every script and stage fragment, so nothing that sets one
///                  of its stages can show a box or run its choices;
///   quest "strip": loses only the named scripts (a quest that also does work the mod needs);
///   quest "start": starts with the game and runs the given stage on start (what the prompt's "quest" answer did);
///   message "notify": the message box becomes a corner notification (no pause, the text stays).
/// Each record is overridden from its winning version in the profile. Entries of plugins the profile does not enable are
/// skipped; an enabled plugin without the named record is an error.
/// </summary>
public static class QuietPrompts
{
    sealed record Entry(string Plugin, string Edid, string Action, string[]? Scripts, ushort? Stage, string[]? Profiles);

    public static int Run(Mo2Profile mo2, string specPath, string outPath)
    {
        var outName = Path.GetFileName(outPath);
        var names = mo2.LoadOrder.Where(p => !p.Equals(outName, StringComparison.OrdinalIgnoreCase)).ToList();
        var missing = names.Where(n => mo2.Resolve(n) == null).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine("active plugins not found in any enabled mod or the game Data folder: " + string.Join(", ", missing));
            return 2;
        }
        var spec = JsonDocument.Parse(File.ReadAllText(specPath)).RootElement;
        List<Entry> Read(string key) => spec.TryGetProperty(key, out var a)
            ? a.EnumerateArray().Select(e => new Entry(e.GetProperty("plugin").GetString()!, e.GetProperty("edid").GetString()!,
                e.GetProperty("action").GetString()!,
                e.TryGetProperty("scripts", out var s) ? s.EnumerateArray().Select(x => x.GetString()!).ToArray() : null,
                e.TryGetProperty("stage", out var st) ? st.GetUInt16() : null,
                e.TryGetProperty("profiles", out var pr) ? pr.EnumerateArray().Select(x => x.GetString()!).ToArray() : null)).ToList()
            : new List<Entry>();
        // an entry with "profiles" applies only in those MO2 profiles
        var profileName = Path.GetFileName(mo2.ProfileDir.TrimEnd('\\', '/'));
        bool Here(Entry e) => e.Profiles == null || e.Profiles.Contains(profileName, StringComparer.OrdinalIgnoreCase);
        var quests = Read("quests").Where(Here).ToList();
        var messages = Read("messages").Where(Here).ToList();

        var mods = new List<IFallout4ModDisposableGetter>();
        try
        {
            foreach (var n in names)
                mods.Add(Fallout4Mod.CreateFromBinaryOverlay(new ModPath(mo2.Resolve(n)!), Fallout4Release.Fallout4));
            var loadOrder = new LoadOrder<IModListingGetter<IFallout4ModGetter>>(mods.Select(m => new ModListing<IFallout4ModGetter>(m, true)));
            var cache = loadOrder.ToImmutableLinkCache<IFallout4Mod, IFallout4ModGetter>();
            var byName = mods.ToDictionary(m => m.ModKey.FileName.String, StringComparer.OrdinalIgnoreCase);
            var patch = new Fallout4Mod(ModKey.FromFileName(outName), Fallout4Release.Fallout4) { IsSmallMaster = true };
            patch.ModHeader.Author = "plugin_tools quiet-prompts";
            var errors = new List<string>();
            var skipped = 0;

            foreach (var e in quests)
            {
                if (!byName.TryGetValue(e.Plugin, out var mod)) { skipped++; continue; }
                var q = mod.Quests.FirstOrDefault(x => x.FormKey.ModKey == mod.ModKey && string.Equals(x.EditorID, e.Edid, StringComparison.OrdinalIgnoreCase));
                if (q == null || !cache.TryResolve<IQuestGetter>(q.FormKey, out var winner))
                {
                    errors.Add($"{e.Plugin}: no quest {e.Edid}");
                    continue;
                }
                var copy = patch.Quests.GetOrAddAsOverride(winner);
                // child records (topics, scenes, branches) are their own records and stay as they are
                copy.DialogTopics.Clear();
                copy.DialogBranches.Clear();
                copy.Scenes.Clear();
                copy.Data ??= new QuestData();
                switch (e.Action)
                {
                    case "off":
                        copy.Data.Flags &= ~Quest.Flag.StartGameEnabled;
                        copy.VirtualMachineAdapter = null;
                        break;
                    case "strip" when e.Scripts is { Length: > 0 }:
                        var vm = copy.VirtualMachineAdapter;
                        var gone = vm?.Scripts.RemoveAll(s => e.Scripts.Contains(s.Name, StringComparer.OrdinalIgnoreCase)) ?? 0;
                        if (gone != e.Scripts.Length)
                            errors.Add($"{e.Plugin} {e.Edid}: {gone} of the scripts {string.Join(",", e.Scripts)} found");
                        break;
                    case "start" when e.Stage is { } stage:
                        var st = copy.Stages.FirstOrDefault(s => s.Index == stage);
                        if (st == null)
                        {
                            errors.Add($"{e.Plugin} {e.Edid}: no stage {stage}");
                            break;
                        }
                        copy.Data.Flags |= Quest.Flag.StartGameEnabled;
                        st.Flags |= QuestStage.Flag.RunOnStart;
                        break;
                    default:
                        errors.Add($"{e.Plugin} {e.Edid}: unknown action {e.Action} (off, strip with scripts, start with stage)");
                        break;
                }
                Console.WriteLine($"  quest {e.Action,-6} {e.Plugin} {e.Edid}");
            }
            foreach (var e in messages)
            {
                if (!byName.TryGetValue(e.Plugin, out var mod)) { skipped++; continue; }
                var m = mod.Messages.FirstOrDefault(x => x.FormKey.ModKey == mod.ModKey && string.Equals(x.EditorID, e.Edid, StringComparison.OrdinalIgnoreCase));
                if (m == null || !cache.TryResolve<IMessageGetter>(m.FormKey, out var winner) || e.Action != "notify")
                {
                    errors.Add($"{e.Plugin}: no message {e.Edid} or unknown action {e.Action} (notify)");
                    continue;
                }
                if (winner.MenuButtons.Count > 0)
                {
                    errors.Add($"{e.Plugin} {e.Edid}: has buttons, a notification cannot ask");
                    continue;
                }
                patch.Messages.GetOrAddAsOverride(winner).Flags &= ~Message.Flag.MessageBox;
                Console.WriteLine($"  message notify {e.Plugin} {e.Edid}");
            }
            if (errors.Count > 0)
            {
                Console.WriteLine("not written:\n  " + string.Join("\n  ", errors));
                return 3;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            patch.WriteToBinary(outPath, new BinaryWriteParameters
            {
                MastersListOrdering = new MastersListOrderingByLoadOrder(mods.Select(m => m.ModKey)),
            });
            Console.WriteLine($"written {outPath}: {patch.Quests.Count} quests, {patch.Messages.Count} messages; "
                              + $"{skipped} entries of plugins this profile does not enable; {PluginHeader.Masters(outPath).Count} masters");
            return 0;
        }
        finally
        {
            foreach (var m in mods)
                m.Dispose();
        }
    }
}
