using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Gathering.Game;

namespace Ruri.Cosmic.Game;

/// <summary>
/// Crafting executor for cosmic missions: synthesis actions go through ruri's normal live executor,
/// but a session is opened from the cosmic recipe notebook ("WKSRecipeNotebook") instead of the
/// normal crafting log: select the recipe row by its product name, choose NQ/HQ material input,
/// and press "制作". Layout (rows at AtkValues 35+2i, selected name at 46, buttons 39/40/50, the
/// notebook button 35 on the mission info window) is Pending Manual Validation on the CN client.
/// </summary>
public sealed class WksCraftActionExecutor : ICraftActionExecutor
{
    private const string Notebook = "WKSRecipeNotebook";
    private const string MissionInfo = "WKSMissionInfomation";
    private const uint NotebookButtonOnInfo = 35;
    private const uint NqButton = 39;
    private const uint HqButton = 40;
    private const uint CraftButton = 50;

    private readonly ICraftActionExecutor _inner;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ICondition _condition;
    private readonly Func<uint, string?> _recipeProductName;

    public WksCraftActionExecutor(ICraftActionExecutor inner, IFramework framework, IGameGui gameGui, ICondition condition, Func<uint, string?> recipeProductName)
    {
        _inner = inner;
        _framework = framework;
        _gameGui = gameGui;
        _condition = condition;
        _recipeProductName = recipeProductName;
    }

