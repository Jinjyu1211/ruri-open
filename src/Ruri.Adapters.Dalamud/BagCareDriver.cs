using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Ruri.Adapters.Dalamud;

/// <summary>One bag / armoury stack as the game shows it (flags read from the slot).</summary>
public sealed record BagCareSlot(uint ItemId, int Container, int Slot, int Quantity, bool Hq, bool Collectable, int MateriaCount, bool Crest);

/// <summary>
/// 精选 (aetherial reduction) and 分解 (desynthesis) on single slots: AgentPurify.ReduceItem and
/// AgentSalvage.SalvageItem with the slot re-checked right before, then the game's own dialog.
/// Facts from FFXIVClientStructs (MIT);
/// no code copied. Framework thread, fails closed.
/// </summary>
public sealed class BagCareDriver
{
    public const string PurifySelectorAddon = "PurifyItemSelector";
    public const string PurifyResultAddon = "PurifyResult";
    public const string SalvageSelectorAddon = "SalvageItemSelector";
    public const string SalvageDialogAddon = "SalvageDialog";
    public const string SalvageResultAddon = "SalvageResult";
    public const string SalvageAutoAddon = "SalvageAutoDialog";
    public const string PurifyAutoAddon = "PurifyAutoDialog";

    /// <summary>General actions: 5 = 分解, 21 = 精选.</summary>
    public const uint DesynthesisAction = 5;
    public const uint ReductionAction = 21;

    private static readonly InventoryType[] Containers =
    [
        InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4,
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody,
        InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    ];

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ICondition _condition;

