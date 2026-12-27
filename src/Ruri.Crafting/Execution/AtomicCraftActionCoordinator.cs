using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;

namespace Ruri.Crafting.Execution;

/// <summary>Runs a synchronous callback on the game framework thread.</summary>
public interface ICraftActionExecutionDispatcher
{
    Task<T> InvokeAsync<T>(Func<T> operation, CancellationToken ct = default);
}

/// <summary>
/// Future native boundary used only inside the dispatcher callback. Implementations must capture
/// a fresh snapshot, query current action status, and invoke at most one send primitive.
/// </summary>
public interface ICraftActionExecutionBackend
{
    CraftSnapshot CaptureCurrentState();
    uint GetActionStatus(ResolvedCraftAction action);
    bool TrySend(ResolvedCraftAction action);
}

public interface ILiveCraftExecutionGate
{
    bool IsEnabled { get; }
    string? DisabledReason { get; }

    /// <summary>
    /// Non-blockingly acquires a permit that prevents the gate from being disabled until the
    /// permit is disposed. Implementations must linearize disable and acquisition on one lock.
    /// </summary>
    bool TryAcquireSendLease(out ILiveCraftExecutionLease? lease);
}

/// <summary>A synchronous commit permit held across exactly one send primitive invocation.</summary>
public interface ILiveCraftExecutionLease : IDisposable
{
}

/// <summary>
/// Platform-neutral atomic action coordinator. No production sender is wired in this release;
/// this class defines and tests the one-shot contract required before a future adapter can exist.
/// </summary>
public sealed class AtomicCraftActionCoordinator
{
    private readonly ILiveCraftExecutionGate _gate;
    private readonly ICraftActionExecutionDispatcher _dispatcher;
    private readonly ICraftActionExecutionBackend _backend;
    private readonly ICraftActionResolver _resolver;
    private readonly object _attemptSync = new();
    private readonly HashSet<CraftStateKey> _inFlight = [];
    private readonly HashSet<CraftStateKey> _consumed = [];
    private long _latestConsumedSessionId;

