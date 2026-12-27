namespace Ruri.Adapters.Dalamud;

internal enum GatheringUiCloseAction
{
    Wait,
    CloseMasterpiece,
    CloseGathering,
    ConfirmYes,
    Complete,
}

internal readonly record struct GatheringUiSnapshot(
    bool MasterpieceVisible,
    bool GatheringVisible,
    bool SelectYesnoVisible,
    bool GatheringCondition,
    bool MasterpieceReady,
    bool GatheringReady,
    bool SelectYesnoReady,
    bool GatheringActionRunning = false);

internal static class GatheringUiClosePlanner
{
    public static GatheringUiCloseAction Decide(GatheringUiSnapshot snapshot)
    {
        if (!snapshot.MasterpieceVisible
            && !snapshot.GatheringVisible
            && !snapshot.SelectYesnoVisible
            && !snapshot.GatheringCondition)
            return GatheringUiCloseAction.Complete;

        // Closing Gathering can open SelectYesno. Confirm it before retrying the
        // gathering callback or waiting for ConditionFlag.Gathering to clear.
        if (snapshot.SelectYesnoVisible)
            return snapshot.SelectYesnoReady
                ? GatheringUiCloseAction.ConfirmYes
                : GatheringUiCloseAction.Wait;

        // A close sent while a gather / collect action is still resolving is dropped by the
        // client; let the action finish (the item lands in the bag) and close afterwards.
        if (snapshot.GatheringActionRunning)
            return GatheringUiCloseAction.Wait;

        if (snapshot.MasterpieceVisible)
            return snapshot.MasterpieceReady
                ? GatheringUiCloseAction.CloseMasterpiece
                : GatheringUiCloseAction.Wait;

        if (snapshot.GatheringVisible)
            return snapshot.GatheringReady
                ? GatheringUiCloseAction.CloseGathering
                : GatheringUiCloseAction.Wait;

        return GatheringUiCloseAction.Wait;
    }
}
