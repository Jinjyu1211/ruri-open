using System;
using System.Collections.Generic;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Core.Safety;

/// <summary>
/// Safety guard that checks game state before allowing automation.
/// Fail-closed: if any check cannot be verified, the action is denied.
/// Does not reference Dalamud — uses IGameStateProvider abstraction.
/// </summary>
public sealed class SecurityGuard
{
    /// <summary>Crafting is blocked below this equipped-gear durability; auto-repair must trigger at or above it.</summary>
    public const int MinimumGearDurabilityPercent = 10;

    private readonly IGameStateProvider _stateProvider;
    private readonly ILogger _logger;

    public SecurityGuard(IGameStateProvider stateProvider, ILogger logger)
    {
        _stateProvider = stateProvider;
        _logger = logger;
    }

    /// <summary>
    /// Check if crafting automation can proceed.
    /// Returns a result with pass/fail and the reason if blocked.
    /// </summary>
    public SecurityCheckResult CheckCanCraft(bool logFailure = true)
        => CheckCanCraft(_stateProvider.GetState(), logFailure);

    /// <summary>Evaluates an already captured state, for read-only UI surfaces that share a snapshot.</summary>
    public SecurityCheckResult CheckCanCraft(GameState state, bool logFailure = true)
    {
        ArgumentNullException.ThrowIfNull(state);
        var blockers = new List<string>();

        if (!state.IsLoggedIn)
            blockers.Add("未登录");

        if (state.IsInCombat)
            blockers.Add("战斗中");

        if (state.IsInCutscene)
            blockers.Add("过场动画中");

        if (state.IsInDuty)
            blockers.Add("副本中");

        if (state.IsInCrafting)
            blockers.Add("正在制作");

        if (state.IsBetweenAreas)
            blockers.Add("正在切换区域");

        if (state.IsDead)
            blockers.Add("角色已死亡");

        if (state.IsGathering)
            blockers.Add("正在采集");

        if (state.IsOccupied && !state.IsPreparingToCraft)
            blockers.Add(string.IsNullOrEmpty(state.OccupiedDetail)
                ? "角色正忙"
                : $"角色正忙（{state.OccupiedDetail}）");

        if (state.FreeInventorySlots < 0)
            blockers.Add("读不到背包");
        else if (state.FreeInventorySlots == 0)
            blockers.Add("背包已满");

        if (state.GearDurabilityPercent < 0)
            blockers.Add("读不到装备耐久");
        else if (state.GearDurabilityPercent < MinimumGearDurabilityPercent)
            blockers.Add("装备耐久过低");

        if (blockers.Count > 0)
        {
            var reason = string.Join("，", blockers);
            if (logFailure)
                _logger.Warning($"[SecurityGuard] Craft blocked: {reason}");
            return SecurityCheckResult.Blocked(reason);
        }

        return SecurityCheckResult.Pass();
    }

    /// <summary>
    /// Check if a specific order can be executed.
    /// Additional checks beyond basic crafting readiness.
    /// </summary>
    public SecurityCheckResult CheckCanExecuteOrder(Order order)
    {
        var baseCheck = CheckCanCraft();
        if (!baseCheck.CanProceed)
            return baseCheck;

        if (order.Quantity <= 0)
            return SecurityCheckResult.Blocked($"数量无效：{order.Quantity}");

        if (order.ItemId == 0)
            return SecurityCheckResult.Blocked("物品 ID 无效：0");

        return SecurityCheckResult.Pass();
    }
}

public sealed class SecurityCheckResult
{
    public bool CanProceed { get; init; }
    public string? BlockReason { get; init; }

    public static SecurityCheckResult Pass() => new() { CanProceed = true };
    public static SecurityCheckResult Blocked(string reason) => new() { CanProceed = false, BlockReason = reason };
}
