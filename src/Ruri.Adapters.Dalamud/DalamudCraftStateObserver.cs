using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using CoreCraftCondition = Ruri.Core.Crafting.CraftCondition;
using NativeCraftFlags = FFXIVClientStructs.FFXIV.Client.Game.Event.CraftFlags;
using NativeCraftStateFlags = FFXIVClientStructs.FFXIV.Client.Game.Event.CraftStateFlags;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Read-only API 15 synthesis observer. Native pointers are read only during Framework.Update;
/// consumers receive immutable Core snapshots through <see cref="CraftObservationMonitor"/>.
/// </summary>
public sealed class DalamudCraftStateObserver : ICraftStateObserver, IDisposable
{
    private const int MinimumSynthesisAtkValueCount = 26;
    private const int ProgressIndex = 5;
    private const int MaxProgressIndex = 6;
    private const int DurabilityIndex = 7;
    private const int MaxDurabilityIndex = 8;
    private const int QualityIndex = 9;
    private const int ConditionIndex = 12;
    private const int StepIndex = 15;
    private const int MaxQualityIndex = 17;

    // Status IDs are public game data and are cross-referenced with the current Artisan source.
    private const uint InnerQuietStatusId = 251;
    private const uint WasteNotStatusId = 252;
    private const uint GreatStridesStatusId = 254;
    private const uint WasteNot2StatusId = 257;
    private const uint ManipulationStatusId = 1164;
    private const uint InnovationStatusId = 2189;
    private const uint FinalAppraisalStatusId = 2190;
    private const uint MuscleMemoryStatusId = 2191;
    private const uint VenerationStatusId = 2226;
    private const uint HeartAndSoulStatusId = 2665;
    private const uint ExpedienceStatusId = 3812;
    private const uint TrainedPerfectionStatusId = 3813;

    private static readonly CraftObservationFrame UnloadingFrame = new()
    {
        SourceState = CraftObservationSourceState.Unloading,
        SessionPhase = CraftSessionPhase.Idle,
    };
    private static readonly CraftObservationFrame LoggedOutFrame = new()
    {
        SourceState = CraftObservationSourceState.LoggedOut,
        SessionPhase = CraftSessionPhase.Idle,
    };
    private static readonly CraftObservationFrame BetweenAreasFrame = new()
    {
        SourceState = CraftObservationSourceState.BetweenAreas,
        SessionPhase = CraftSessionPhase.Idle,
    };
    private static readonly CraftObservationFrame IdleFrame = new()
    {
        SourceState = CraftObservationSourceState.Ready,
        AddonState = SynthesisAddonState.Missing,
        SessionPhase = CraftSessionPhase.Idle,
    };
    private static readonly CraftObservationFrame IdlePreparingFrame = IdleFrame with
    {
        IsPreparingToCraft = true,
    };

    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;
    private readonly ICraftActionResolver _actionResolver;
    private readonly CraftObservationMonitor _monitor = new();
    private readonly object _callbackSync = new();
    private string? _lastLoggedErrorCode;
    private int _disposed;

    public DalamudCraftStateObserver(
        IFramework framework,
        IClientState clientState,
        IObjectTable objectTable,
        ICondition condition,
        IGameGui gameGui,
        IPluginLog log,
        ICraftActionResolver actionResolver)
    {
        _framework = framework;
        _clientState = clientState;
        _objectTable = objectTable;
        _condition = condition;
        _gameGui = gameGui;
        _log = log;
        _actionResolver = actionResolver;

        _framework.Update += OnFrameworkUpdate;
    }

    public CraftSnapshot GetCurrentState() => _monitor.GetCurrentState();

    public Task<CraftSnapshot> WaitForStateChangeAsync(
        long previousRevision,
        TimeSpan timeout,
        CancellationToken ct = default)
        => _monitor.WaitForStateChangeAsync(previousRevision, timeout, ct);

    private void OnFrameworkUpdate(IFramework framework)
    {
        lock (_callbackSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (!framework.IsInFrameworkUpdateThread)
            {
                PublishReadFailure("wrong-framework-thread", null);
                return;
            }

            try
            {
                _monitor.Apply(CaptureFrame());
                _lastLoggedErrorCode = null;
            }
            catch (Exception ex)
            {
                PublishReadFailure("native-read-exception", ex);
            }
        }
    }