    public BagCareDriver(IFramework framework, IGameGui gameGui, ICondition condition)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
    }

    /// <summary>Every occupied bag and armoury slot.</summary>
    public Task<IReadOnlyList<BagCareSlot>> ReadSlotsAsync(bool includeArmoury, CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<BagCareSlot>>(() =>
        {
            unsafe
            {
                var result = new List<BagCareSlot>();
                var manager = InventoryManager.Instance();
                if (manager == null)
                    return result;
                foreach (var type in Containers)
                {
                    if (!includeArmoury && type is not (InventoryType.Inventory1 or InventoryType.Inventory2 or InventoryType.Inventory3 or InventoryType.Inventory4))
                        continue;
                    var container = manager->GetInventoryContainer(type);
                    if (container == null || !container->IsLoaded)
                        continue;
                    for (var i = 0; i < container->Size; i++)
                    {
                        var item = container->GetInventorySlot(i);
                        if (item == null || item->ItemId == 0)
                            continue;
                        var flags = item->Flags;
                        result.Add(new BagCareSlot(item->ItemId, (int)type, i, item->Quantity,
                            flags.HasFlag(InventoryItem.ItemFlags.HighQuality), flags.HasFlag(InventoryItem.ItemFlags.Collectable),
                            item->GetMateriaCount(), flags.HasFlag(InventoryItem.ItemFlags.CompanyCrestApplied)));
                    }
                }

                return result;
            }
        }, cancellationToken);

    /// <summary>Desynthesis level of a crafter (0 when it cannot desynthesize).</summary>
    public Task<Dictionary<uint, int>> ReadDesynthLevelsAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var levels = new Dictionary<uint, int>();
                var state = PlayerState.Instance();
                for (uint job = 8; job <= 15; job++)
                    levels[job] = state == null ? 0 : (int)Math.Floor(state->GetDesynthesisLevel(job));
                return levels;
            }
        }, cancellationToken);

    /// <summary>Item id and quantity now in a slot (0 when empty).</summary>
    public Task<(uint ItemId, int Quantity)> ReadSlotAsync(int container, int slot, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var item = Slot(container, slot);
                return item == null ? (0u, 0) : (item->ItemId, item->Quantity);
            }
        }, cancellationToken);

    public Task<bool> UseGeneralActionAsync(uint actionId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var actions = ActionManager.Instance();
                return actions != null && actions->UseAction(ActionType.GeneralAction, actionId);
            }
        }, cancellationToken);

    /// <summary>
    /// Reduces one slot (AgentPurify.ReduceItem) when it still holds the same collectable and the open
    /// window lists exactly that slot.
    /// </summary>
    public Task<bool> ReduceAsync(int container, int slot, uint itemId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var item = Slot(container, slot);
                var agent = AgentPurify.Instance();
                if (item == null || item->ItemId != itemId || !item->IsCollectable() || agent == null || !agent->IsAgentActive())
                    return false;
                var listed = false;
                for (var i = 0; i < agent->ReducibleItems.Count && !listed; i++)
                {
                    ref var row = ref agent->ReducibleItems[i];
                    listed = (int)row.Inventory == container && row.Slot == slot;
                }

                if (!listed)
                    return false;
                agent->ReduceItem(item);
                return true;
            }
        }, cancellationToken);

    /// <summary>
    /// Starts desynthesis of one slot (AgentSalvage.SalvageItem) when it still holds the same item: never
    /// worn gear, never a collectable, never another quality.
    /// </summary>
    public Task<bool> SalvageAsync(int container, int slot, uint itemId, bool hq, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var item = Slot(container, slot);
                var agent = AgentSalvage.Instance();
                if (item == null || item->ItemId != itemId || item->IsHighQuality() != hq || item->IsCollectable()
                    || (InventoryType)container == InventoryType.EquippedItems || agent == null || !agent->IsAgentActive())
                    return false;
                agent->SalvageItem(item, 0, 0);
                return true;
            }
        }, cancellationToken);

    /// <summary>State of the reduction / desynthesis windows for the log.</summary>
    public Task<string> DescribeAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var parts = new List<string>();
                foreach (var name in new[] { PurifySelectorAddon, PurifyResultAddon, PurifyAutoAddon, SalvageSelectorAddon, SalvageDialogAddon, SalvageResultAddon, SalvageAutoAddon })
                {
                    var unit = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
                    if (unit != null)
                        parts.Add($"{name}(可见{unit->IsVisible} 就绪{unit->IsReady} 数值{unit->AtkValuesCount})");
                }

                var purify = AgentPurify.Instance();
                if (purify != null)
                {
                    parts.Add($"精选：激活{purify->IsAgentActive()} 列表{purify->ReducibleItems.Count}/{purify->ReducibleItemsCount} 结果{purify->ResultItemId}");
                    for (var i = 0; i < Math.Min(5, (int)purify->ReducibleItems.Count); i++)
                    {
                        ref var row = ref purify->ReducibleItems[i];
                        parts.Add($"[{i}] {row.Inventory}/{row.Slot} {row.ItemId} 收藏价值{row.Collectability}");
                    }
                }

                var salvage = AgentSalvage.Instance();
                if (salvage != null)
                    parts.Add($"分解：激活{salvage->IsAgentActive()} 列表{salvage->ItemCount} 选中{salvage->DesynthItemSlot.Container}/{salvage->DesynthItemSlot.Slot} {salvage->DesynthItemSlot.ItemId}");
                var dialog = (AddonSalvageDialog*)_gameGui.GetAddonByName(SalvageDialogAddon, 1).Address;
                if (dialog != null && dialog->AtkUnitBase.IsVisible)
                    parts.Add($"确认窗：{DescribeCheckboxes(dialog)} 按钮可按{(dialog->DesynthesizeButton != null && dialog->DesynthesizeButton->IsEnabled)}");
                parts.Add($"忙{_condition[ConditionFlag.Occupied39]}");
                return string.Join("；", parts);
            }
        }, cancellationToken);

    /// <summary>
    /// Presses 分解 on the confirmation when it is enabled. A warned item (unique, collectable…)
    /// keeps the button disabled until its warning box is ticked: ruri never ticks it, so this
    /// returns false and the item is skipped. Also refuses while 批量分解 is ticked, or when the window is
    /// about another slot than the one asked for.
    /// </summary>
    public Task<bool> ConfirmSalvageAsync(int container, int slot, uint itemId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AddonSalvageDialog*)_gameGui.GetAddonByName(SalvageDialogAddon, 1).Address;
                var agent = AgentSalvage.Instance();
                if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady || agent == null
                    || BlockedByCheckbox(addon)
                    || addon->DesynthesizeButton == null || !addon->DesynthesizeButton->IsEnabled)
                    return false;
                var chosen = &agent->DesynthItemSlot;
                if (chosen->ItemId != itemId || (int)chosen->Container != container || chosen->Slot != slot)
                    return false;
                return PressButton(&addon->AtkUnitBase, addon->DesynthesizeButton);
            }
        }, cancellationToken);

    public Task<bool> IsReadyAsync(string addon, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var unit = (AtkUnitBase*)_gameGui.GetAddonByName(addon, 1).Address;
                return unit != null && unit->IsVisible && unit->IsReady;
            }
        }, cancellationToken);

    /// <summary>Closes an addon the way its close button does (callback -1).</summary>
    public Task<bool> CloseAsync(string addon, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var unit = (AtkUnitBase*)_gameGui.GetAddonByName(addon, 1).Address;
                if (unit == null || !unit->IsVisible)
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = -1 };
                unit->FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>The game is busy with a reduction / desynthesis (Occupied39).</summary>
    public Task<bool> IsBusyAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _condition[ConditionFlag.Occupied39], cancellationToken);

    /// <summary>Mounted, in combat, crafting, gathering or in a cutscene: neither action is allowed.</summary>
    public Task<bool> CanActAsync(CancellationToken cancellationToken)
        => _framework.Run(() => !_condition[ConditionFlag.Mounted] && !_condition[ConditionFlag.InCombat]
                                && !_condition[ConditionFlag.Crafting] && !_condition[ConditionFlag.Gathering]
                                && !_condition[ConditionFlag.OccupiedInCutSceneEvent] && !_condition[ConditionFlag.BetweenAreas],
            cancellationToken);

    private static unsafe InventoryItem* Slot(int container, int slot)
    {
        var manager = InventoryManager.Instance();
        var box = manager == null ? null : manager->GetInventoryContainer((InventoryType)container);
        if (box == null || slot < 0 || slot >= box->Size)
            return null;
        var item = box->GetInventorySlot(slot);
        return item == null || item->ItemId == 0 ? null : item;
    }

    /// <summary>批量分解 ticked (the whole count would go), or a warning box shown at all.</summary>
    private static unsafe bool BlockedByCheckbox(AddonSalvageDialog* dialog)
    {
        foreach (ref var box in dialog->Checkboxes)
        {
            if (box.Checkbox == null)
                continue;
            var owner = (AtkResNode*)box.Checkbox->AtkComponentButton.AtkComponentBase.OwnerNode;
            var shown = owner != null && owner->IsVisible();
            if ((box.Type == SalvageDialogCheckboxType.BulkDesynth && shown && (box.IsCheckedCached || box.Checkbox->IsChecked))
                || (box.Type == SalvageDialogCheckboxType.Warning && shown))
                return true;
        }

        return false;
    }

    private static unsafe string DescribeCheckboxes(AddonSalvageDialog* dialog)
    {
        var parts = new List<string>();
        foreach (ref var box in dialog->Checkboxes)
        {
            var owner = box.Checkbox == null ? null : (AtkResNode*)box.Checkbox->AtkComponentButton.AtkComponentBase.OwnerNode;
            parts.Add(owner == null ? $"{box.Type} 无" : $"{box.Type} 显示{owner->IsVisible()} 勾{box.Checkbox->IsChecked}");
        }

        return string.Join(" ", parts);
    }

    private static unsafe bool PressButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        var owner = (AtkResNode*)button->AtkComponentBase.OwnerNode;
        for (var evt = owner == null ? null : owner->AtkEventManager.Event; evt != null; evt = evt->NextEvent)
        {
            if (evt->State.EventType != AtkEventType.ButtonClick)
                continue;
            var data = default(AtkEventData);
            addon->ReceiveEvent(AtkEventType.ButtonClick, (int)evt->Param, evt, &data);
            return true;
        }

        return false;
    }
}
