using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Core.Safety;
using Ruri.Crafting.Execution;
using Ruri.Modes;
using Ruri.Planning.Execution;
using Xunit;

namespace Ruri.Tests;

public sealed class AssistModeRunnerTests
{
    [Fact]
    public async Task AssistAttachesToObservedSessionWithoutOpeningRecipe()
    {
        var actionExecutor = new ObservedActionExecutor(ActiveSnapshot());
        var sessionRunner = new RecordingSessionRunner();
        var runner = CreateRunner(actionExecutor, sessionRunner);

        var result = await runner.RunAsync(new OperationModeRequest(""));

        Assert.True(result.Success, result.Detail);
        Assert.Equal(0, actionExecutor.OpenCount);
        Assert.Equal(77u, sessionRunner.Craft?.RecipeId);
        Assert.Equal(9u, sessionRunner.Craft?.ClassJobId);
        Assert.Equal(123, sessionRunner.Craft?.CraftProgress);
    }

    [Fact]
    public async Task AssistRejectsInactiveSessionBeforeCallingRunner()
    {
        var actionExecutor = new ObservedActionExecutor(
            ActiveSnapshot() with { IsCrafting = false });
        var sessionRunner = new RecordingSessionRunner();
        var runner = CreateRunner(actionExecutor, sessionRunner);

        var result = await runner.RunAsync(new OperationModeRequest(""));

        Assert.False(result.Success);
        Assert.Contains("先手动开始", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, actionExecutor.OpenCount);
        Assert.Null(sessionRunner.Craft);
    }

    [Fact]
    public async Task AssistRejectsObservedJobMismatch()
    {
        var actionExecutor = new ObservedActionExecutor(ActiveSnapshot());
        var sessionRunner = new RecordingSessionRunner();
        var runner = CreateRunner(
            actionExecutor,
            sessionRunner,
            ReadyState() with { CurrentClassJobId = 8 });

        var result = await runner.RunAsync(new OperationModeRequest(""));

        Assert.False(result.Success);
        Assert.Contains("职业", result.Detail, StringComparison.Ordinal);
        Assert.Null(sessionRunner.Craft);
    }

    private static AssistModeRunner CreateRunner(
        ObservedActionExecutor actionExecutor,
        RecordingSessionRunner sessionRunner,
        GameState? gameState = null)
    {
        var logger = new NullLogger();
        return new AssistModeRunner(
            new RecipeProvider(),
            new StaticGameStateProvider(gameState ?? ReadyState()),
            actionExecutor,
            sessionRunner,
            new EmergencyStop(logger));
    }

    private sealed class RecordingSessionRunner : INativeCraftSessionRunner
    {
        public CraftState? Craft { get; private set; }

        public Task<CraftExecutionResult> ExecuteAsync(
            CraftState craft,
            ICraftActionExecutor actionExecutor,
            EmergencyStop emergencyStop,
            CancellationToken cancellationToken)
        {
            Craft = craft;
            return Task.FromResult(new CraftExecutionResult
            {
                Success = true,
                Result = CraftResult.SucceededNoQualityReq,
                FinalStep = new StepState { Progress = craft.CraftProgress, Durability = 10 },
            });
        }
    }

    private sealed class ObservedActionExecutor(CraftSnapshot snapshot) : ICraftActionExecutor
    {
        public int OpenCount { get; private set; }
        public bool IsLiveExecutionAvailable => true;
        public string? ActionMappingFingerprint => "test-map";
        public bool IsCraftSessionActive => snapshot.IsCrafting;
        public void SetLiveExecutionEnabled(bool enabled) { }
        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
            => throw new InvalidOperationException("Assist must not switch jobs.");
        public Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
        {
            OpenCount++;
            return Task.FromResult(true);
        }
        public Task<CraftActionAttempt> ExecuteActionAsync(CraftActionRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task CloseCraftSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WaitForActionCompletionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public CraftSnapshot GetCurrentState() => snapshot;
        public Task<CraftSnapshot> WaitForStateChangeAsync(long previousRevision, TimeSpan timeout, CancellationToken ct = default)
            => Task.FromResult(snapshot);
    }

    private sealed class RecipeProvider : IRecipeProvider
    {
        private static readonly CraftRecipe Recipe = new()
        {
            RecipeId = 77,
            ItemResultId = 88,
            ClassJobId = 9,
            CraftLevel = 100,
            CraftDurability = 40,
            CraftProgress = 123,
            CraftQualityMax = 456,
            CraftProgressDivider = 100,
            CraftProgressModifier = 100,
            CraftQualityDivider = 100,
            CraftQualityModifier = 100,
        };
        public CraftRecipe? FindRecipe(uint itemId) => itemId == 88 ? Recipe : null;
        public CraftRecipe? GetRecipe(uint recipeId) => recipeId == 77 ? Recipe : null;
        public bool HasRecipe(uint itemId) => itemId == 88;
    }

    private sealed class StaticGameStateProvider(GameState state) : IGameStateProvider
    {
        public GameState GetState() => state;
    }

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }

    private static GameState ReadyState() => new()
    {
        IsLoggedIn = true,
        IsInCrafting = true,
        CurrentClassJobId = 9,
        CurrentLevel = 100,
        Craftsmanship = 500,
        Control = 500,
        MaxCraftingPoints = 500,
        FreeInventorySlots = 100,
        GearDurabilityPercent = 100,
    };

    private static CraftSnapshot ActiveSnapshot() => new()
    {
        IsAvailable = true,
        IsCrafting = true,
        CanExecuteAction = true,
        RecipeId = 77,
        ClassJobId = 9,
        SessionId = 42,
        Revision = 5,
        Bounds = new CraftObservationBounds
        {
            MaxDurability = 40,
            MaxProgress = 123,
            MaxQuality = 456,
            MaxCP = 500,
        },
        HasCompleteActionResourceState = true,
        Step = new StepState
        {
            Index = 2,
            Durability = 30,
            RemainingCP = 450,
        },
    };
}
