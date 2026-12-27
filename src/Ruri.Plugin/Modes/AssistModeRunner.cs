using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Core.Safety;
using Ruri.Planning.Execution;

namespace Ruri.Modes;

public sealed class AssistModeRunner : IOperationModeRunner
{
    private readonly IRecipeProvider _recipeProvider;
    private readonly IGameStateProvider _gameStateProvider;
    private readonly ICraftActionExecutor _actionExecutor;
    private readonly INativeCraftSessionRunner _sessionRunner;
    private readonly EmergencyStop _emergencyStop;

    public AssistModeRunner(
        IRecipeProvider recipeProvider,
        IGameStateProvider gameStateProvider,
        ICraftActionExecutor actionExecutor,
        INativeCraftSessionRunner sessionRunner,
        EmergencyStop emergencyStop)
    {
        _recipeProvider = recipeProvider ?? throw new ArgumentNullException(nameof(recipeProvider));
        _gameStateProvider = gameStateProvider ?? throw new ArgumentNullException(nameof(gameStateProvider));
        _actionExecutor = actionExecutor ?? throw new ArgumentNullException(nameof(actionExecutor));
        _sessionRunner = sessionRunner ?? throw new ArgumentNullException(nameof(sessionRunner));
        _emergencyStop = emergencyStop ?? throw new ArgumentNullException(nameof(emergencyStop));
    }

    public OperationMode Mode => OperationMode.Assist;

    public async Task<OperationModeResult> RunAsync(
        OperationModeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        _emergencyStop.ThrowIfTriggered();

        var snapshot = _actionExecutor.GetCurrentState();
        if (!snapshot.IsAvailable
            || !snapshot.HasUsableStep
            || snapshot.IsPreparingToCraft
            || snapshot.IsComplete
            || snapshot.IsFailed
            || snapshot.IsAborted
            || snapshot.RecipeId is not { } recipeId
            || snapshot.ClassJobId is not { } classJobId
            || snapshot.Bounds is not { } bounds
            || !snapshot.HasCompleteActionResourceState)
        {
            return OperationModeResult.Failed(
                snapshot.ErrorMessage ?? "制作辅助需要先手动开始一次制作。");
        }

        var recipe = _recipeProvider.GetRecipe(recipeId);
        if (recipe is null)
            return OperationModeResult.Failed($"找不到当前制作的配方 {recipeId}。");
        if (recipe.ClassJobId != 0 && recipe.ClassJobId != classJobId)
        {
            return OperationModeResult.Failed(
                $"当前制作的职业 {classJobId} 和配方职业 {recipe.ClassJobId} 不一致。");
        }

        var gameState = _gameStateProvider.GetState();
        if (gameState.CurrentClassJobId != classJobId)
        {
            return OperationModeResult.Failed(
                $"当前制作的职业 {classJobId} 和角色职业 {gameState.CurrentClassJobId} 不一致。");
        }
        if (gameState.Craftsmanship <= 0 || gameState.Control <= 0 || gameState.MaxCraftingPoints <= 0)
            return OperationModeResult.Failed("读不到角色制作属性。");
        if (bounds.MaxDurability != recipe.CraftDurability
            || bounds.MaxProgress != recipe.CraftProgress
            || bounds.MaxQuality != recipe.CraftQualityMax
            || bounds.MaxCP != gameState.MaxCraftingPoints)
        {
            return OperationModeResult.Failed(
                "游戏里的配方数值和配方、当前属性对不上。");
        }

        var craft = new CraftState
        {
            ItemId = recipe.ItemResultId,
            RecipeId = recipeId,
            ClassJobId = classJobId,
            StatCraftsmanship = gameState.Craftsmanship,
            StatControl = gameState.Control,
            StatCP = gameState.MaxCraftingPoints,
            StatLevel = gameState.CurrentLevel,
            UnlockedManipulation = gameState.UnlockedManipulation,
            Specialist = gameState.Specialist,
            CraftLevel = recipe.CraftLevel,
            CraftDurability = bounds.MaxDurability,
            CraftProgress = bounds.MaxProgress,
            CraftQualityMax = bounds.MaxQuality,
            CraftProgressDivider = recipe.CraftProgressDivider,
            CraftProgressModifier = recipe.CraftProgressModifier,
            CraftQualityDivider = recipe.CraftQualityDivider,
            CraftQualityModifier = recipe.CraftQualityModifier,
            CanHq = recipe.CanHq,
            IsExpert = recipe.IsExpert,
            ConditionFlags = recipe.ConditionFlags,
            IsCollectable = recipe.IsCollectable,
            RequiredQuality = recipe.RequiredQuality,
        };

        var result = await _sessionRunner.ExecuteAsync(
            craft,
            _actionExecutor,
            _emergencyStop,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result.Success
            ? OperationModeResult.Completed(
                $"制作辅助完成（会话 {snapshot.SessionId}）。")
            : OperationModeResult.Failed(
                result.ErrorMessage ?? result.Result.ToString());
    }
}
