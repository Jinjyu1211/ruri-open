using System;

namespace Ruri.Core.Crafting;

/// <summary>
/// Validates raw observations, preserves session identity, and assigns monotonic revisions.
/// This class is deliberately platform-neutral so lifecycle and failure behavior can be tested
/// without a game client.
/// </summary>
public sealed class CraftObservationStateMachine
{
    private const int MaximumObservedStep = 101;

    private static readonly CraftSnapshot IdleSnapshot = new() { IsAvailable = true };
    private static readonly CraftSnapshot IdlePreparingSnapshot = new()
    {
        IsAvailable = true,
        IsPreparingToCraft = true,
    };

    private CraftSnapshot _current = CraftSnapshot.Unavailable(
        "还没读到制作状态。");
    private CraftSnapshot _normalizedCurrent = CraftSnapshot.Unavailable(
        "还没读到制作状态。");
    private string? _lastUnavailableReason;
    private CraftSnapshot? _lastUnavailable;
    private SessionIdentity? _activeIdentity;
    private CraftSnapshot? _lastStableSessionSnapshot;
    private CraftSnapshot? _latchedTerminal;
    private bool _terminalIdleBoundaryObserved;
    private bool _endedWithoutVerifiedOutcome;
    private bool _continuityInterrupted;
    private long _revision;
    private long _sessionSequence;

    public CraftSnapshot Current => _current;

    public CraftSnapshot Apply(CraftObservationFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        var candidate = Project(frame);
        var normalizedCandidate = candidate.Revision == 0 ? candidate : candidate with { Revision = 0 };
        // A ticking duration changes the planning horizon, not the identity of the action snapshot.
        if (normalizedCandidate.Step is { MaterialMiracleMs: > 0 } timed)
            normalizedCandidate = normalizedCandidate with { Step = timed with { MaterialMiracleMs = 1 } };
        if (Equals(normalizedCandidate, _normalizedCurrent))
        {
            if (_current.Step?.MaterialMiracleMs != candidate.Step?.MaterialMiracleMs)
                _current = candidate with { Revision = _revision };
            return _current;
        }

        _revision = checked(_revision + 1);
        _current = candidate with { Revision = _revision };
        _normalizedCurrent = normalizedCandidate;
        return _current;
    }

    // Per-frame idle/failure states repeat the same constant reason; reuse the immutable snapshot.
    private CraftSnapshot Unavailable(string reason)
    {
        if (_lastUnavailable != null && ReferenceEquals(reason, _lastUnavailableReason))
            return _lastUnavailable;

        _lastUnavailableReason = reason;
        return _lastUnavailable = CraftSnapshot.Unavailable(reason);
    }

