using System;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Xunit;

namespace Ruri.Tests;

public class SafetyTests
{
    private sealed class MockGameStateProvider : IGameStateProvider
    {
        public GameState State { get; set; } = new() { IsLoggedIn = true, FreeInventorySlots = 100, GearDurabilityPercent = 100 };

        public GameState GetState() => State;
    }

    private sealed class MockLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }

    #region SecurityGuard Tests

    [Fact]
    public void SecurityGuard_WhenAllConditionsPass_ReturnsPass()
    {
        var provider = new MockGameStateProvider();
        var logger = new MockLogger();
        var guard = new SecurityGuard(provider, logger);

        var result = guard.CheckCanCraft();

        Assert.True(result.CanProceed);
        Assert.Null(result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenNotLoggedIn_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = false, FreeInventorySlots = 100, GearDurabilityPercent = 100 }
        };
        var logger = new MockLogger();
        var guard = new SecurityGuard(provider, logger);

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("未登录", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenInCombat_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = true, IsInCombat = true, FreeInventorySlots = 100, GearDurabilityPercent = 100 }
        };
        var logger = new MockLogger();
        var guard = new SecurityGuard(provider, logger);

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("战斗中", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenInCutscene_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = true, IsInCutscene = true, FreeInventorySlots = 100, GearDurabilityPercent = 100 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("过场动画中", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenDead_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = true, IsDead = true, FreeInventorySlots = 100, GearDurabilityPercent = 100 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("角色已死亡", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenBetweenAreas_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = true, IsBetweenAreas = true, FreeInventorySlots = 100, GearDurabilityPercent = 100 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("正在切换区域", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenInventoryFull_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = true, FreeInventorySlots = 0, GearDurabilityPercent = 100 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("背包已满", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenGearDurabilityLow_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = true, FreeInventorySlots = 100, GearDurabilityPercent = 5 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("装备耐久过低", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenGearDurabilityZero_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = true, FreeInventorySlots = 100, GearDurabilityPercent = 0 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("装备耐久过低", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenGearDurabilityUnavailable_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = true, FreeInventorySlots = 100, GearDurabilityPercent = -1 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("读不到装备耐久", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenAlreadyCrafting_Blocked()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState
            {
                IsLoggedIn = true,
                IsInCrafting = true,
                FreeInventorySlots = 100,
                GearDurabilityPercent = 100,
            }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("正在制作", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_WhenPreparingBetweenCrafts_ReturnsPass()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState
            {
                IsLoggedIn = true,
                IsPreparingToCraft = true,
                IsOccupied = true,
                FreeInventorySlots = 100,
                GearDurabilityPercent = 100,
            }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.True(result.CanProceed, result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_Occupied_NamesTheConditionFlags()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState
            {
                IsLoggedIn = true,
                IsOccupied = true,
                OccupiedDetail = "Occupied39",
                FreeInventorySlots = 100,
                GearDurabilityPercent = 100,
            }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Equal("角色正忙（Occupied39）", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_MultipleBlockers_AllReported()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = false, IsInCombat = true, FreeInventorySlots = 0, GearDurabilityPercent = 100 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());

        var result = guard.CheckCanCraft();

        Assert.False(result.CanProceed);
        Assert.Contains("未登录", result.BlockReason);
        Assert.Contains("战斗中", result.BlockReason);
        Assert.Contains("背包已满", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_CheckCanExecuteOrder_InvalidQuantity_Blocked()
    {
        var provider = new MockGameStateProvider();
        var guard = new SecurityGuard(provider, new MockLogger());
        var order = new Order { ItemId = 50, Quantity = 0 };

        var result = guard.CheckCanExecuteOrder(order);

        Assert.False(result.CanProceed);
        Assert.Contains("数量无效", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_CheckCanExecuteOrder_InvalidItemId_Blocked()
    {
        var provider = new MockGameStateProvider();
        var guard = new SecurityGuard(provider, new MockLogger());
        var order = new Order { ItemId = 0, Quantity = 1 };

        var result = guard.CheckCanExecuteOrder(order);

        Assert.False(result.CanProceed);
        Assert.Contains("物品 ID 无效", result.BlockReason);
    }

    [Fact]
    public void SecurityGuard_CheckCanExecuteOrder_GameStateBlocked_Propagates()
    {
        var provider = new MockGameStateProvider
        {
            State = new GameState { IsLoggedIn = false, FreeInventorySlots = 100, GearDurabilityPercent = 100 }
        };
        var guard = new SecurityGuard(provider, new MockLogger());
        var order = new Order { ItemId = 50, Quantity = 1 };

        var result = guard.CheckCanExecuteOrder(order);

        Assert.False(result.CanProceed);
        Assert.Contains("未登录", result.BlockReason);
    }

    #endregion

    #region EmergencyStop Tests

    [Fact]
    public void EmergencyStop_InitiallyNotTriggered()
    {
        var estop = new EmergencyStop(new MockLogger());
        Assert.False(estop.IsTriggered);
    }

    [Fact]
    public void EmergencyStop_Trigger_SetsIsTriggered()
    {
        var estop = new EmergencyStop(new MockLogger());
        estop.Trigger("test reason");

        Assert.True(estop.IsTriggered);
        Assert.Equal("test reason", estop.TriggerReason);
        Assert.NotNull(estop.TriggeredAt);
    }

    [Fact]
    public void EmergencyStop_TriggerTwice_OnlyFirstCounts()
    {
        var estop = new EmergencyStop(new MockLogger());
        estop.Trigger("first reason");
        var firstTime = estop.TriggeredAt;
        estop.Trigger("second reason");

        Assert.True(estop.IsTriggered);
        Assert.Equal("first reason", estop.TriggerReason);
        Assert.Equal(firstTime, estop.TriggeredAt);
    }

    [Fact]
    public void EmergencyStop_Acknowledge_ResetsState()
    {
        var estop = new EmergencyStop(new MockLogger());
        estop.Trigger("test");
        estop.Acknowledge();

        Assert.False(estop.IsTriggered);
        Assert.Null(estop.TriggerReason);
        Assert.Null(estop.TriggeredAt);
    }

    [Fact]
    public void EmergencyStop_ThrowIfTriggered_WhenNotTriggered_DoesNotThrow()
    {
        var estop = new EmergencyStop(new MockLogger());
        estop.ThrowIfTriggered(); // Should not throw
    }

    [Fact]
    public void EmergencyStop_ThrowIfTriggered_WhenTriggered_ThrowsEmergencyStopException()
    {
        var estop = new EmergencyStop(new MockLogger());
        estop.Trigger("critical error");

        Assert.Throws<EmergencyStopException>(() => estop.ThrowIfTriggered());
    }

    [Fact]
    public void EmergencyStop_Acknowledge_WhenNotTriggered_NoOp()
    {
        var estop = new EmergencyStop(new MockLogger());
        estop.Acknowledge(); // Should not throw or change state
        Assert.False(estop.IsTriggered);
    }

    [Fact]
    public void EmergencyStopException_Message_ContainsReason()
    {
        var ex = new EmergencyStopException("test reason");
        Assert.Contains("test reason", ex.Message);
    }

    #endregion

    #region GameState Tests

    [Fact]
    public void GameState_PreparingToCraft_CanRepresentBetweenCraftState()
    {
        var state = new GameState { IsPreparingToCraft = true };

        Assert.True(state.IsPreparingToCraft);
    }

    [Fact]
    public void GameState_CanCraft_WhenAllConditionsMet_ReturnsTrue()
    {
        var state = new GameState
        {
            IsLoggedIn = true,
            IsInCombat = false,
            IsInCutscene = false,
            IsInDuty = false,
            IsBetweenAreas = false,
            IsDead = false,
            IsGathering = false,
            IsOccupied = false,
            FreeInventorySlots = 100,
            GearDurabilityPercent = 100,
        };

        Assert.True(state.CanCraft);
    }

    [Fact]
    public void GameState_CanCraft_WhenInCombat_ReturnsFalse()
    {
        var state = new GameState { IsLoggedIn = true, IsInCombat = true };
        Assert.False(state.CanCraft);
    }

    [Fact]
    public void GameState_CanCraft_WhenOccupied_ReturnsFalse()
    {
        var state = new GameState { IsLoggedIn = true, IsOccupied = true };
        Assert.False(state.CanCraft);
    }

    [Fact]
    public void GameState_CanCraft_WhenPreparingBetweenCrafts_ReturnsTrue()
    {
        var state = new GameState
        {
            IsLoggedIn = true,
            IsPreparingToCraft = true,
            IsOccupied = true,
            FreeInventorySlots = 100,
            GearDurabilityPercent = 100,
        };

        Assert.True(state.CanCraft);
    }

    #endregion

    #region PluginConfiguration Tests

    [Fact]
    public void PluginConfiguration_DefaultValues_AreSensible()
    {
        var config = new PluginConfiguration();

        Assert.Equal(4, config.Version);
        Assert.True(config.CraftingEnabled);
        Assert.Equal("Standard", config.DefaultSolver);
        Assert.True(config.StopOnLowDurability);
        Assert.Equal(10, config.LowDurabilityThreshold);
        Assert.True(config.StopOnFullInventory);
        Assert.True(config.UseConsumables);
        Assert.Equal(500, config.ActionDelayMs);
        Assert.Equal(3, config.MaxCraftAttempts);
        Assert.False(config.VerboseLogging);
        Assert.True(config.RespectSkipIfEnough);
        Assert.Equal("Ctrl+Shift+Escape", config.EmergencyStopKey);
        Assert.Empty(config.CustomMacros);
    }

    #endregion
}