    public AtomicCraftActionCoordinator(
        ILiveCraftExecutionGate gate,
        ICraftActionExecutionDispatcher dispatcher,
        ICraftActionExecutionBackend backend,
        ICraftActionResolver resolver)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    public async Task<CraftActionAttempt> ExecuteAsync(
        CraftActionRequest request,
        CancellationToken ct = default)
    {
        if (!_gate.IsEnabled)
        {
            return CraftActionAttempt.Rejected(
                _gate.DisabledReason ?? "实机技能执行未开启。");
        }

        ct.ThrowIfCancellationRequested();
        var stateKey = new CraftStateKey(
            request.RecipeId,
            request.ClassJobId,
            request.ExpectedSessionId,
            request.ExpectedStepIndex,
            request.ExpectedActionStateFingerprint);
        var reservationError = TryReserve(stateKey);
        if (reservationError != null)
            return CraftActionAttempt.Rejected(reservationError);

        var sendStarted = 0;
        try
        {
            return await _dispatcher.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!_gate.IsEnabled)
                {
                    return CraftActionAttempt.Rejected(
                        _gate.DisabledReason ?? "实机技能执行在发出前被关闭。");
                }

                var snapshot = _backend.CaptureCurrentState();
                var contextError = ValidateContext(request, snapshot);
                if (contextError != null)
                    return CraftActionAttempt.Rejected(contextError);

                if (!_resolver.TryResolveWithFingerprint(
                        request.Action,
                        request.ClassJobId,
                        out var resolution))
                {
                    return CraftActionAttempt.Rejected(
                        $"技能 {request.Action} 在职业 {request.ClassJobId} 下找不到对应的游戏技能。");
                }

                if (!string.Equals(
                        resolution.MappingFingerprint,
                        request.ExpectedMappingFingerprint,
                        StringComparison.Ordinal))
                {
                    return CraftActionAttempt.Rejected(
                        "技能对照表在规划后发生了变化。");
                }

                var metadataError = ValidateResolvedAction(request, resolution.Action);
                if (metadataError != null)
                    return CraftActionAttempt.Rejected(metadataError);

                var status = _backend.GetActionStatus(resolution.Action);
                if (status != 0)
                {
                    return CraftActionAttempt.Rejected(
                        $"游戏提示该技能现在不能用（状态码 {status}）。");
                }

                ct.ThrowIfCancellationRequested();
                if (!_gate.TryAcquireSendLease(out var sendLease) || sendLease == null)
                {
                    return CraftActionAttempt.Rejected(
                        _gate.DisabledReason ?? "实机技能执行在发送前被关闭。");
                }
                using (sendLease)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Interlocked.CompareExchange(ref sendStarted, 1, 0) != 0)
                    {
                        return CraftActionAttempt.Indeterminate(
                            "技能已在发送中，拦下了重复的发送。");
                    }
                    try
                    {
                        return _backend.TrySend(resolution.Action)
                            ? CraftActionAttempt.Sent()
                            : CraftActionAttempt.Indeterminate(
                                "游戏没有接受这个技能，不会重试。");
                    }
                    catch (Exception ex)
                    {
                        return CraftActionAttempt.Indeterminate(
                            $"发送技能时出错（{ex.GetType().Name}），不会重试。");
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref sendStarted) == 0)
        {
            throw;
        }
        catch (Exception ex) when (Volatile.Read(ref sendStarted) != 0)
        {
            return CraftActionAttempt.Indeterminate(
                $"技能发出后结果丢失（{ex.GetType().Name}），不会重试。");
        }
        catch (Exception ex)
        {
            return CraftActionAttempt.Rejected(
                $"发送技能前出错（{ex.GetType().Name}）。");
        }
        finally
        {
            CompleteReservation(stateKey, Volatile.Read(ref sendStarted) != 0);
        }
    }

    private string? TryReserve(CraftStateKey stateKey)
    {
        lock (_attemptSync)
        {
            if (_consumed.Contains(stateKey))
            {
                return "这个制作状态已经发过技能，不会重试。";
            }
            if (stateKey.SessionId < _latestConsumedSessionId)
                return "这个技能请求属于已经结束的制作。";
            if (!_inFlight.Add(stateKey))
                return "这个制作状态已经有技能在发送中。";
            return null;
        }
    }

    private void CompleteReservation(CraftStateKey stateKey, bool consumed)
    {
        lock (_attemptSync)
        {
            _inFlight.Remove(stateKey);
            if (consumed)
            {
                if (stateKey.SessionId > _latestConsumedSessionId)
                {
                    _consumed.RemoveWhere(key => key.SessionId < stateKey.SessionId);
                    _latestConsumedSessionId = stateKey.SessionId;
                }
                if (stateKey.SessionId == _latestConsumedSessionId)
                    _consumed.Add(stateKey);
            }
        }
    }

    private static string? ValidateContext(
        CraftActionRequest request,
        CraftSnapshot snapshot)
    {
        if (!snapshot.IsAvailable)
            return snapshot.ErrorMessage ?? "读不到最新的制作状态。";
        if (snapshot.IsPreparingToCraft)
            return "制作还在准备中。";
        if (!snapshot.IsCrafting || snapshot.Step == null)
            return "当前没有进行中的制作步骤。";
        if (snapshot.IsComplete || snapshot.IsFailed || snapshot.IsAborted)
            return "制作已经结束。";
        if (snapshot.IsActionExecuting)
            return "上一个制作技能还在执行。";
        if (snapshot.IsOccupied)
            return "角色正忙，不能执行技能。";
        if (!snapshot.CanExecuteAction)
            return "当前制作状态不能执行技能。";
        if (!snapshot.HasCompleteActionResourceState)
            return "读不到限次技能的剩余次数。";
        if (!snapshot.HasObservedPreviousAction)
            return "读不到上一个技能。";
        if (snapshot.Bounds == null)
            return "缺少配方数值（进展/品质/耐久上限）。";
        if (snapshot.SessionId <= 0)
            return "制作会话标识缺失。";
        if (snapshot.Step.Index is < 1 or > 101
            || !Enum.IsDefined(snapshot.Step.Condition)
            || !Enum.IsDefined(snapshot.Step.PreviousAction))
        {
            return "制作步骤数据异常。";
        }
        if (snapshot.Bounds.MaxDurability <= 0
            || snapshot.Bounds.MaxProgress <= 0
            || snapshot.Bounds.MaxQuality < 0
            || snapshot.Bounds.MaxCP <= 0
            || snapshot.Step.Durability < 0
            || snapshot.Step.Durability > snapshot.Bounds.MaxDurability
            || snapshot.Step.Progress < 0
            || snapshot.Step.Progress > snapshot.Bounds.MaxProgress
            || snapshot.Step.Quality < 0
            || snapshot.Step.Quality > snapshot.Bounds.MaxQuality
            || snapshot.Step.RemainingCP < 0
            || snapshot.Step.RemainingCP > snapshot.Bounds.MaxCP)
        {
            return "制作数值超出配方范围。";
        }
        if (snapshot.Step.Progress >= snapshot.Bounds.MaxProgress
            || snapshot.Step.Durability <= 0)
        {
            return "制作进行中但数值已到结束状态。";
        }
        if (snapshot.Step.InnerQuietStacks is < 0 or > 10
            || snapshot.Step.WasteNotSteps is < 0 or > 10
            || snapshot.Step.ManipulationSteps is < 0 or > 10
            || snapshot.Step.VenerationSteps is < 0 or > 6
            || snapshot.Step.InnovationSteps is < 0 or > 6
            || snapshot.Step.GreatStridesSteps is < 0 or > 5
            || snapshot.Step.FinalAppraisalSteps is < 0 or > 7
            || snapshot.Step.MuscleMemorySteps is < 0 or > 7
            || snapshot.Step.ExpedienceSteps is < 0 or > 1
            || snapshot.Step.CarefulObservationLeft is < 0 or > 3)
        {
            return "制作增益或资源数值异常。";
        }
        if (snapshot.RecipeId != request.RecipeId)
            return "配方和技能请求不一致。";
        if (snapshot.ClassJobId != request.ClassJobId)
            return "职业和技能请求不一致。";
        if (snapshot.SessionId != request.ExpectedSessionId)
            return "制作会话和技能请求不一致。";
        if (snapshot.Revision != request.ExpectedRevision)
            return "制作状态已刷新，和技能请求不一致。";
        if (snapshot.Step.Index != request.ExpectedStepIndex)
            return "制作步数和技能请求不一致。";
        if (snapshot.Step.Condition != request.ExpectedCondition)
            return "制作状态（球色）和技能请求不一致。";
        if (snapshot.Step.RemainingCP != request.ExpectedRemainingCP)
            return "制作力和技能请求不一致。";
        if (snapshot.Step.PreviousAction != request.ExpectedPreviousAction)
            return "上一个技能和技能请求不一致。";
        if (string.IsNullOrWhiteSpace(request.ExpectedActionStateFingerprint))
            return "技能请求缺少状态校验信息。";
        if (!string.Equals(
                CraftActionStateFingerprint.Compute(snapshot.Step),
                request.ExpectedActionStateFingerprint,
                StringComparison.Ordinal))
        {
            return "制作状态和技能请求不一致。";
        }
        if (string.IsNullOrWhiteSpace(request.ExpectedMappingFingerprint))
            return "技能请求缺少对照表校验信息。";
        if (request.ExpectedSessionId <= 0)
            return "技能请求缺少制作会话标识。";
        if (request.PlayerClassJobLevel is < 1 or > 100)
            return "技能请求里的职业等级无效。";
        if (!Enum.IsDefined(request.ExpectedCondition)
            || !Enum.IsDefined(request.ExpectedPreviousAction))
        {
            return "技能请求里的状态数据无效。";
        }
        if (!Enum.IsDefined(request.Action)
            || request.Action == CraftAction.None
            || !CraftActionCatalog.IsSupported(request.Action)
            || CraftActionCatalog.IsExplicitlyNonSendable(request.Action))
        {
            return $"技能 {request.Action} 不能直接发送。";
        }

        return null;
    }

    private static string? ValidateResolvedAction(
        CraftActionRequest request,
        ResolvedCraftAction action)
    {
        if (action.ActionId == 0 || !Enum.IsDefined(action.Kind))
            return "技能数据无效。";
        if (!CraftActionCatalog.IsExpectedKind(request.Action, action.Kind))
            return "技能类型和技能表对不上。";
        if (action.ClassJobLevel == 0 || action.ClassJobLevel > request.PlayerClassJobLevel)
            return "当前职业等级还不能用这个技能。";
        if (!Enum.IsDefined(action.ResourceCostType)
            || action.ResourceCostType is not (
                GameCraftActionResourceType.None
                or GameCraftActionResourceType.CraftingPoints))
        {
            return "技能消耗数据无效。";
        }
        if (action.Kind == GameCraftActionKind.CraftAction
            && action.ResourceCostType != GameCraftActionResourceType.CraftingPoints)
        {
            return "技能没有声明制作力消耗。";
        }
        if (action.ResourceCostType == GameCraftActionResourceType.None
            && action.ResourceCostValue != 0)
        {
            return "技能有消耗但没写消耗类型。";
        }
        if (action.ResourceCostType == GameCraftActionResourceType.CraftingPoints
            && action.ResourceCostValue > request.ExpectedRemainingCP)
        {
            return "制作力不够用这个技能。";
        }

        return null;
    }

    private readonly record struct CraftStateKey(
        uint RecipeId,
        uint ClassJobId,
        long SessionId,
        int StepIndex,
        string ActionStateFingerprint);
}