    private unsafe CraftObservationFrame CaptureFrame()
    {
        if (_framework.IsFrameworkUnloading)
            return UnloadingFrame;

        if (!_clientState.IsLoggedIn)
            return LoggedOutFrame;

        if (_condition[ConditionFlag.BetweenAreas]
            || _condition[ConditionFlag.BetweenAreas51])
        {
            return BetweenAreasFrame;
        }

        var localPlayer = _objectTable.LocalPlayer;
        if (localPlayer == null)
            return ReadFailure("local-player-missing");

        var conditionExecuting = _condition[ConditionFlag.ExecutingCraftingAction];
        var isPreparing = _condition[ConditionFlag.PreparingToCraft];
        var isCrafting = conditionExecuting
            || (_condition[ConditionFlag.Crafting] && !isPreparing);
        // The idle projection only requires a defined addon lifecycle state (GetAddonState never
        // yields Unknown) and ignores occupancy, so skip both native reads while not crafting.
        if (!isCrafting)
            return isPreparing ? IdlePreparingFrame : IdleFrame;

        var isOccupied = IsOccupied();
        var addon = _gameGui.GetAddonByName<AddonSynthesis>("Synthesis", 1);
        var addonState = GetAddonState(addon);

        if (addonState != SynthesisAddonState.Ready)
        {
            return new CraftObservationFrame
            {
                SourceState = CraftObservationSourceState.Ready,
                AddonState = addonState,
                SessionPhase = CraftSessionPhase.Active,
                IsPreparingToCraft = isPreparing,
                IsActionExecuting = conditionExecuting,
                IsOccupied = isOccupied,
                CanExecuteAction = false,
            };
        }

        var eventFramework = EventFramework.Instance();
        var handler = eventFramework == null ? null : eventFramework->GetCraftEventHandler();
        if (handler == null || handler->RecipeId == 0)
        {
            return new CraftObservationFrame
            {
                SourceState = CraftObservationSourceState.Ready,
                AddonState = addonState,
                SessionPhase = CraftSessionPhase.Active,
                IsPreparingToCraft = isPreparing,
                ClassJobId = localPlayer.ClassJob.RowId,
                IsActionExecuting = conditionExecuting,
                IsOccupied = isOccupied,
                CanExecuteAction = false,
            };
        }

        var values = addon->AtkValuesSpan;
        if (!TryReadInt(values, StepIndex, out var stepIndex)
            || !TryReadInt(values, ProgressIndex, out var progress)
            || !TryReadInt(values, MaxProgressIndex, out var maxProgress)
            || !TryReadInt(values, DurabilityIndex, out var durability)
            || !TryReadInt(values, MaxDurabilityIndex, out var maxDurability)
            || !TryReadInt(values, QualityIndex, out var quality)
            || !TryReadInt(values, MaxQualityIndex, out var maxQuality)
            || !TryReadInt(values, ConditionIndex, out var conditionIndex))
        {
            return ReadFailure("invalid-synthesis-atk-values");
        }

        var handlerExecuting = (handler->CraftFlags
            & (NativeCraftFlags.ExecutingAction1 | NativeCraftFlags.ExecutingAction2)) != 0;
        var isActionExecuting = conditionExecuting || handlerExecuting;
        if (!isActionExecuting)
        {
            if (handler->StepNumber != stepIndex)
                return ReadFailure("handler-addon-step-mismatch");

            var handlerConditionIndex = (int)handler->Condition - 1;
            if (handlerConditionIndex != conditionIndex)
                return ReadFailure("handler-addon-condition-mismatch");
        }

        var currentCp = checked((int)localPlayer.CurrentCp);
        var maxCp = checked((int)localPlayer.MaxCp);
        var phase = progress == maxProgress
            ? CraftSessionPhase.Succeeded
            : durability == 0
                ? CraftSessionPhase.Failed
                : CraftSessionPhase.Active;

        // The current client exposes no authoritative previous-action field; the step/additional
        // deltas below are still verified against the expected action's costs.
        // A new action is executable only when the handler and the addon agree on the same
        // step and condition and no action animation is running — this is the same consistency
        // check that gates the read above (handler-addon-step/condition-mismatch), so a
        // mismatched frame never claims executability.
        var canExecuteAction = !isActionExecuting
            && handler->StepNumber == stepIndex
            && (int)handler->Condition - 1 == conditionIndex;

        var trainedPerfectionResolved = _actionResolver.TryResolve(
            CraftAction.TrainedPerfection,
            localPlayer.ClassJob.RowId,
            out var trainedPerfectionAction);
        var actionManager = ActionManager.Instance();
        var trainedPerfectionStatus = canExecuteAction
            && trainedPerfectionResolved
            && actionManager != null
                ? actionManager->GetActionStatus(
                    trainedPerfectionAction.Kind == GameCraftActionKind.CraftAction
                        ? ActionType.CraftAction
                        : ActionType.Action,
                    trainedPerfectionAction.ActionId)
                : uint.MaxValue;
        var trainedPerfectionAvailable = CraftSessionStartPolicy.ResolveLimitedActionAvailability(
            canExecuteAction,
            trainedPerfectionResolved,
            actionManager != null,
            trainedPerfectionStatus);
        var quickInnovationResolved = _actionResolver.TryResolve(
            CraftAction.QuickInnovation, localPlayer.ClassJob.RowId, out var quickInnovationAction);
        var quickInnovationStatus = canExecuteAction && quickInnovationResolved && actionManager != null
            ? actionManager->GetActionStatus(
                quickInnovationAction.Kind == GameCraftActionKind.CraftAction
                    ? ActionType.CraftAction : ActionType.Action, quickInnovationAction.ActionId)
            : uint.MaxValue;
        var quickInnovationAvailable = CraftSessionStartPolicy.ResolveLimitedActionAvailability(
            canExecuteAction, quickInnovationResolved, actionManager != null, quickInnovationStatus);

        var innerQuietStacks = 0;
        var wasteNotSteps = 0;
        var manipulationSteps = 0;
        var venerationSteps = 0;
        var innovationSteps = 0;
        var greatStridesSteps = 0;
        var finalAppraisalSteps = 0;
        var muscleMemorySteps = 0;
        var expedienceSteps = 0;
        int steady = 0, miracleMs = 0, hands = 0, miracles = 0;
        var duty = DutyActionManager.GetInstanceIfReady();
        if (duty != null)
        {
            for (var i = 0; i < duty->NumValidSlots && i < 2; i++)
            {
                if (duty->ActionId[i] == 46843) hands = duty->CurCharges[i];
                if (duty->ActionId[i] == 41269) miracles = duty->CurCharges[i];
            }
        }
        var hasHeartAndSoul = false;
        var hasTrainedPerfection = false;
        foreach (var status in localPlayer.StatusList)
        {
            switch (status.StatusId)
            {
                case InnerQuietStatusId:
                    innerQuietStacks = status.Param;
                    break;
                case WasteNotStatusId:
                case WasteNot2StatusId:
                    wasteNotSteps = Math.Max(wasteNotSteps, status.Param);
                    break;
                case ManipulationStatusId:
                    manipulationSteps = status.Param;
                    break;
                case VenerationStatusId:
                    venerationSteps = status.Param;
                    break;
                case InnovationStatusId:
                    innovationSteps = status.Param;
                    break;
                case GreatStridesStatusId:
                    greatStridesSteps = status.Param;
                    break;
                case FinalAppraisalStatusId:
                    finalAppraisalSteps = status.Param;
                    break;
                case MuscleMemoryStatusId:
                    muscleMemorySteps = status.Param;
                    break;
                case HeartAndSoulStatusId:
                    hasHeartAndSoul = true;
                    break;
                case 4839:
                    steady = status.Param;
                    break;
                case 4220:
                    miracleMs = Math.Clamp((int)(Math.Abs(status.RemainingTime) * 1000), 1, 45000);
                    break;
                case ExpedienceStatusId:
                    expedienceSteps = status.Param;
                    break;
                case TrainedPerfectionStatusId:
                    hasTrainedPerfection = true;
                    break;
            }
        }

        var noMoreCarefulObservation = (handler->StateFlags
            & NativeCraftStateFlags.NoMoreCarefulObservation) != 0;
        var noMoreHeartAndSoul = (handler->StateFlags
            & NativeCraftStateFlags.NoMoreHeartAndSoul) != 0;

        return new CraftObservationFrame
        {
            SourceState = CraftObservationSourceState.Ready,
            AddonState = addonState,
            SessionPhase = phase,
            IsPreparingToCraft = isPreparing,
            RecipeId = handler->RecipeId,
            ClassJobId = localPlayer.ClassJob.RowId,
            Bounds = new CraftObservationBounds
            {
                MaxDurability = maxDurability,
                MaxProgress = maxProgress,
                MaxQuality = maxQuality,
                MaxCP = maxCp,
            },
            Step = new CraftObservedStep
            {
                Index = stepIndex,
                Durability = durability,
                Progress = progress,
                Quality = quality,
                RemainingCP = currentCp,
                Condition = (CoreCraftCondition)conditionIndex,
                PreviousAction = null,
                InnerQuietStacks = innerQuietStacks,
                WasteNotSteps = wasteNotSteps,
                ManipulationSteps = manipulationSteps,
                VenerationSteps = venerationSteps,
                InnovationSteps = innovationSteps,
                GreatStridesSteps = greatStridesSteps,
                FinalAppraisalSteps = finalAppraisalSteps,
                MuscleMemorySteps = muscleMemorySteps,
                SteadyHandSteps = steady,
                SteadyHandLeft = hands,
                MaterialMiracleLeft = miracles,
                MaterialMiracleMs = miracleMs,
                ExpedienceSteps = expedienceSteps,
                // Limited-use resources: the client exposes only the "no more" flags and the
                // active buffs. The "not exhausted" defaults (3 uses / available) are an
                // approximation that is only consumed by specialist recipes; non-specialist
                // solves never consider these actions. Pending real-client validation.
                CarefulObservationLeft = noMoreCarefulObservation ? 0 : 3,
                HeartAndSoulAvailable = noMoreHeartAndSoul ? false : true,
                HasHeartAndSoul = hasHeartAndSoul,
                TrainedPerfectionAvailable = trainedPerfectionAvailable,
                HasTrainedPerfection = hasTrainedPerfection,
                QuickInnovationAvailable = quickInnovationAvailable,
            },
            IsActionExecuting = isActionExecuting,
            IsOccupied = isOccupied,
            CanExecuteAction = canExecuteAction,
        };
    }

