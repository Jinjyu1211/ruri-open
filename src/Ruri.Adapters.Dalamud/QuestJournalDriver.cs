using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Ruri.Core.Quests;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Accept / hand-in windows of repeatable quests (allied society dailies, relic tool upgrades):
/// quest menus (SelectIconString / SelectString), JournalAccept, JournalResult, and the quest state
/// reads (QuestManager accepted / completed / dailies / allied society reputation). The 上交
/// (Request) window itself is driven by <see cref="NpcTradeDriver"/>. Facts from FFXIVClientStructs
/// (QuestManager.GetBeastTribeAllowance, BeastReputationWork Rank/Value, DailyQuestWork) and the CN
/// client; buttons are found by their label so no node ids are assumed. Framework thread only,
/// fails closed. Pending Manual Validation.
/// </summary>
public sealed class QuestJournalDriver
{
    public const string JournalAcceptAddon = "JournalAccept";
    public const string JournalResultAddon = "JournalResult";

    /// <summary>Labels of the accept button (CN first).</summary>
    public static readonly IReadOnlyList<string> AcceptLabels = ["接受", "Accept"];

    /// <summary>Labels of the complete button (CN first).</summary>
    public static readonly IReadOnlyList<string> CompleteLabels = ["完成", "Complete"];

    private static readonly string[] MenuAddons = ["SelectIconString", "SelectString"];

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;

