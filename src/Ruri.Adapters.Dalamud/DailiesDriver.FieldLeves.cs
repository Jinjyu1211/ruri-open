using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Adapters.Dalamud.Quests;
using Ruri.Core.Dailies;

namespace Ruri.Adapters.Dalamud;

/// <summary>The leve under way, from its director.</summary>
public sealed record ActiveLeve(uint LeveId, bool Gathering, int Sequence, string Objective, DateTimeOffset? EndsAt, IReadOnlyList<string> Todos);

/// <summary>A place the map marks for a leve (the start point, or the target points of the one under way).</summary>
public sealed record LeveMarker(uint ObjectiveId, bool Active, uint TerritoryId, Vector3 Position, float Radius);

/// <summary>
/// Journal, director and map of mining / botany leves, and the reward window. Facts from the CN client's
/// ClientStructs (AgentQuestJournal, AddonJournalDetail, LeveDirector, Map) and sheets.
/// Pending manual validation.
/// </summary>
public sealed partial class DailiesDriver
{
    public const string JournalAddon = "Journal";
    private const string RewardItemAddon = QuestWindowDriver.RewardItemAddon;

    /// <summary>GuildLeveDifficulty: the confirming button (7) and the cancelling one (8).</summary>
    private const uint DifficultyConfirmNode = 7;

    private const float NodeReach = 6f;

    // ---------------- journal ----------------