    private unsafe static SynthesisAddonState GetAddonState(AddonSynthesis* addon)
    {
        if (addon == null)
            return SynthesisAddonState.Missing;
        if (!addon->IsReady || !addon->IsVisible || addon->AtkValues == null
            || addon->AtkValuesCount < MinimumSynthesisAtkValueCount)
        {
            return SynthesisAddonState.NotReady;
        }

        return SynthesisAddonState.Ready;
    }

    private static bool TryReadInt(Span<AtkValue> values, int index, out int value)
    {
        var atkValue = values[index];
        switch (atkValue.Type)
        {
            case AtkValueType.Int:
                value = atkValue.Int;
                return true;
            case AtkValueType.UInt when atkValue.UInt <= int.MaxValue:
                value = (int)atkValue.UInt;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private bool IsOccupied() => OccupiedConditions.IsAny(_condition);

    private static CraftObservationFrame ReadFailure(string errorCode) => new()
    {
        SourceState = CraftObservationSourceState.ReadFailed,
        SessionPhase = CraftSessionPhase.Idle,
        ErrorCode = errorCode,
    };

    private void PublishReadFailure(string errorCode, Exception? exception)
    {
        _monitor.Apply(ReadFailure(errorCode));
        if (_lastLoggedErrorCode == errorCode)
            return;

        _lastLoggedErrorCode = errorCode;
        if (exception == null)
            _log.Error($"[CraftObserver] Read failed: {errorCode}.");
        else
            _log.Error(exception, $"[CraftObserver] Read failed: {errorCode}.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _framework.Update -= OnFrameworkUpdate;
        lock (_callbackSync)
        {
            _monitor.Apply(new CraftObservationFrame
            {
                SourceState = CraftObservationSourceState.Unloading,
                SessionPhase = CraftSessionPhase.Idle,
            });
        }
    }
}