    private CraftSnapshot Project(CraftObservationFrame frame)
    {
        var sourceError = ValidateSource(frame);
        if (sourceError != null)
        {
            if (frame.SourceState == CraftObservationSourceState.ReadFailed)
            {
                _continuityInterrupted |= _latchedTerminal == null
                    && (_activeIdentity != null || _lastStableSessionSnapshot != null);
            }
            else
            {
                ResetSession();
            }
            return Unavailable(sourceError);
        }

        if (frame.SessionPhase == CraftSessionPhase.Idle)
            return ProjectIdle(frame);

        if (!Enum.IsDefined(frame.SessionPhase)
            || frame.SessionPhase == CraftSessionPhase.Unknown)
        {
            return RejectSessionObservation(
                "制作阶段未知。");
        }

        if (_continuityInterrupted)
        {
            return Unavailable(
                "制作状态读取中断，等制作结束后恢复。");
        }

        if (frame.AddonState != SynthesisAddonState.Ready)
        {
            var reason = frame.AddonState switch
            {
                SynthesisAddonState.Missing => "制作中但制作窗口不见了。",
                SynthesisAddonState.NotReady => "制作中但制作窗口还没就绪。",
                _ => "制作窗口状态未知。",
            };
            return RejectSessionObservation(reason);
        }

        var validationError = ValidateSessionFrame(frame);
        if (validationError != null)
            return RejectSessionObservation(validationError);

        if (_latchedTerminal != null)
        {
            var latchedPhase = _latchedTerminal.IsComplete
                ? CraftSessionPhase.Succeeded
                : _latchedTerminal.IsFailed
                    ? CraftSessionPhase.Failed
                    : CraftSessionPhase.Aborted;
            if (frame.SessionPhase == latchedPhase && _terminalIdleBoundaryObserved)
                return _latchedTerminal;
            if (frame.SessionPhase != latchedPhase
                && (!_terminalIdleBoundaryObserved
                    || frame.SessionPhase != CraftSessionPhase.Active))
            {
                return RejectSessionObservation(
                    "制作已结束，结束前阶段不应再变化。");
            }
        }

        var observedIdentity = new ObservedSessionIdentity(
            frame.RecipeId!.Value,
            frame.ClassJobId!.Value,
            frame.Bounds!);

        if (_activeIdentity is { } activeIdentity
            && activeIdentity.Observed != observedIdentity)
        {
            return RejectSessionObservation(
                "制作中途配方或职业变了。");
        }

        var identity = _activeIdentity ?? new SessionIdentity(
            checked(_sessionSequence + 1),
            observedIdentity);

        var step = ProjectStep(frame.Step!);
        if (_lastStableSessionSnapshot is { Step: { } previousStep, Bounds: { } previousBounds })
        {
            if (previousBounds != frame.Bounds)
            {
                return RejectSessionObservation(
                    "制作中途配方数值变了。");
            }
            if (step.Index < previousStep.Index)
                return RejectSessionObservation("制作步数倒退了。");
            if (step.Progress < previousStep.Progress)
                return RejectSessionObservation("进展倒退了。");
            if (step.Quality < previousStep.Quality)
                return RejectSessionObservation("品质倒退了。");
        }

        if (_activeIdentity == null)
            _sessionSequence = identity.SessionId;
        _latchedTerminal = null;
        _terminalIdleBoundaryObserved = false;
        _endedWithoutVerifiedOutcome = false;
        _activeIdentity = identity;

        var isTerminal = frame.SessionPhase is CraftSessionPhase.Succeeded
            or CraftSessionPhase.Failed
            or CraftSessionPhase.Aborted;
        var snapshot = new CraftSnapshot
        {
            IsAvailable = true,
            IsCrafting = !isTerminal,
            IsPreparingToCraft = frame.IsPreparingToCraft,
            IsActionExecuting = frame.IsActionExecuting!.Value,
            IsOccupied = frame.IsOccupied!.Value,
            CanExecuteAction = !isTerminal && frame.CanExecuteAction!.Value,
            IsComplete = frame.SessionPhase == CraftSessionPhase.Succeeded,
            IsFailed = frame.SessionPhase == CraftSessionPhase.Failed,
            IsAborted = frame.SessionPhase == CraftSessionPhase.Aborted,
            RecipeId = identity.Observed.RecipeId,
            ClassJobId = identity.Observed.ClassJobId,
            Bounds = identity.Observed.Bounds,
            Step = step,
            SessionId = identity.SessionId,
            HasObservedPreviousAction = frame.Step!.PreviousAction.HasValue,
            HasCompleteActionResourceState = HasCompleteActionResourceState(frame.Step),
            ErrorMessage = frame.SessionPhase switch
            {
                CraftSessionPhase.Failed => "游戏显示制作失败。",
                CraftSessionPhase.Aborted => "游戏显示制作已中止。",
                _ => null,
            },
        };

        if (isTerminal)
        {
            _latchedTerminal = snapshot;
            _terminalIdleBoundaryObserved = false;
            _lastStableSessionSnapshot = null;
        }
        else
        {
            _lastStableSessionSnapshot = snapshot;
        }

        return snapshot;
    }

