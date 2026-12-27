namespace Ruri.Core.Models;

/// <summary>
/// Stages of the native (no-Lifestream) world-visit UI chain. This mirrors what the
/// game itself does when a player visits another world: teleport next to an aetheryte,
/// interact with it, pick the "visit another world" menu entry, select the world in the
/// WorldTravelSelect dialog, and confirm the YesNo prompt.
/// </summary>
public enum WorldVisitUiStage
{
    /// <summary>No chain running.</summary>
    Idle,

    /// <summary>Teleporting to an attuned aetheryte so the chain can start.</summary>
    TeleportToAetheryte,

    /// <summary>Waiting for the teleport arrival/loading to settle.</summary>
    WaitForAetheryteArrival,

    /// <summary>Walking toward a visible aetheryte until it is in interaction range.</summary>
    ApproachAetheryte,

    /// <summary>Interacting with the nearby aetheryte to open its menu.</summary>
    InteractAetheryte,

    /// <summary>Selecting the "visit another world server" entry in the aetheryte menu.</summary>
    SelectVisitEntry,

    /// <summary>Closing a crystal menu that does not support world visits.</summary>
    CloseInvalidAetheryteMenu,

    /// <summary>Selecting the target world in the WorldTravelSelect dialog.</summary>
    SelectWorld,

    /// <summary>Confirming the visit in the YesNo prompt.</summary>
    ConfirmVisit,

    /// <summary>Waiting for the accepted visit request to enter the queue or loading state.</summary>
    WaitForVisitDispatch,

    /// <summary>The visit request was confirmed and dispatched.</summary>
    Dispatched,
}

/// <summary>
/// Pure transition logic for the world-visit UI chain. The Dalamud adapter supplies the
/// observations and performs the actions; this class only decides the next stage, so the
/// whole chain can be simulated in offline tests.
/// </summary>
public readonly record struct WorldVisitUiObservations(
    bool TransitionStarted,
    bool AetheryteNearby,
    bool AetheryteInInteractRange,
    bool PlayerReady,
    bool AetheryteMenuOpen,
    bool WorldSelectOpen,
    bool ConfirmOpen,
    bool WorldSelectHasTarget,
    bool VisitEntryAvailable);

public static class WorldVisitUiChain
{
    /// <summary>
    /// Decides the next stage from the current stage and fresh observations. Returns
    /// <see cref="WorldVisitUiStage.Idle"/> for a finished chain. A loading transition
    /// only proves the visit itself started when it begins while the world-select or
    /// confirm dialog is engaged — the teleport to the aetheryte loads too, and that
    /// loading must NOT be mistaken for the visit (the exact bug observed live: the
    /// chain jumped to Dispatched during the aetheryte teleport and aborted).
    /// </summary>
    public static WorldVisitUiStage Advance(
        WorldVisitUiStage stage,
        WorldVisitUiObservations o)
    {
        if (o.TransitionStarted
            && stage is WorldVisitUiStage.SelectWorld
                or WorldVisitUiStage.ConfirmVisit
                or WorldVisitUiStage.WaitForVisitDispatch
                or WorldVisitUiStage.Dispatched)
            return WorldVisitUiStage.Dispatched;

        switch (stage)
        {
            case WorldVisitUiStage.Idle:
                if (o.AetheryteInInteractRange)
                    return WorldVisitUiStage.InteractAetheryte;
                return o.AetheryteNearby
                    ? WorldVisitUiStage.ApproachAetheryte
                    : WorldVisitUiStage.TeleportToAetheryte;

            case WorldVisitUiStage.TeleportToAetheryte:
            case WorldVisitUiStage.WaitForAetheryteArrival:
                // The teleport dispatch already happened (the adapter acts on entry into
                // TeleportToAetheryte); wait until the player is ready near a crystal.
                if (!o.PlayerReady)
                    return WorldVisitUiStage.WaitForAetheryteArrival;
                if (o.AetheryteInInteractRange)
                    return WorldVisitUiStage.InteractAetheryte;
                return o.AetheryteNearby
                    ? WorldVisitUiStage.ApproachAetheryte
                    : WorldVisitUiStage.WaitForAetheryteArrival;

            case WorldVisitUiStage.ApproachAetheryte:
                return o.PlayerReady && o.AetheryteInInteractRange
                    ? WorldVisitUiStage.InteractAetheryte
                    : WorldVisitUiStage.ApproachAetheryte;

            case WorldVisitUiStage.InteractAetheryte:
                // Interaction opens the aetheryte SelectString menu; a still-open world
                // select means an earlier attempt is resumable.
                if (o.WorldSelectOpen)
                    return WorldVisitUiStage.SelectWorld;
                if (!o.AetheryteMenuOpen)
                    return WorldVisitUiStage.InteractAetheryte;
                return o.VisitEntryAvailable
                    ? WorldVisitUiStage.SelectVisitEntry
                    : WorldVisitUiStage.CloseInvalidAetheryteMenu;

            case WorldVisitUiStage.SelectVisitEntry:
                if (o.WorldSelectOpen)
                    return WorldVisitUiStage.SelectWorld;
                if (!o.AetheryteMenuOpen)
                    return WorldVisitUiStage.InteractAetheryte;
                return o.VisitEntryAvailable
                    ? WorldVisitUiStage.SelectVisitEntry
                    : WorldVisitUiStage.CloseInvalidAetheryteMenu;

            case WorldVisitUiStage.CloseInvalidAetheryteMenu:
                return o.AetheryteMenuOpen
                    ? WorldVisitUiStage.CloseInvalidAetheryteMenu
                    : WorldVisitUiStage.TeleportToAetheryte;

            case WorldVisitUiStage.SelectWorld:
                if (o.ConfirmOpen)
                    return WorldVisitUiStage.ConfirmVisit;
                return o.WorldSelectOpen && o.WorldSelectHasTarget
                    ? WorldVisitUiStage.SelectWorld
                    : WorldVisitUiStage.InteractAetheryte;

            case WorldVisitUiStage.ConfirmVisit:
                // SelectYesno closes before the client exposes the queued/loading
                // condition. Keep waiting instead of treating that short gap as a
                // rejection and interacting with the crystal again.
                return o.ConfirmOpen
                    ? WorldVisitUiStage.ConfirmVisit
                    : WorldVisitUiStage.WaitForVisitDispatch;

            case WorldVisitUiStage.WaitForVisitDispatch:
                return WorldVisitUiStage.WaitForVisitDispatch;

            case WorldVisitUiStage.Dispatched:
                return WorldVisitUiStage.Dispatched;

            default:
                return WorldVisitUiStage.Idle;
        }
    }

    /// <summary>
    /// The WorldTravelSelect callback payload for a world, matching Lifestream's
    /// SelectWorldToVisit: one-based addon slot of the world in the visitable list,
    /// where slot 1/2 are header rows (hence index + 2).
    /// </summary>
    public static int WorldSelectCallbackValue(int worldIndex) => worldIndex + 2;

    /// <summary>
    /// A failed native teleport cannot make progress by polling. Dialog interactions
    /// remain retryable because the game UI can temporarily swallow their callbacks.
    /// </summary>
    public static bool ShouldAbortAfterActionFailure(WorldVisitUiStage stage)
        => stage == WorldVisitUiStage.TeleportToAetheryte;
}
