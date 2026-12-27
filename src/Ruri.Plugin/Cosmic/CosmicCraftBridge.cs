using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning.Execution;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.Hosting;

/// <summary>Quality targets of the current craft orders, read by the native executor per step.</summary>
internal sealed class CosmicQualityTargets
{
    private readonly ConcurrentDictionary<uint, IReadOnlyList<int>> _byRecipe = new();

    public void Set(uint recipeId, IReadOnlyList<int> targets) => _byRecipe[recipeId] = targets;

    public IReadOnlyList<int> For(PlanStep step) => _byRecipe.TryGetValue(step.RecipeId, out var targets) ? targets : [];
}

/// <summary>
/// Cosmic crafting on ruri's own solver: a dedicated native craft executor (wired to the cosmic
/// recipe notebook) runs one craft step in the background while the cosmic engine polls
/// <see cref="IsBusy"/>. Crafts aim for the first of the request's quality targets the preflight
/// proves (none for leveling, which is completion only). Between crafts it proves, on request, which
/// quality other missions' recipes allow with the current stats.
/// </summary>
internal sealed class CosmicCraftBridge : ICosmicCrafter, IDisposable
{
    private readonly NativeCraftStepExecutor _executor;
    private readonly CosmicQualityTargets _targets;
    private readonly Action<IReadOnlyCollection<uint>> _trackItems;
    private readonly Func<uint, IReadOnlyCollection<uint>> _recipeItems;
    private readonly CraftProofQueue _proofs;
    private readonly Func<CraftProfile, CancellationToken, Task> _prepareConsumables;
    private readonly ILogger _logger;
    private readonly Action<Ruri.Cosmic.Logic.TempActionPlan?> _beginTempActions;
    private CancellationTokenSource? _cts;
    private volatile bool _busy;
    private string? _lastError;

    public CosmicCraftBridge(
        NativeCraftStepExecutor executor,
        CosmicQualityTargets targets,
        Func<(int Craftsmanship, int Control, int Cp)> stats,
        Func<uint, IReadOnlyCollection<uint>> recipeItems,
        Action<IReadOnlyCollection<uint>> trackItems,
        Func<CraftProfile, CancellationToken, Task> prepareConsumables,
        Action<Ruri.Cosmic.Logic.TempActionPlan?> beginTempActions,
        ILogger logger)
    {
        _beginTempActions = beginTempActions;
        _executor = executor;
        _targets = targets;
        _recipeItems = recipeItems;
        _trackItems = trackItems;
        _prepareConsumables = prepareConsumables;
        _logger = logger;
        _proofs = new CraftProofQueue(
            stats,
            () => _busy,
            (request, token) => _executor.ProvenQualityAsync(
                new PlanStep { Type = StepType.Craft, ItemId = request.ItemId, RecipeId = request.RecipeId, Quantity = 1, OutputQuantity = 1 },
                request.QualityTargets,
                token),
            message => _logger.Information("[Cosmic] " + message),
            message => _logger.Warning("[Cosmic] " + message));
    }

    public string? UnavailableReason => _executor.UnavailableReason;

    public bool IsBusy => _busy;

    public string? LastError => Volatile.Read(ref _lastError);

    public bool TryStart(CraftRequest request, out string detail)
    {
        if (_busy)
        {
            detail = "上一次制作仍在进行。";
            return false;
        }

        if (UnavailableReason is { } why)
        {
            detail = why;
            return false;
        }

        _busy = true;
        Volatile.Write(ref _lastError, null);
        var cts = new CancellationTokenSource();
        _cts?.Dispose();
        _cts = cts;
        var token = cts.Token;
        var step = new PlanStep
        {
            Type = StepType.Craft,
            ItemId = request.ItemId,
            RecipeId = request.RecipeId,
            Quantity = request.Count,
            OutputQuantity = request.Count,
            RequireHq = false,
        };
        _targets.Set(request.RecipeId, request.QualityTargets);
        _trackItems(_recipeItems(request.RecipeId));
        _beginTempActions(Ruri.Cosmic.Logic.CraftTempActionPolicy.PlanFor(
            request.TemporaryActionId, request.TemporaryActionMaxUses, request.MaterialMiracleMinStep, request.IsExpert));
        _ = Task.Run(async () =>
        {
            try
            {
                await _prepareConsumables(request.Profile, token).ConfigureAwait(false);
                var result = await _executor.ExecuteAsync(step, token).ConfigureAwait(false);
                if (result.Disposition != PlanStepExecutionDisposition.Completed)
                    Volatile.Write(ref _lastError, $"{result.Disposition}: {result.Detail}");
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _lastError, "已取消。");
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, ex.Message);
                _logger.Error($"[Cosmic] 制作异常：{ex}");
            }
            finally
            {
                _busy = false;
            }
        });
        detail = "已下发。";
        return true;
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public int? ProvenQuality(uint recipeId) => _proofs.ProvenQuality(recipeId);

    public void RequestProofs(IReadOnlyList<CraftProofRequest> requests) => _proofs.Request(requests);

    public void Dispose()
    {
        Stop();
        _proofs.Dispose();
        _cts?.Dispose();
        _cts = null;
    }
}