    private CraftSnapshot ProjectIdle(CraftObservationFrame frame)
    {
        if (!Enum.IsDefined(frame.AddonState)
            || frame.AddonState == SynthesisAddonState.Unknown)
        {
            return Unavailable("读不到制作窗口状态。");
        }

        if (_latchedTerminal != null)
        {
            _activeIdentity = null;
            _lastStableSessionSnapshot = null;
            _continuityInterrupted = false;
            _terminalIdleBoundaryObserved = true;
            return _latchedTerminal with
            {
                IsPreparingToCraft = frame.IsPreparingToCraft,
            };
        }

        if (_continuityInterrupted)
        {
            _activeIdentity = null;
            _lastStableSessionSnapshot = null;
            _continuityInterrupted = false;
            _endedWithoutVerifiedOutcome = true;
            return Unavailable(
                "制作结束前状态读取中断。");
        }

        if (_activeIdentity != null || _lastStableSessionSnapshot != null
            || _endedWithoutVerifiedOutcome)
        {
            _activeIdentity = null;
            _lastStableSessionSnapshot = null;
            _endedWithoutVerifiedOutcome = true;
            return Unavailable(
                "制作结束了，但没读到成功、失败或中止的结果。");
        }

        return frame.IsPreparingToCraft ? IdlePreparingSnapshot : IdleSnapshot;
    }

    private static string? ValidateSource(CraftObservationFrame frame)
    {
        if (!Enum.IsDefined(frame.SourceState))
            return "制作状态来源未知。";

        return frame.SourceState switch
        {
            CraftObservationSourceState.Ready => null,
            CraftObservationSourceState.LoggedOut => "未登录，读不到制作状态。",
            CraftObservationSourceState.BetweenAreas => "正在切换区域，读不到制作状态。",
            CraftObservationSourceState.Unloading => "插件正在卸载，读不到制作状态。",
            CraftObservationSourceState.ReadFailed =>
                $"读取制作状态失败（{NormalizeErrorCode(frame.ErrorCode)}）。",
            _ => "制作状态来源未知。",
        };
    }

    private static string? ValidateSessionFrame(CraftObservationFrame frame)
    {
        if (frame.RecipeId is not > 0)
            return "制作中但读不到配方 ID。";
        if (frame.ClassJobId is not (>= 8 and <= 15))
            return "制作中但职业 ID 无效。";
        if (frame.Bounds == null)
            return "制作中但读不到配方数值。";
        if (frame.Step == null)
            return "制作中但读不到步骤数据。";
        if (frame.IsActionExecuting == null || frame.IsOccupied == null
            || frame.CanExecuteAction == null)
        {
            return "制作中但读不到技能执行状态。";
        }

        var bounds = frame.Bounds;
        if (bounds.MaxDurability <= 0 || bounds.MaxProgress <= 0
            || bounds.MaxQuality < 0 || bounds.MaxCP <= 0)
        {
            return "配方数值异常。";
        }

        var step = frame.Step;
        if (step.Index is < 1 or > MaximumObservedStep)
            return "制作步数异常。";
        if (!Enum.IsDefined(step.Condition))
            return "制作状态（球色）未知。";
        if (step.PreviousAction is { } previousAction && !Enum.IsDefined(previousAction))
            return "上一个技能未知。";
        if (step.Durability < 0 || step.Durability > bounds.MaxDurability
            || step.Progress < 0 || step.Progress > bounds.MaxProgress
            || step.Quality < 0 || step.Quality > bounds.MaxQuality
            || step.RemainingCP < 0 || step.RemainingCP > bounds.MaxCP)
        {
            return "制作数值超出配方范围。";
        }
        if (step.InnerQuietStacks is < 0 or > 10
            || step.WasteNotSteps is < 0 or > 10
            || step.ManipulationSteps is < 0 or > 10
            || step.VenerationSteps is < 0 or > 6
            || step.InnovationSteps is < 0 or > 6
            || step.GreatStridesSteps is < 0 or > 5
            || step.FinalAppraisalSteps is < 0 or > 7
            || step.MuscleMemorySteps is < 0 or > 7
            || step.SteadyHandSteps is < 0 or > 5
            || step.SteadyHandLeft is < 0 or > 255
            || step.MaterialMiracleLeft is < 0 or > 255
            || step.MaterialMiracleMs is < 0 or > 45000
            || step.ExpedienceSteps is < 0 or > 1
            || step.CarefulObservationLeft is < 0 or > 3)
        {
            return "制作增益或资源数值异常。";
        }

        if (frame.CanExecuteAction == true
            && (frame.IsActionExecuting == true || frame.IsOccupied == true))
        {
            return "角色正忙，但显示可以执行技能，状态矛盾。";
        }

        if (frame.IsPreparingToCraft)
            return "制作已开始但仍显示准备中，状态矛盾。";
        if (frame.SessionPhase == CraftSessionPhase.Active
            && (step.Progress >= bounds.MaxProgress || step.Durability <= 0))
        {
            return "制作进行中但进展或耐久已到结束值。";
        }

        if (frame.SessionPhase == CraftSessionPhase.Succeeded
            && step.Progress != bounds.MaxProgress)
        {
            return "显示制作成功但进展没满。";
        }
        if (frame.SessionPhase is CraftSessionPhase.Failed or CraftSessionPhase.Aborted
            && frame.CanExecuteAction == true)
        {
            return "制作已结束，不能再执行技能。";
        }

        return null;
    }

