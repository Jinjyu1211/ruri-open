using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

public class GatheringUiClosePlannerTests
{
    [Fact]
    public void Decide_WaitsForRunningGatherActionBeforeClosing()
    {
        var running = new GatheringUiSnapshot(false, true, false, true, false, true, false, GatheringActionRunning: true);

        Assert.Equal(GatheringUiCloseAction.Wait, GatheringUiClosePlanner.Decide(running));
        Assert.Equal(GatheringUiCloseAction.CloseGathering, GatheringUiClosePlanner.Decide(running with { GatheringActionRunning = false }));
    }

    [Fact]
    public void Decide_DoesNotCloseCollectableWindowDuringAnAction()
    {
        var collecting = new GatheringUiSnapshot(true, false, false, true, true, false, false, GatheringActionRunning: true);

        Assert.Equal(GatheringUiCloseAction.Wait, GatheringUiClosePlanner.Decide(collecting));
        Assert.Equal(GatheringUiCloseAction.CloseMasterpiece, GatheringUiClosePlanner.Decide(collecting with { GatheringActionRunning = false }));
    }

    [Fact]
    public void Decide_CompletesOnlyAfterGatheringStateClears()
    {
        var closed = new GatheringUiSnapshot(false, false, false, true, false, false, false);

        Assert.Equal(GatheringUiCloseAction.Wait, GatheringUiClosePlanner.Decide(closed));
        Assert.Equal(GatheringUiCloseAction.Complete, GatheringUiClosePlanner.Decide(closed with { GatheringCondition = false }));
    }
}