    public bool IsLiveExecutionAvailable => _inner.IsLiveExecutionAvailable;
    public string? LiveExecutionUnavailableReason => _inner.LiveExecutionUnavailableReason;
    public void SetLiveExecutionEnabled(bool enabled) => _inner.SetLiveExecutionEnabled(enabled);
    public string? ActionMappingFingerprint => _inner.ActionMappingFingerprint;
    public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default) => _inner.EnsureClassJobAsync(classJobId, ct);
    /// <summary>Temporary-action budget of the current cosmic craft order (set by the craft bridge).</summary>
    public Logic.CraftTempActionPolicy TempActions { get; } = new();

    public async Task<CraftActionAttempt> ExecuteActionAsync(CraftActionRequest request, CancellationToken ct = default)
    {
        // Spend the mission's temporary action between solver steps. When the observed state then
        // changes, report "rejected before send" so the live loop refreshes and re-plans.
        if (TempActions.Plan is { } plan)
        {
            var used = await _framework.Run(() =>
            {
                var (slot, charges) = DutySlot(plan.ActionId);
                if (slot < 0 || HasStatus(plan.ActionId == Logic.CraftTempActionPolicy.MaterialMiracle ? 4220u : 4839u)
                    || !TempActions.ShouldUse(request.ExpectedStepIndex, charges, DateTime.UtcNow))
                    return false;
                if (!UseDutyAction(slot))
                    return false;
                TempActions.Used(request.ExpectedStepIndex, DateTime.UtcNow);
                return true;
            }, ct).ConfigureAwait(false);
            if (used)
            {
                var until = DateTime.UtcNow + TimeSpan.FromSeconds(2.5);
                while (DateTime.UtcNow < until)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    var state = _inner.GetCurrentState();
                    if (state.Revision != request.ExpectedRevision && !_condition[ConditionFlag.ExecutingCraftingAction])
                        return CraftActionAttempt.ReplanAfterTempAction("已使用宇宙探索临时技能，按新状态重新规划。");
                }
            }
        }

        return await _inner.ExecuteActionAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>奇迹之材 (status 4220) / 宇宙稳手 (status 4839) still active: don't spend another charge.</summary>
    private static unsafe bool HasStatus(uint statusId)
    {
        var player = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.GetLocalPlayer();
        return player != null && player->StatusManager.HasStatus(statusId);
    }

    /// <summary>Duty-action slot holding <paramref name="actionId"/> and its charges, or -1.</summary>
    private static unsafe (int Slot, int Charges) DutySlot(uint actionId)
    {
        var m = FFXIVClientStructs.FFXIV.Client.Game.DutyActionManager.GetInstanceIfReady();
        if (m == null)
            return (-1, 0);
        for (var i = 0; i < m->NumValidSlots && i < 2; i++)
            if (m->ActionId[i] == actionId)
                return (i, m->CurCharges[i]);
        return (-1, 0);
    }

    /// <summary>Duty action slots are GeneralAction 26 (slot 1) and 27 (slot 2).</summary>
    private static unsafe bool UseDutyAction(int slot)
    {
        var am = FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance();
        var id = (uint)(26 + slot);
        return am->GetActionStatus(FFXIVClientStructs.FFXIV.Client.Game.ActionType.GeneralAction, id) == 0
               && am->UseAction(FFXIVClientStructs.FFXIV.Client.Game.ActionType.GeneralAction, id);
    }
    public bool IsCraftSessionActive => _inner.IsCraftSessionActive;
    public Task WaitForActionCompletionAsync(CancellationToken ct = default) => _inner.WaitForActionCompletionAsync(ct);
    public CraftSnapshot GetCurrentState() => _inner.GetCurrentState();
    public Task<CraftSnapshot> WaitForStateChangeAsync(long previousRevision, TimeSpan timeout, CancellationToken ct = default)
        => _inner.WaitForStateChangeAsync(previousRevision, timeout, ct);

    public Task<bool> ContinueCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
        => OpenCraftSessionAsync(recipeId, preferHqMaterials, ct);

    private bool Synthesizing => _condition[ConditionFlag.Crafting] && !_condition[ConditionFlag.PreparingToCraft];

    public async Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
    {
        if (_inner.IsCraftSessionActive && Synthesizing)
            return true;
        var name = _recipeProductName(recipeId);
        if (string.IsNullOrEmpty(name))
            return false;

        // 1. The notebook (opened from the mission info window).
        if (!await WaitAsync(() => IsReady(Notebook), () => Click(MissionInfo, NotebookButtonOnInfo), TimeSpan.FromSeconds(6), ct).ConfigureAwait(false))
            return false;

        // 2. Select the recipe row by product name.
        if (!await WaitAsync(() => SelectedName()?.Contains(name, StringComparison.Ordinal) == true, () => SelectRow(name), TimeSpan.FromSeconds(4), ct).ConfigureAwait(false))
            return false;

        // 3. Material quality, then 4. synthesis. An all-HQ or all-NQ choice the held materials cannot
        // fill leaves the synthesis button disabled (a material made HQ, or one that came out NQ):
        // the other choice is tried once.
        var pressed = false;
        foreach (var quality in preferHqMaterials ? new[] { HqButton, NqButton } : [NqButton, HqButton])
        {
            await _framework.Run(() => Click(Notebook, quality), ct).ConfigureAwait(false);
            await Task.Delay(250, ct).ConfigureAwait(false);
            pressed = await _framework.Run(() => Click(Notebook, CraftButton), ct).ConfigureAwait(false);
            if (pressed)
                break;
        }

        if (!pressed)
            return false;

        return await WaitAsync(() => Synthesizing || _inner.IsCraftSessionActive, null, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
    }

    public async Task CloseCraftSessionAsync(CancellationToken ct = default)
    {
        // The normal close waits 3 s for the crafting log to come back after the synthesis. Here the
        // cosmic notebook comes back instead, so that wait ran out twice per order: wait for the
        // synthesis to be over and use the normal close only when the crafting log is really open.
        if (!await WaitAsync(() => !Synthesizing && !_condition[ConditionFlag.ExecutingCraftingAction], null, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false))
            return;
        await WaitAsync(() => !IsReady("Synthesis"), null, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        if (await _framework.Run(() => IsReady("RecipeNote"), ct).ConfigureAwait(false))
            await _inner.CloseCraftSessionAsync(ct).ConfigureAwait(false);
        await _framework.Run(() =>
        {
            if (!_condition[ConditionFlag.Crafting])
                CloseNotebook();
        }, ct).ConfigureAwait(false);
    }

    private async Task<bool> WaitAsync(Func<bool> done, Action? poke, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        var nextPoke = DateTime.MinValue;
        while (DateTime.UtcNow < until)
        {
            ct.ThrowIfCancellationRequested();
            var ok = await _framework.Run(() =>
            {
                if (done())
                    return true;
                if (poke != null && DateTime.UtcNow >= nextPoke)
                {
                    poke();
                    nextPoke = DateTime.UtcNow + TimeSpan.FromMilliseconds(600);
                }

                return false;
            }, ct).ConfigureAwait(false);
            if (ok)
                return true;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return false;
    }

    // ---------------------------------------------------------------- unsafe addon helpers (framework thread)

    private unsafe AtkUnitBase* Ready(string name)
    {
        var addon = (AtkUnitBase*)(nint)_gameGui.GetAddonByName(name, 1);
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    private unsafe bool IsReady(string name) => Ready(name) != null;

    private unsafe string? SelectedName()
    {
        var nb = Ready(Notebook);
        return nb == null ? null : ReadString(nb, 46);
    }

    private unsafe void SelectRow(string productName)
    {
        var nb = Ready(Notebook);
        if (nb == null)
            return;
        for (var i = 0; i < 5; i++)
        {
            var row = ReadString(nb, 35 + 2 * i);
            if (row != null && row.Contains(productName, StringComparison.Ordinal))
            {
                GameClient.FireCallback(nb, true, 0, i);
                return;
            }
        }
    }

    private unsafe void CloseNotebook()
    {
        var nb = Ready(Notebook);
        if (nb != null)
            GameClient.FireCallback(nb, true, -1);
    }

    private static unsafe string? ReadString(AtkUnitBase* addon, int index)
    {
        if (index < 0 || index >= addon->AtkValuesCount)
            return null;
        var v = addon->AtkValues[index];
        return v.Type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString ? v.GetValueAsString() : null;
    }

    private unsafe bool Click(string addonName, uint nodeId)
    {
        var addon = Ready(addonName);
        if (addon == null)
            return false;
        var button = addon->GetComponentButtonById(nodeId);
        if (button == null || !button->IsEnabled)
            return false;
        var owner = button->AtkComponentBase.OwnerNode;
        if (owner == null)
            return false;
        var evt = owner->AtkResNode.AtkEventManager.Event;
        if (evt == null)
            return false;
        var data = default(AtkEventData);
        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
        return true;
    }
}
