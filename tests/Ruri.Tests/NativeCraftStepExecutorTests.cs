using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Ruri.Crafting.Execution;
using Ruri.Planning.Execution;
using Xunit;

namespace Ruri.Tests;

public sealed class NativeCraftStepExecutorTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task FullBag_BlocksUnlessTheProductsGoElsewhere(bool ignoreFullBag, bool blocked)
    {
        var fixture = new Fixture(ignoreFullBag: ignoreFullBag);
        fixture.GameState.State = fixture.GameState.State with { FreeInventorySlots = 0 };

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(blocked, result.Detail?.Contains("背包已满") ?? false);
    }

    [Theory]
    [InlineData(0, 90)]
    [InlineData(100, 100)]
    public async Task CosmicLive_SkipsOfflineSearchAndKeepsRecipeMinimum(int minimum, int target)
    {
        var fixture = new Fixture(liveMission: true, minimumQuality: minimum, qualityTargets: [target, 70, 50]);
        fixture.Preflight.Decide = _ => CraftPreflightEvaluation.Rejected("timeout");
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);
        var result = await fixture.Executor.ExecuteAsync(fixture.Step);
        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Empty(fixture.Preflight.RequiredQualities);
        var craft = Assert.Single(fixture.Runner.Crafts);
        Assert.Equal(minimum, craft.RequiredQuality);
        Assert.Equal(target, craft.LiveQualityTarget);
    }

    [Fact]
    public async Task CosmicLive_WaitsForMedicineAndReadsUpdatedStatsBeforeOpening()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture(liveMission: true, missionPreparation: ct =>
        {
            entered.TrySetResult();
            return confirmed.Task.WaitAsync(ct);
        });
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);
        var running = fixture.Executor.ExecuteAsync(fixture.Step);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
        fixture.GameState.State = fixture.GameState.State with { MaxCraftingPoints = 776 };
        confirmed.SetResult(null);
        var result = await running;
        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(776, Assert.Single(fixture.Runner.Crafts).StatCP);
    }

    [Fact]
    public async Task CosmicLive_RechecksEachItemAndStopsWhenMedicineIsMissing()
    {
        var checks = 0;
        var fixture = new Fixture(liveMission: true, missionPreparation: _ =>
            Task.FromResult<string?>(++checks == 1 ? null : "缺少魔匠药液 HQ"));
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);
        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });
        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("缺少魔匠药液 HQ", result.Detail);
        Assert.Equal(2, checks);
        Assert.Single(fixture.Runner.Crafts);
    }

    [Fact]
    public async Task CosmicLive_MissingMandatoryQualityDoesNotCountAsSuccess()
    {
        var fixture = new Fixture(liveMission: true, minimumQuality: 100, qualityTargets: [100, 70]);
        fixture.Runner.Results.Enqueue(new CraftExecutionResult { Success = false, Result = CraftResult.FailedMinQuality });
        var result = await fixture.Executor.ExecuteAsync(fixture.Step);
        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Empty(fixture.Preflight.RequiredQualities);
        Assert.Single(fixture.Runner.Crafts);
    }

    [Fact]
    public async Task QualityTargets_UseTheFirstProvenAndDoNotSearchHigherOnesAgain()
    {
        var fixture = new Fixture(qualityTargets: [90, 70, 50]);
        fixture.Preflight.Decide = craft => craft.RequiredQuality > 70
            ? CraftPreflightEvaluation.Rejected("no route")
            : CraftPreflightEvaluation.Ready(0, craft.RequiredQuality, "ok");
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal([70, 70], fixture.Runner.Crafts.Select(craft => craft.RequiredQuality));
        Assert.Equal([90, 70, 70], fixture.Preflight.RequiredQualities);
        Assert.All(fixture.Runner.Crafts, craft => Assert.False(craft.RequireHq));
    }

    [Fact]
    public async Task QualityTargets_BelowLowestRatingStillUsesQualityForBothItems()
    {
        var fixture = new Fixture(qualityTargets: [85, 60, 50]);
        fixture.Preflight.Decide = craft => craft.RequiredQuality > 43
            ? CraftPreflightEvaluation.Rejected("unreachable")
            : CraftPreflightEvaluation.Ready(0, craft.RequiredQuality, "ok");
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal([40, 40], fixture.Runner.Crafts.Select(craft => craft.RequiredQuality));
        Assert.All(fixture.Runner.Crafts, craft => Assert.Equal(85, craft.LiveQualityTarget));
    }

    [Fact]
    public async Task QualityTargets_NoneProvenFallsBackToCompletion()
    {
        var fixture = new Fixture(qualityTargets: [90, 70]);
        fixture.Preflight.Decide = craft => craft.RequiredQuality > 0
            ? CraftPreflightEvaluation.Rejected("no route")
            : CraftPreflightEvaluation.Ready(0, 0, "ok");
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.All(fixture.Runner.Crafts, craft => Assert.Equal(0, craft.RequiredQuality));
        Assert.Equal([90, 70, 63, 56, 45, 31, 17, 7, 0, 90, 70, 63, 56, 45, 31, 17, 7, 0], fixture.Preflight.RequiredQualities);
    }

    [Fact]
    public async Task QualityTargets_RouteLostMidCraftContinuesTheSameSynthesisLower()
    {
        var fixture = new Fixture(qualityTargets: [90, 70]);
        fixture.ActionExecutor.IsCraftSessionActive = true;
        fixture.Runner.Results.Enqueue(LostRoute());
        fixture.Runner.Results.Enqueue(LostRoute());
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal([90, 70, 63], fixture.Runner.Crafts.Select(craft => craft.RequiredQuality));
    }

    [Fact]
    public async Task QualityTargets_UnconfirmedActionIsNeverContinued()
    {
        var fixture = new Fixture(qualityTargets: [90, 70]);
        fixture.ActionExecutor.IsCraftSessionActive = true;
        fixture.Runner.Results.Enqueue(new CraftExecutionResult
        {
            Success = false,
            Result = CraftResult.Cancelled,
            ErrorMessage = "等待制作进入下一步超时",
        });

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Equal(1, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task ProvenQuality_ReportsTheBestTargetOnlyForTheCurrentJob()
    {
        var fixture = new Fixture();
        fixture.Preflight.Decide = craft => craft.RequiredQuality > 70
            ? CraftPreflightEvaluation.Rejected("no route")
            : CraftPreflightEvaluation.Ready(0, craft.RequiredQuality, "ok");
        Assert.Equal(70, await fixture.Executor.ProvenQualityAsync(fixture.Step, [90, 70, 50], default));
        Assert.Equal(58, await fixture.Executor.ProvenQualityAsync(fixture.Step, [90], default));
        fixture.Preflight.Decide = _ => CraftPreflightEvaluation.Rejected("no route");
        Assert.Equal(-1, await fixture.Executor.ProvenQualityAsync(fixture.Step, [90], default));
        fixture.GameState.State = fixture.GameState.State with { CurrentClassJobId = 14 };
        Assert.Null(await fixture.Executor.ProvenQualityAsync(fixture.Step, [90], default));
    }

    private static CraftExecutionResult LostRoute() => new()
    {
        Success = false,
        Result = CraftResult.Cancelled,
        ErrorMessage = "第 9 步求解失败：找不到路线",
    };

    [Fact]
    public async Task CraftingFlagOfAnotherJob_IsNeverTakenOver()
    {
        var fixture = new Fixture();
        fixture.GameState.State = fixture.GameState.State with { IsInCrafting = true, IsPreparingToCraft = false, CurrentClassJobId = 14 };

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Contains("正在制作", result.Detail);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
    }

    [Fact]
    public async Task UnavailableMappingReportsCauseBeforeNavigationAndRechecksAfterRecovery()
    {
        var locationCalls = 0;
        var fixture = new Fixture(prepareCraftingLocation: (_, _) =>
        {
            locationCalls++;
            return Task.FromResult(true);
        });
        fixture.ActionExecutor.IsLiveExecutionAvailable = false;
        fixture.ActionExecutor.LiveExecutionUnavailableReason = "技能表初始化失败：100451";

        Assert.Equal("技能表初始化失败：100451", fixture.Executor.UnavailableReason);
        var blocked = await fixture.Executor.ExecuteAsync(fixture.Step);
        Assert.Equal(PlanStepExecutionDisposition.Rejected, blocked.Disposition);
        Assert.Equal(fixture.Executor.UnavailableReason, blocked.Detail);
        Assert.Equal(0, locationCalls);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);

        fixture.ActionExecutor.IsLiveExecutionAvailable = true;
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);
        Assert.Null(fixture.Executor.UnavailableReason);
        var recovered = await fixture.Executor.ExecuteAsync(fixture.Step);
        Assert.Equal(PlanStepExecutionDisposition.Completed, recovered.Disposition);
        Assert.Equal(1, locationCalls);
        Assert.Equal(1, fixture.ActionExecutor.OpenCount);
    }

    [Fact]
    public async Task ExecuteAsync_RepeatsCraftCountAndSelectsHqMaterials()
    {
        var fixture = new Fixture(requireHq: true, amountResult: 3);
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 3, hq: 3);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(1, fixture.ActionExecutor.OpenCount);
        Assert.Equal(1, fixture.ActionExecutor.ContinueCount);
        Assert.All(fixture.ActionExecutor.HqPreferences, Assert.True);
        Assert.Equal(2, fixture.Runner.CallCount);
        Assert.Equal((6, 6), fixture.Inventory.Counts[50]);
        Assert.Equal(1, fixture.ActionExecutor.CloseCount);
        Assert.Equal(2, fixture.History.Entries.Count);
        Assert.All(fixture.History.Entries, entry => Assert.Equal(ProductionHistoryQuality.Hq, entry.Quality));
    }

    [Fact]
    public async Task ExecuteAsync_KeepsNativeSessionOpenBetweenRepeatedCrafts()
    {
        var fixture = new Fixture(amountResult: 3);
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 3, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(1, fixture.ActionExecutor.OpenCount);
        Assert.Equal(1, fixture.ActionExecutor.ContinueCount);
        Assert.Equal([false, true], fixture.Runner.CloseSessionOnSuccess);
    }

    [Fact]
    public async Task ExecuteAsync_ReportsEachInventoryConfirmedCraftOutput()
    {
        var outputs = new List<(uint ItemId, int Total, int Hq)>();
        var fixture = new Fixture(
            amountResult: 3,
            onCraftOutput: (itemId, total, hq) => outputs.Add((itemId, total, hq)));
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 3, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal([(50u, 3, 0), (50u, 3, 0)], outputs);
    }

    [Fact]
    public async Task ExecuteAsync_RetriesBetweenCraftSessionOpenWithoutClosingThePlanEarly()
    {
        var fixture = new Fixture(requireHq: true, amountResult: 3);
        fixture.ActionExecutor.OpenResults.Enqueue(true);
        fixture.ActionExecutor.OpenResults.Enqueue(false);
        fixture.ActionExecutor.OpenResults.Enqueue(true);
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 3, hq: 3);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(1, fixture.ActionExecutor.OpenCount);
        Assert.Equal(1, fixture.ActionExecutor.ContinueCount);
        Assert.Equal(2, fixture.Runner.CallCount);
        Assert.Equal((6, 6), fixture.Inventory.Counts[50]);
        Assert.Equal(1, fixture.ActionExecutor.CloseCount);
    }

    [Fact]
    public async Task ExecuteAsync_FallsBackToFullOpenWhenContinuationCannotReuseRecipeNote()
    {
        var fixture = new Fixture(amountResult: 3);
        fixture.ActionExecutor.ContinueResults.Enqueue(false);
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 3, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(2, fixture.ActionExecutor.OpenCount);
        Assert.Equal(1, fixture.ActionExecutor.ContinueCount);
    }

    [Fact]
    public async Task ExecuteAsync_SwitchesToRecipeJobBeforeOpeningSession()
    {
        var fixture = new Fixture(currentJob: 8, recipeJob: 9);
        fixture.ActionExecutor.OnEnsureClassJob = job => fixture.GameState.State = ReadyState(job);
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(9u, fixture.ActionExecutor.EnsureClassJobRequested);
        Assert.Equal(1, fixture.ActionExecutor.OpenCount);
    }

    [Fact]
    public async Task RequiredTool_IsWornAfterTheJobSwitch_AndRefusalStartsNothing()
    {
        var order = new List<string>();
        var fixture = new Fixture(currentJob: 8, recipeJob: 9, requiredItem: 38716, wearRequiredItem: (recipe, _) =>
        {
            order.Add($"wear {recipe.RequiredItemId}");
            return Task.FromResult<string?>(null);
        });
        fixture.ActionExecutor.OnEnsureClassJob = job =>
        {
            order.Add("switch");
            fixture.GameState.State = ReadyState(job);
        };
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);
        Assert.Equal(PlanStepExecutionDisposition.Completed, (await fixture.Executor.ExecuteAsync(fixture.Step)).Disposition);
        Assert.Equal(["switch", "wear 38716"], order);

        var refused = new Fixture(requiredItem: 38716, wearRequiredItem: (_, _) => Task.FromResult<string?>("没能装备"));
        var result = await refused.Executor.ExecuteAsync(refused.Step);
        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("没能装备", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, refused.ActionExecutor.OpenCount);

        // Ordinary recipes ask for nothing.
        var plain = new Fixture(wearRequiredItem: (_, _) => throw new InvalidOperationException());
        plain.Runner.OnSuccess = () => plain.Inventory.Add(50, 1, 0);
        Assert.Equal(PlanStepExecutionDisposition.Completed, (await plain.Executor.ExecuteAsync(plain.Step)).Disposition);
    }

    [Fact]
    public async Task ExecuteAsync_FailedJobSwitchDoesNotOpenSession()
    {
        var fixture = new Fixture(currentJob: 8, recipeJob: 9);
        fixture.ActionExecutor.EnsureClassJobResult = false;

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("切换职业", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
    }

    [Fact]
    public async Task ExecuteAsync_PreparesConsumablesAfterJobSwitchAndSolvesWithRefreshedStats()
    {
        var fixture = new Fixture(currentJob: 8, recipeJob: 9, useConsumables: true);
        fixture.ActionExecutor.OnEnsureClassJob = job => fixture.GameState.State = ReadyState(job);
        fixture.Consumables.OnPrepare = () => fixture.GameState.State = ReadyState(9) with
        {
            Craftsmanship = 580,
            Control = 601,
            MaxCraftingPoints = 523,
        };
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(1, fixture.Consumables.CallCount);
        Assert.Equal(9u, fixture.Consumables.Requests[0].ClassJobId);
        var craft = Assert.Single(fixture.Runner.Crafts);
        Assert.Equal(580, craft.StatCraftsmanship);
        Assert.Equal(601, craft.StatControl);
        Assert.Equal(523, craft.StatCP);
    }

    [Fact]
    public async Task ExecuteAsync_WaitsForTheCraftingStatsAfterAJobSwitch()
    {
        // User report 2026-11-25: right after the switch the attributes are still the combat job's (0).
        var fixture = new Fixture(currentJob: 8, recipeJob: 9);
        var reads = 0;
        fixture.ActionExecutor.OnEnsureClassJob = job => fixture.GameState.State = ReadyState(job) with { Craftsmanship = 0, Control = 0, MaxCraftingPoints = 0 };
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);
        _ = Task.Run(async () =>
        {
            while (fixture.GameState.State.CurrentClassJobId != 9)
                await Task.Delay(20);
            await Task.Delay(500);
            reads++;
            fixture.GameState.State = ReadyState(9);
        });

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(1, reads);
        Assert.Equal(500, Assert.Single(fixture.Runner.Crafts).StatCraftsmanship);
    }

    [Fact]
    public async Task ExecuteAsync_JobWithoutGearSaysWhatIsMissing()
    {
        var fixture = new Fixture();
        fixture.GameState.State = fixture.GameState.State with { Craftsmanship = 0, Control = 0 };

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("作业精度、加工精度是 0", result.Detail, StringComparison.Ordinal);
        Assert.Contains("主工具", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
    }

    [Fact]
    public async Task ExecuteAsync_ReportsTheOutputEatenAsFood()
    {
        // 2026-11-29: making 椒麻鳗鱼 HQ while eating 椒麻鳗鱼 HQ; the order check saw +2 for 3 made.
        var fixture = new Fixture(useConsumables: true);
        fixture.Inventory.Add(50, 5, 0);
        fixture.Consumables.OnPrepare = () => fixture.Inventory.Add(50, -1, 0);
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(fixture.Step.Quantity, result.OutputSpent);
        Assert.Contains("当作食物", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ConsumablePreparationFailureDoesNotOpenCraftSession()
    {
        var fixture = new Fixture(useConsumables: true);
        fixture.Consumables.Result = CraftingConsumablePreparationResult.Failed(
            "medicine use was not confirmed");

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("medicine", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
        Assert.Equal(0, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_InfeasibleNqPreflightDoesNotOpenCraftSession()
    {
        var fixture = new Fixture(requireHq: false);
        fixture.Preflight.Result = CraftPreflightEvaluation.Rejected("progress is unreachable");
        var result = await fixture.Executor.ExecuteAsync(fixture.Step);
        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("progress is unreachable", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
        Assert.Equal(0, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_InfeasibleHqPreflightDoesNotOpenCraftSession()
    {
        var fixture = new Fixture(requireHq: true);
        fixture.Preflight.Result = CraftPreflightEvaluation.Rejected(
            "projected quality 70/100");

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("70/100", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
        Assert.Equal(0, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_InventoryBaselineIsCapturedAfterConsumableUse()
    {
        var fixture = new Fixture(useConsumables: true);
        fixture.Inventory.Add(50, total: 1, hq: 0);
        fixture.Consumables.OnPrepare = () => fixture.Inventory.Add(50, total: -1, hq: 0);
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal((1, 0), fixture.Inventory.Counts[50]);
    }

    [Fact]
    public async Task ExecuteAsync_RetriesObservedDurabilityFailureWithinBudget()
    {
        var fixture = new Fixture();
        fixture.Runner.Results.Enqueue(Failed(CraftResult.FailedDurability));
        fixture.Runner.Results.Enqueue(Succeeded());
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(2, fixture.ActionExecutor.OpenCount);
        Assert.Equal(2, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_MissingInventoryIncreaseIsIndeterminate()
    {
        var fixture = new Fixture();

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Indeterminate, result.Disposition);
        Assert.Contains("实际增加", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture();
        fixture.Runner.OnRun = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Executor.ExecuteAsync(fixture.Step, cancellation.Token));
    }

    [Fact]
    public async Task ExecuteAsync_PreparesPrivateEstateOnlyOnceForRepeatedCrafts()
    {
        var prepareCalls = 0;
        var fixture = new Fixture(
            prepareCraftingLocation: (_, _) =>
            {
                prepareCalls++;
                return Task.FromResult(true);
            });
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(1, prepareCalls);
        Assert.Equal(1, fixture.ActionExecutor.OpenCount);
        Assert.Equal(1, fixture.ActionExecutor.ContinueCount);
    }

    [Fact]
    public async Task ExecuteAsync_PreparationFailureBlocksCraftSession()
    {
        var fixture = new Fixture(prepareCraftingLocation: (_, _) => Task.FromResult(false));

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("制作地点", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
    }

    [Fact]
    public async Task ExecuteAsync_TakingOverALeftoverSynthesisNeitherTravelsNorJudgesItFromItsStart()
    {
        var prepareCalls = 0;
        var fixture = new Fixture(prepareCraftingLocation: (_, _) =>
        {
            prepareCalls++;
            return Task.FromResult(false);
        });
        fixture.GameState.State = fixture.GameState.State with { IsInCrafting = true };
        fixture.Preflight.Result = CraftPreflightEvaluation.Rejected("材料不足");
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, 1, 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(0, prepareCalls);
        Assert.Equal(1, fixture.Runner.CallCount);

        fixture.GameState.State = fixture.GameState.State with { IsInCrafting = false };
        result = await fixture.Executor.ExecuteAsync(fixture.Step);
        Assert.Equal(1, prepareCalls);
        Assert.Contains("制作地点", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Collectable_TargetsHighestTierThePreflightCanGuarantee_AndNeverRetriesHigherTiers()
    {
        // Tiers 400 / 550 / 700 quality (collectability 40 / 55 / 70); only <= 550 is provable.
        var fixture = new Fixture(collectableTiers: [400, 550, 700]);
        fixture.Preflight.Decide = craft => craft.RequiredQuality <= 550
            ? CraftPreflightEvaluation.Ready(0, craft.RequiredQuality, "ok")
            : CraftPreflightEvaluation.Rejected("tier out of reach");
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        // First craft: 700 rejected, 550 accepted. Second craft starts at the accepted tier.
        Assert.Equal([700, 550, 550], fixture.Preflight.RequiredQualities);
        Assert.All(fixture.Runner.Crafts, craft => Assert.Equal(550, craft.RequiredQuality));
    }

    [Fact]
    public async Task Collectable_LowestPreference_TargetsOnlyTheLowestTier()
    {
        var fixture = new Fixture(
            collectableTiers: [400, 550, 700],
            tierPreference: () => CollectableTierPreference.Lowest);
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal([400], fixture.Preflight.RequiredQualities);
        Assert.Equal(400, Assert.Single(fixture.Runner.Crafts).RequiredQuality);
    }

    [Fact]
    public async Task Collectable_WithNoGuaranteedTier_IsRejectedBeforeOpeningTheCraft()
    {
        var fixture = new Fixture(collectableTiers: [400, 550]);
        fixture.Preflight.Decide = _ => CraftPreflightEvaluation.Rejected("tier out of reach");

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("收藏价值", result.Detail);
        Assert.Equal([550, 400], fixture.Preflight.RequiredQualities);
        Assert.Equal(0, fixture.ActionExecutor.OpenCount);
        Assert.Equal(0, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task BelowGoalFinish_ThatStillRolledHq_CountsAsTheCraft()
    {
        // An HQ goal finished as NQ can still roll HQ in game; the inventory decides.
        var fixture = new Fixture(requireHq: true);
        fixture.Runner.Results.Enqueue(new CraftExecutionResult
        {
            Success = false,
            Result = CraftResult.FailedMinQuality,
            ErrorMessage = "HQ quality could not be guaranteed; finished as NQ to keep the materials.",
        });
        fixture.Runner.OnRun = () => fixture.Inventory.Add(50, total: 1, hq: 1);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(1, fixture.Runner.CallCount);
        Assert.Single(fixture.History.Entries);
        Assert.Equal(ProductionHistoryQuality.Hq, fixture.History.Entries[0].Quality);
    }

    [Fact]
    public async Task BelowGoalNqFinish_RecordsTheItemClosesTheSessionAndStopsWithoutRetrying()
    {
        var fixture = new Fixture(requireHq: true);
        fixture.Runner.Results.Enqueue(new CraftExecutionResult
        {
            Success = false,
            Result = CraftResult.FailedMinQuality,
            ErrorMessage = "HQ quality could not be guaranteed; finished as NQ to keep the materials.",
        });
        fixture.Runner.OnRun = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("品质没达标", result.Detail);
        Assert.Contains("finished as NQ", result.Detail);
        Assert.Equal(1, fixture.Runner.CallCount);
        Assert.Single(fixture.History.Entries);
        Assert.Equal(ProductionHistoryQuality.Nq, fixture.History.Entries[0].Quality);
        Assert.Equal(1, fixture.ActionExecutor.CloseCount);
    }

    [Fact]
    public async Task NonCollectableOrder_IgnoresCollectableTiers()
    {
        var fixture = new Fixture();
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal([0], fixture.Preflight.RequiredQualities);
    }

    [Fact]
    public async Task GearWornDownMidStep_IsRepairedBetweenCraftsInsteadOfBlocking()
    {
        var repairs = 0;
        Fixture fixture = null!;
        fixture = new Fixture(
            gearNeedsRepair: state => state.GearDurabilityPercent <= 20,
            repairGear: _ =>
            {
                repairs++;
                fixture.GameState.State = fixture.GameState.State with { GearDurabilityPercent = 100 };
                return Task.FromResult<string?>(null);
            });
        fixture.Runner.OnSuccess = () =>
        {
            fixture.Inventory.Add(50, total: 1, hq: 0);
            fixture.GameState.State = fixture.GameState.State with { GearDurabilityPercent = 5 };
        };

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 3 });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(3, fixture.Runner.CallCount);
        Assert.Equal(2, repairs);
    }

    [Fact]
    public async Task GearBelowThresholdAtStepStart_IsRepairedBeforeSafetyCheck()
    {
        var repairs = 0;
        Fixture fixture = null!;
        fixture = new Fixture(
            gearNeedsRepair: state => state.GearDurabilityPercent <= 20,
            repairGear: _ =>
            {
                repairs++;
                fixture.GameState.State = fixture.GameState.State with { GearDurabilityPercent = 100 };
                return Task.FromResult<string?>(null);
            });
        fixture.GameState.State = fixture.GameState.State with { GearDurabilityPercent = 4 };
        fixture.Runner.OnSuccess = () => fixture.Inventory.Add(50, total: 1, hq: 0);

        var result = await fixture.Executor.ExecuteAsync(fixture.Step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(1, repairs);
    }

    [Fact]
    public async Task FailedRepairBetweenCrafts_RejectsWithRepairReason()
    {
        Fixture fixture = null!;
        fixture = new Fixture(
            gearNeedsRepair: state => state.GearDurabilityPercent <= 20,
            repairGear: _ => Task.FromResult<string?>("no dark matter"));
        fixture.Runner.OnSuccess = () =>
        {
            fixture.Inventory.Add(50, total: 1, hq: 0);
            fixture.GameState.State = fixture.GameState.State with { GearDurabilityPercent = 5 };
        };

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 3 });

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("做第 2/3 个前自动修理失败", result.Detail);
        Assert.Contains("no dark matter", result.Detail);
        Assert.Equal(1, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task GearWornDownMidStep_WithoutAutoRepair_StillBlocksAtSafetyFloor()
    {
        var fixture = new Fixture();
        fixture.Runner.OnSuccess = () =>
        {
            fixture.Inventory.Add(50, total: 1, hq: 0);
            fixture.GameState.State = fixture.GameState.State with { GearDurabilityPercent = 5 };
        };

        var result = await fixture.Executor.ExecuteAsync(fixture.Step with { Quantity = 2 });

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains("装备耐久过低", result.Detail);
    }

    private sealed class Fixture
    {
        public Fixture(
            bool requireHq = false,
            int amountResult = 1,
            uint currentJob = 8,
            uint recipeJob = 8,
            bool useConsumables = false,
            Func<int, CancellationToken, Task<bool>>? prepareCraftingLocation = null,
            Action<uint, int, int>? onCraftOutput = null,
            IReadOnlyList<int>? collectableTiers = null,
            Func<CollectableTierPreference>? tierPreference = null,
            Func<GameState, bool>? gearNeedsRepair = null,
            Func<CancellationToken, Task<string?>>? repairGear = null,
            bool ignoreFullBag = false,
            bool liveMission = false,
            Func<CancellationToken, Task<string?>>? missionPreparation = null,
            int minimumQuality = 0,
            IReadOnlyList<int>? qualityTargets = null,
            uint requiredItem = 0,
            Func<CraftRecipe, CancellationToken, Task<string?>>? wearRequiredItem = null)
        {
            Inventory = new MutableInventoryProvider();
            GameState = new MutableGameStateProvider { State = ReadyState(currentJob) };
            ActionExecutor = new RecordingActionExecutor();
            Consumables = new RecordingConsumableService();
            Preflight = new RecordingPreflightEvaluator();
            Runner = new FakeSessionRunner();
            History = new RecordingHistoryStore();
            var logger = new NullLogger();
            Executor = new NativeCraftStepExecutor(
                new StubRecipeProvider(Recipe(recipeJob, amountResult) with
                {
                    CollectableQualityTiers = collectableTiers ?? Array.Empty<int>(),
                    RequiredItemId = requiredItem,
                    RequiredQuality = minimumQuality,
                }),
                Inventory,
                GameState,
                new SecurityGuard(GameState, logger),
                new EmergencyStop(logger),
                ActionExecutor,
                Runner,
                logger,
                NativeCraftExecutionOptions.Immediate with
                {
                    IgnoreFullBag = ignoreFullBag,
                    UseLiveMissionSolver = liveMission,
                    PrepareMissionConsumables = missionPreparation,
                    QualityTargets = qualityTargets is null ? null : _ => qualityTargets,
                },
                Consumables,
                () => useConsumables,
                Preflight,
                prepareCraftingLocation,
                historyStore: History,
                itemName: _ => "Test item",
                onCraftOutput: onCraftOutput,
                collectableTierPreference: tierPreference,
                gearNeedsRepair: gearNeedsRepair,
                repairGear: repairGear,
                wearRequiredItem: wearRequiredItem);
            Step = new PlanStep
            {
                Type = StepType.Craft,
                ItemId = 50,
                RecipeId = 5,
                Quantity = 1,
                OutputQuantity = amountResult,
                RequireHq = requireHq,
                Collectable = collectableTiers is not null,
            };
        }

        public MutableInventoryProvider Inventory { get; }
        public MutableGameStateProvider GameState { get; }
        public RecordingActionExecutor ActionExecutor { get; }
        public RecordingConsumableService Consumables { get; }
        public RecordingPreflightEvaluator Preflight { get; }
        public FakeSessionRunner Runner { get; }
        public RecordingHistoryStore History { get; }
        public NativeCraftStepExecutor Executor { get; }
        public PlanStep Step { get; }
    }

    private sealed class FakeSessionRunner : INativeCraftSessionRunner
    {
        public Queue<CraftExecutionResult> Results { get; } = new();
        public Action? OnRun { get; set; }
        public Action? OnSuccess { get; set; }
        public int CallCount { get; private set; }
        public List<CraftState> Crafts { get; } = [];
        public List<bool> CloseSessionOnSuccess { get; } = [];

        public Task<CraftExecutionResult> ExecuteAsync(
            CraftState craft,
            ICraftActionExecutor actionExecutor,
            EmergencyStop emergencyStop,
            CancellationToken cancellationToken)
            => ExecuteAsync(craft, actionExecutor, emergencyStop, closeSessionOnSuccess: true, cancellationToken);

        public Task<CraftExecutionResult> ExecuteAsync(
            CraftState craft,
            ICraftActionExecutor actionExecutor,
            EmergencyStop emergencyStop,
            bool closeSessionOnSuccess,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Crafts.Add(craft);
            CloseSessionOnSuccess.Add(closeSessionOnSuccess);
            OnRun?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            var result = Results.TryDequeue(out var queued) ? queued : Succeeded();
            if (result.Success)
            {
                OnSuccess?.Invoke();
            }
            return Task.FromResult(result);
        }
    }

    private sealed class RecordingConsumableService : ICraftingConsumableService
    {
        public int CallCount { get; private set; }
        public List<CraftingConsumablePreparationRequest> Requests { get; } = [];
        public Action? OnPrepare { get; set; }
        public CraftingConsumablePreparationResult Result { get; set; }
            = CraftingConsumablePreparationResult.Ready("test consumables ready");

        public Task<CraftingConsumablePreparationResult> PrepareAsync(
            CraftingConsumablePreparationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            Requests.Add(request);
            OnPrepare?.Invoke();
            return Task.FromResult(Result);
        }
    }

    private sealed class RecordingPreflightEvaluator : ICraftPreflightEvaluator
    {
        public CraftPreflightEvaluation Result { get; set; }
            = CraftPreflightEvaluation.Ready(100, 100, "test preflight ready");
        public List<int> StartingQualities { get; } = [];
        public List<int> RequiredQualities { get; } = [];
        public Func<CraftState, CraftPreflightEvaluation>? Decide { get; set; }

        public Task<CraftPreflightEvaluation> EvaluateAsync(
            CraftState craft,
            int startingQuality,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StartingQualities.Add(startingQuality);
            RequiredQualities.Add(craft.RequiredQuality);
            return Task.FromResult(Decide?.Invoke(craft) ?? Result);
        }
    }

    private sealed class RecordingActionExecutor : ICraftActionExecutor
    {
        public bool EnsureClassJobResult { get; set; } = true;
        public Action<uint>? OnEnsureClassJob { get; set; }
        public uint? EnsureClassJobRequested { get; private set; }
        public int OpenCount { get; private set; }
        public int ContinueCount { get; private set; }
        public int CloseCount { get; private set; }
        public Queue<bool> OpenResults { get; } = new();
        public Queue<bool> ContinueResults { get; } = new();
        public List<bool> HqPreferences { get; } = [];
        public bool IsLiveExecutionAvailable { get; set; } = true;
        public string? LiveExecutionUnavailableReason { get; set; }
        public string? ActionMappingFingerprint => "test-map";
        public bool IsCraftSessionActive { get; set; }

        public void SetLiveExecutionEnabled(bool enabled) { }

        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
        {
            EnsureClassJobRequested = classJobId;
            OnEnsureClassJob?.Invoke(classJobId);
            return Task.FromResult(EnsureClassJobResult);
        }

        public Task<bool> OpenCraftSessionAsync(
            uint recipeId,
            bool preferHqMaterials = false,
            CancellationToken ct = default)
        {
            OpenCount++;
            HqPreferences.Add(preferHqMaterials);
            return Task.FromResult(OpenResults.TryDequeue(out var result) ? result : true);
        }

        public Task<bool> ContinueCraftSessionAsync(
            uint recipeId,
            bool preferHqMaterials = false,
            CancellationToken ct = default)
        {
            ContinueCount++;
            return Task.FromResult(ContinueResults.TryDequeue(out var result) ? result : true);
        }

        public Task<CraftActionAttempt> ExecuteActionAsync(CraftActionRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task CloseCraftSessionAsync(CancellationToken ct = default)
        {
            CloseCount++;
            return Task.CompletedTask;
        }
        public Task WaitForActionCompletionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public CraftSnapshot GetCurrentState() => throw new NotSupportedException();
        public Task<CraftSnapshot> WaitForStateChangeAsync(long previousRevision, TimeSpan timeout, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class MutableInventoryProvider : IInventoryProvider
    {
        public Dictionary<uint, (int Total, int Hq)> Counts { get; } = [];

        public void Add(uint itemId, int total, int hq)
        {
            Counts.TryGetValue(itemId, out var current);
            Counts[itemId] = (current.Total + total, current.Hq + hq);
        }

        public InventorySnapshot GetSnapshot() => new()
        {
            Items = new Dictionary<uint, (int Total, int Hq)>(Counts),
            EmptySlots = 100,
        };
    }

    private sealed class RecordingHistoryStore : IProductionHistoryStore
    {
        public List<ProductionHistoryEntry> Entries { get; } = [];
        public IReadOnlyList<ProductionHistoryEntry> Query(ProductionHistoryQuery? query = null) => Entries;
        public long TotalKnownGilCost(ProductionHistoryQuery? query = null) => Entries.Sum(e => e.GilCost ?? 0);
        public void Append(ProductionHistoryEntry entry) => Entries.Add(entry);
        public void Clear() => Entries.Clear();
    }

    private sealed class MutableGameStateProvider : IGameStateProvider
    {
        public GameState State { get; set; } = new();
        public GameState GetState() => State;
    }

    private sealed class StubRecipeProvider(CraftRecipe recipe) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => itemId == recipe.ItemResultId ? recipe : null;
        public CraftRecipe? GetRecipe(uint recipeId) => recipeId == recipe.RecipeId ? recipe : null;
        public bool HasRecipe(uint itemId) => itemId == recipe.ItemResultId;
    }

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
    }

    private static CraftRecipe Recipe(uint classJobId, int amountResult) => new()
    {
        RecipeId = 5,
        ItemResultId = 50,
        AmountResult = amountResult,
        ClassJobId = classJobId,
        CraftLevel = 1,
        CraftDurability = 40,
        CraftProgress = 100,
        CraftQualityMax = 100,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
    };

    private static GameState ReadyState(uint classJobId) => new()
    {
        IsLoggedIn = true,
        CurrentClassJobId = classJobId,
        CurrentLevel = 100,
        Craftsmanship = 500,
        Control = 500,
        MaxCraftingPoints = 500,
        FreeInventorySlots = 100,
        GearDurabilityPercent = 100,
        UnlockedManipulation = true,
    };

    private static CraftExecutionResult Succeeded() => new()
    {
        Success = true,
        Result = CraftResult.SucceededMaxQuality,
        FinalStep = new StepState { Progress = 100, Quality = 100, Durability = 10 },
    };

    private static CraftExecutionResult Failed(CraftResult result) => new()
    {
        Success = false,
        Result = result,
        ErrorMessage = result.ToString(),
        FinalStep = new StepState { Durability = 0 },
    };
}