    public QuestJournalDriver(IFramework framework, IGameGui gameGui, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    // ---------------- quest state ----------------

    public Task<bool> IsQuestAcceptedAsync(uint questId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = QuestManager.Instance();
                return manager != null && manager->IsQuestAccepted(questId);
            }
        }, cancellationToken);

    public Task<bool> IsQuestCompleteAsync(uint questId, CancellationToken cancellationToken)
        => _framework.Run(() => QuestManager.IsQuestComplete(questId), cancellationToken);

    /// <summary>Current sequence of an accepted quest (0 when not accepted; 255 = ready to hand in).</summary>
    public Task<byte> QuestSequenceAsync(uint questId, CancellationToken cancellationToken)
        => _framework.Run(() => QuestManager.GetQuestSequence(questId), cancellationToken);

    /// <summary>The job an accepted quest was accepted with (QuestWork.AcceptClassJob; 0 when not accepted).</summary>
    public Task<uint> AcceptedJobAsync(uint questId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = QuestManager.Instance();
                var work = manager == null ? null : manager->GetQuestById((ushort)(questId & 0xFFFF));
                return work == null ? 0u : work->AcceptClassJob;
            }
        }, cancellationToken);

    /// <summary>Today's accepted dailies: quest id (full, 0x10000+) and whether it was handed in.</summary>
    public Task<IReadOnlyList<(uint QuestId, bool Completed)>> ReadDailyQuestsAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<(uint, bool)>>(() =>
        {
            unsafe
            {
                var manager = QuestManager.Instance();
                if (manager == null)
                    return [];
                var result = new List<(uint, bool)>();
                foreach (var daily in manager->DailyQuests)
                {
                    if (daily.QuestId != 0)
                        result.Add((daily.QuestId + 0x10000u, daily.IsCompleted));
                }

                return result;
            }
        }, cancellationToken);

    /// <summary>Allied society quests left today (shared by every society).</summary>
    public Task<int> ReadAlliedAllowanceAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = QuestManager.Instance();
                return manager == null ? -1 : (int)manager->GetBeastTribeAllowance();
            }
        }, cancellationToken);

    /// <summary>
    /// Rank and reputation per tribe (BeastReputation[tribe - 1]). The high bit of Rank is a flag
    /// (rank-up pending), masked off.
    /// </summary>
    public Task<Dictionary<uint, (int Rank, int Value)>> ReadReputationsAsync(IEnumerable<uint> tribeIds, CancellationToken cancellationToken)
    {
        var ids = tribeIds.ToArray();
        return _framework.Run(() =>
        {
            var result = new Dictionary<uint, (int, int)>();
            unsafe
            {
                var manager = QuestManager.Instance();
                if (manager == null)
                    return result;
                var span = manager->BeastReputation;
                foreach (var id in ids)
                {
                    if (id == 0 || id > span.Length)
                        continue;
                    var work = span[(int)id - 1];
                    result[id] = (work.Rank & 0x7F, work.Value);
                }
            }

            return result;
        }, cancellationToken);
    }

    /// <summary>Reads everything the allied society planner needs in one framework tick.</summary>
    public async Task<(int Allowance, Dictionary<uint, AlliedSocietyState> States)> ReadAlliedStatesAsync(
        IReadOnlyList<AlliedSociety> societies, Func<uint, int, int> reputationCap, CancellationToken cancellationToken)
    {
        var allowance = await ReadAlliedAllowanceAsync(cancellationToken).ConfigureAwait(false);
        var reputations = await ReadReputationsAsync(societies.Select(static s => s.TribeId), cancellationToken).ConfigureAwait(false);
        var dailies = await ReadDailyQuestsAsync(cancellationToken).ConfigureAwait(false);
        var states = new Dictionary<uint, AlliedSocietyState>();
        foreach (var society in societies)
        {
            var unlocked = society.UnlockQuestId == 0
                || await IsQuestCompleteAsync(society.UnlockQuestId, cancellationToken).ConfigureAwait(false);
            var ids = society.Dailies.Select(static q => q.QuestId).ToHashSet();
            var today = dailies.Where(d => ids.Contains(d.QuestId)).ToList();
            var (rank, value) = reputations.TryGetValue(society.TribeId, out var r) ? r : (0, 0);
            states[society.TribeId] = new AlliedSocietyState(
                society.TribeId,
                unlocked && rank > 0,
                rank,
                value,
                reputationCap(society.TribeId, rank),
                today.Count,
                today.Where(static d => !d.Completed).Select(static d => d.QuestId).ToList());
        }

        return (allowance, states);
    }

    // ---------------- menus ----------------

    /// <summary>The open quest / talk menu: addon name and entry texts (empty when none is open).</summary>
    public Task<(string Addon, IReadOnlyList<string> Entries)> ReadMenuAsync(CancellationToken cancellationToken)
        => _framework.Run<(string, IReadOnlyList<string>)>(() =>
        {
            unsafe
            {
                foreach (var name in MenuAddons)
                {
                    var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
                    if (addon == null || !addon->IsVisible || !addon->IsReady)
                        continue;
                    CStringPointer* names;
                    int count;
                    if (name == "SelectString")
                    {
                        var s = (AddonSelectString*)addon;
                        names = s->PopupMenu.PopupMenu.EntryNames;
                        count = s->PopupMenu.PopupMenu.EntryCount;
                    }
                    else
                    {
                        var s = (AddonSelectIconString*)addon;
                        names = s->PopupMenu.PopupMenu.EntryNames;
                        count = s->PopupMenu.PopupMenu.EntryCount;
                    }

                    var entries = new List<string>();
                    for (var i = 0; names != null && i < count && i < 32; i++)
                        entries.Add(names[i].Value == null ? string.Empty : MemoryHelper.ReadSeStringNullTerminated((nint)names[i].Value).TextValue);
                    return (name, entries);
                }

                return (string.Empty, []);
            }
        }, cancellationToken);

    /// <summary>Picks an entry of the open menu (callback index).</summary>
    public Task<bool> PickMenuEntryAsync(string addonName, int index, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(addonName, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady || index < 0)
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = index };
                addon->FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    // ---------------- journal windows ----------------

    public Task<bool> AcceptQuestAsync(CancellationToken cancellationToken)
        => PressButtonByLabelAsync(JournalAcceptAddon, AcceptLabels, cancellationToken);

    public Task<bool> CompleteQuestAsync(CancellationToken cancellationToken)
        => PressButtonByLabelAsync(JournalResultAddon, CompleteLabels, cancellationToken);

    /// <summary>
    /// Presses the enabled button whose label contains one of <paramref name="labels"/> by replaying
    /// its click event (FireCallback values of these windows are not documented).
    /// </summary>
    public Task<bool> PressButtonByLabelAsync(string addonName, IReadOnlyList<string> labels, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(addonName, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                for (var i = 0; i < addon->UldManager.NodeListCount; i++)
                {
                    var node = addon->UldManager.NodeList[i];
                    if (node == null || (int)node->Type < 1000 || !node->IsVisible())
                        continue;
                    var component = node->GetAsAtkComponentNode();
                    if (component == null || component->Component == null)
                        continue;
                    var info = (AtkUldComponentInfo*)component->Component->UldManager.Objects;
                    if (info == null || info->ComponentType != ComponentType.Button)
                        continue;
                    var button = (AtkComponentButton*)component->Component;
                    if (!button->IsEnabled || button->ButtonTextNode == null)
                        continue;
                    var text = button->ButtonTextNode->NodeText.ToString();
                    if (!labels.Any(label => text.Contains(label, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    for (var evt = node->AtkEventManager.Event; evt != null; evt = evt->NextEvent)
                    {
                        if (evt->State.EventType != AtkEventType.ButtonClick)
                            continue;
                        var data = default(AtkEventData);
                        addon->ReceiveEvent(AtkEventType.ButtonClick, (int)evt->Param, evt, &data);
                        return true;
                    }
                }

                _log.Debug($"[QuestJournal] No enabled '{string.Join("/", labels)}' button in {addonName}.");
                return false;
            }
        }, cancellationToken);

    /// <summary>Debug: button labels of a window ("label(enabled)").</summary>
    public Task<string> DescribeButtonsAsync(string addonName, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(addonName, 1).Address;
                if (addon == null || !addon->IsVisible)
                    return $"{addonName} 未打开";
                var labels = new List<string>();
                for (var i = 0; i < addon->UldManager.NodeListCount; i++)
                {
                    var node = addon->UldManager.NodeList[i];
                    var component = node == null || (int)node->Type < 1000 ? null : node->GetAsAtkComponentNode();
                    if (component == null || component->Component == null)
                        continue;
                    var info = (AtkUldComponentInfo*)component->Component->UldManager.Objects;
                    if (info == null || info->ComponentType != ComponentType.Button)
                        continue;
                    var button = (AtkComponentButton*)component->Component;
                    var text = button->ButtonTextNode == null ? "?" : button->ButtonTextNode->NodeText.ToString();
                    labels.Add($"{node->NodeId}:{text}({(button->IsEnabled ? "可按" : "灰")})");
                }

                return string.Join(" ", labels);
            }
        }, cancellationToken);
}