    /// <summary>Opens the journal on a leve (type 2 = guildleves).</summary>
    public Task<bool> OpenLeveJournalAsync(uint leveId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var agent = AgentQuestJournal.Instance();
                if (agent == null || leveId == 0)
                    return false;
                agent->OpenForQuest(leveId, LeveDetail.LeveType, 0, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>What the open JournalDetail shows and its buttons say; null when it is not open.</summary>
    public Task<LeveDetail?> ReadLeveDetailAsync(CancellationToken cancellationToken)
        => _framework.Run(ReadLeveDetail, cancellationToken);

    /// <summary>Presses 开始 when the window shows this leve and the button really says so.</summary>
    public Task<bool> PressLeveStartAsync(uint leveId, string name, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AddonJournalDetail*)_gameGui.GetAddonByName(JournalDetailAddon, 1).Address;
                return ReadLeveDetail()?.CanStart(leveId, name) == true && PressButton(&addon->AtkUnitBase, addon->InitiateButton);
            }
        }, cancellationToken);

    /// <summary>Presses 放弃 when the window shows this leve and the button really says so (a confirmation follows).</summary>
    public Task<bool> PressLeveGiveUpAsync(uint leveId, string name, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AddonJournalDetail*)_gameGui.GetAddonByName(JournalDetailAddon, 1).Address;
                return ReadLeveDetail()?.CanGiveUp(leveId, name) == true && PressButton(&addon->AtkUnitBase, addon->AbandonDeclineButton);
            }
        }, cancellationToken);

    private unsafe LeveDetail? ReadLeveDetail()
    {
        var addon = (AddonJournalDetail*)_gameGui.GetAddonByName(JournalDetailAddon, 1).Address;
        var agent = AgentQuestJournal.Instance();
        if (addon == null || agent == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
            return null;
        var start = addon->InitiateButton;
        var giveUp = addon->AbandonDeclineButton;
        return new LeveDetail(agent->SelectedQuestId, agent->SelectedQuestType, NodeText(addon->DutyNameTextNode),
            Label(start), start != null && start->IsEnabled && IsShown(start), Label(giveUp), giveUp != null && giveUp->IsEnabled && IsShown(giveUp));
    }

    /// <summary>Confirms the difficulty window (the difficulty it offers is left as it is).</summary>
    public Task<bool> ConfirmLeveDifficultyAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(GuildLeveDifficultyAddon, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                var button = addon->GetComponentButtonById(DifficultyConfirmNode);
                var label = Label(button);
                if (button == null || !button->IsEnabled || label.Contains("取消", StringComparison.Ordinal))
                {
                    _log.Information($"[Leves] Difficulty window: button {DifficultyConfirmNode} says '{label}'.");
                    return false;
                }

                return PressButton(addon, button);
            }
        }, cancellationToken);

    // ---------------- the leve under way ----------------

    /// <summary>The guildleve under way (mining / botany or battle); null when none is.</summary>
    public Task<ActiveLeve?> ReadActiveLeveAsync(CancellationToken cancellationToken)
        => _framework.Run<ActiveLeve?>(() =>
        {
            unsafe
            {
                var framework = EventFramework.Instance();
                if (framework == null)
                    return null;
                foreach (var pointer in framework->DirectorModule.DirectorList)
                {
                    var director = pointer.Value;
                    if (director == null)
                        continue;
                    var content = director->Info.EventId.ContentId;
                    if (content is not (EventHandlerContent.GatheringLeveDirector or EventHandlerContent.BattleLeveDirector))
                        continue;
                    var leve = (LeveDirector*)director;
                    var todos = new List<string>();
                    foreach (ref var todo in director->DirectorTodos.AsSpan())
                    {
                        if (todo.Enabled)
                            todos.Add($"{todo.Text} {todo.CurrentCount}/{todo.NeededCount}{(todo.Complete ? " ✓" : string.Empty)}");
                    }

                    return new ActiveLeve(leve->LeveId, content == EventHandlerContent.GatheringLeveDirector, director->Sequence,
                        director->Objective.ToString(),
                        director->DirectorEndTimestamp > 0 ? DateTimeOffset.FromUnixTimeSeconds(director->DirectorEndTimestamp) : null, todos);
                }

                return null;
            }
        }, cancellationToken);

    /// <summary>Places the map marks for the leves of the journal and for the one under way.</summary>
    public Task<IReadOnlyList<LeveMarker>> ReadLeveMarkersAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<LeveMarker>>(() =>
        {
            unsafe
            {
                var map = Map.Instance();
                if (map == null)
                    return [];
                var result = new List<LeveMarker>();
                Add(ref map->ActiveLevequestMarker, true);
                foreach (ref var marker in map->LevequestMarkers)
                    Add(ref marker, false);
                return result;

                void Add(ref MarkerInfo info, bool active)
                {
                    foreach (ref var data in info.MarkerData.AsSpan())
                        result.Add(new LeveMarker(info.ObjectiveId, active, data.TerritoryTypeId, data.Position, data.Radius));
                }
            }
        }, cancellationToken);

    /// <summary>True in the moment the game shows a finished leve.</summary>
    public Task<bool> IsLeveFanfareAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _condition[ConditionFlag.Occupied33] || _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51],
            cancellationToken);

    // ---------------- nodes ----------------

    /// <summary>Opens the leve node at a place (it has to be within reach; on foot).</summary>
    public Task<bool> OpenLeveNodeAsync(uint nodeId, Vector3 position, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            var target = player is null ? null : _objectTable
                .Where(obj => obj.ObjectKind == ObjectKind.GatheringPoint && obj.BaseId == nodeId && obj.IsTargetable
                              && Vector3.Distance(obj.Position, position) < 2f && Vector3.Distance(obj.Position, player.Position) <= NodeReach)
                .OrderBy(obj => Vector3.Distance(obj.Position, position))
                .FirstOrDefault();
            if (target is null)
                return false;
            unsafe
            {
                MountGuard.Interact(target);
            }

            return true;
        }, cancellationToken);

    /// <summary>
    /// The open Gathering window's 8 slots with their chances and the integrity left (same layout as
    /// ruri's gathering engine: slots at 5 + 11i, chances at 1 or 2, integrity at 109). Null when closed.
    /// </summary>
    public Task<(LeveGatherSlot[] Slots, int Integrity)?> ReadGatheringAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(GatheringAddon, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady || addon->AtkValuesCount <= 110)
                    return ((LeveGatherSlot[], int)?)null;
                var raw = ReadUInt(addon->AtkValues[1]) is var first && first != 0 && first != uint.MaxValue ? first : ReadUInt(addon->AtkValues[2]);
                var chances = BinaryPrimitives.ReverseEndianness(raw);
                var slots = new LeveGatherSlot[8];
                for (var i = 0; i < slots.Length; i++)
                    slots[i] = new LeveGatherSlot(ReadUInt(addon->AtkValues[6 + i * 11]), i < 4 ? (sbyte)((chances >> (i * 8)) & 0xFF) : -1);
                return (slots, (int)ReadUInt(addon->AtkValues[109]));
            }
        }, cancellationToken);

    /// <summary>Leaves the open node (stopping in the middle).</summary>
    public Task<bool> CloseGatheringAsync(CancellationToken cancellationToken) => CallbackAsync(GatheringAddon, true, cancellationToken, -1);

    // ---------------- reward ----------------

    /// <summary>
    /// Works the reward windows: 完成 with nothing chosen (callback 0, 0: verified for a crafting leve),
    /// and, when the game wants one of several rewards chosen, the first of them. True when a window of
    /// the reward was open.
    /// </summary>
    /// <param name="tries">How often it was already answered: after a few times 完成 itself is pressed.</param>
    public Task<bool> TakeLeveRewardAsync(int tries, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var choose = (AtkUnitBase*)_gameGui.GetAddonByName(RewardItemAddon, 1).Address;
                if (choose != null && choose->IsVisible && choose->IsReady)
                {
                    var complete = choose->GetComponentButtonById(9);
                    if (complete != null && complete->IsEnabled)
                        PressButton(choose, complete);
                    else
                        PickFirstReward(choose);
                    return true;
                }

                var result = (AddonJournalResult*)_gameGui.GetAddonByName(JournalResultAddon, 1).Address;
                if (result == null || !result->AtkUnitBase.IsVisible || !result->AtkUnitBase.IsReady)
                    return false;
                if (tries % 6 < 3 || result->CompleteButton == null || !result->CompleteButton->IsEnabled)
                {
                    var values = stackalloc AtkValue[2];
                    values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                    values[1] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                    result->AtkUnitBase.FireCallback(2, values, true);
                }
                else
                {
                    PressButton(&result->AtkUnitBase, result->CompleteButton);
                }

                return true;
            }
        }, cancellationToken);

    private static unsafe void PickFirstReward(AtkUnitBase* addon)
    {
        // Its icons are nodes 6, 60001, 60002 … (seen on the quests' reward choice, 2026-11-24).
        var node = addon->GetNodeById(6);
        var component = node == null ? null : node->GetAsAtkComponentNode();
        var child = component == null || component->Component == null ? null : component->Component->UldManager.SearchNodeById(3);
        for (var evt = child == null ? null : child->AtkEventManager.Event; evt != null; evt = evt->NextEvent)
        {
            if (evt->State.EventType is not (AtkEventType.MouseClick or AtkEventType.DragDropClick or AtkEventType.ButtonClick
                or AtkEventType.IconTextClick))
                continue;
            var data = default(AtkEventData);
            addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
            return;
        }
    }

    // ---------------- helpers ----------------

    /// <summary>Those of the aetherytes the player is attuned to.</summary>
    public Task<HashSet<uint>> ReadAttunedAsync(IReadOnlyCollection<uint> aetherytes, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var ui = UIState.Instance();
                return ui == null ? [] : aetherytes.Where(id => ui->IsAetheryteUnlocked(id)).ToHashSet();
            }
        }, cancellationToken);

    private static unsafe string NodeText(AtkTextNode* node) => node == null ? string.Empty : ReadCString(node->NodeText.StringPtr.Value);

    private static unsafe string Label(AtkComponentButton* button)
        => button == null || button->ButtonTextNode == null ? string.Empty : ReadCString(button->ButtonTextNode->NodeText.StringPtr.Value);

    private static unsafe bool IsShown(AtkComponentButton* button)
        => button->AtkComponentBase.OwnerNode != null && button->AtkComponentBase.OwnerNode->AtkResNode.IsVisible();
}