    private static StepState ProjectStep(CraftObservedStep step) => new()
    {
        Index = step.Index,
        Durability = step.Durability,
        Progress = step.Progress,
        Quality = step.Quality,
        RemainingCP = step.RemainingCP,
        Condition = step.Condition,
        PreviousAction = step.PreviousAction ?? CraftAction.None,
        InnerQuietStacks = step.InnerQuietStacks,
        WasteNotSteps = step.WasteNotSteps,
        ManipulationSteps = step.ManipulationSteps,
        VenerationSteps = step.VenerationSteps,
        InnovationSteps = step.InnovationSteps,
        GreatStridesSteps = step.GreatStridesSteps,
        FinalAppraisalSteps = step.FinalAppraisalSteps,
        MuscleMemorySteps = step.MuscleMemorySteps,
        SteadyHandSteps = step.SteadyHandSteps,
        SteadyHandLeft = step.SteadyHandLeft,
        MaterialMiracleLeft = step.MaterialMiracleLeft,
        MaterialMiracleMs = step.MaterialMiracleMs,
        ExpedienceSteps = step.ExpedienceSteps,
        CarefulObservationLeft = step.CarefulObservationLeft ?? 0,
        HeartAndSoulAvailable = step.HeartAndSoulAvailable ?? false,
        HasHeartAndSoul = step.HasHeartAndSoul,
        TrainedPerfectionAvailable = step.TrainedPerfectionAvailable ?? false,
        HasTrainedPerfection = step.HasTrainedPerfection,
        QuickInnovationAvailable = step.QuickInnovationAvailable ?? false,
    };

    private static bool HasCompleteActionResourceState(CraftObservedStep step)
        => step.CarefulObservationLeft.HasValue
        && step.HeartAndSoulAvailable.HasValue
        && step.TrainedPerfectionAvailable.HasValue;

    private static string NormalizeErrorCode(string? errorCode)
        => string.IsNullOrWhiteSpace(errorCode) ? "unspecified" : errorCode.Trim();

    private CraftSnapshot RejectSessionObservation(string reason)
    {
        _continuityInterrupted |= _activeIdentity != null
            || _lastStableSessionSnapshot != null;
        return Unavailable(reason);
    }

    private void ResetSession()
    {
        _activeIdentity = null;
        _lastStableSessionSnapshot = null;
        _latchedTerminal = null;
        _terminalIdleBoundaryObserved = false;
        _endedWithoutVerifiedOutcome = false;
        _continuityInterrupted = false;
    }

    private sealed record ObservedSessionIdentity(
        uint RecipeId,
        uint ClassJobId,
        CraftObservationBounds Bounds);

    private sealed record SessionIdentity(
        long SessionId,
        ObservedSessionIdentity Observed);
}
