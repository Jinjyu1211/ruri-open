using Xunit;

namespace Ruri.Tests;

public sealed class WorkspaceShortcutPolicyTests
{
    [Fact]
    public void CheckingDoesNotBecomeExecutionAfterPlanPasses()
    {
        Assert.Equal(WorkspaceShortcut.CheckPlan,
            WorkspaceShortcutPolicy.Resolve(true, false, true, true, false, false, true, false));
        // A held Enter is not a new press, even after the asynchronous check completes.
        Assert.Equal(WorkspaceShortcut.None,
            WorkspaceShortcutPolicy.Resolve(true, false, false, true, false, false, true, true));
        Assert.Equal(WorkspaceShortcut.CheckPlan,
            WorkspaceShortcutPolicy.Resolve(true, false, true, true, false, false, true, true));
    }

    [Fact]
    public void ExecutionNeedsExplicitChordAndPassedGuard()
    {
        Assert.Equal(WorkspaceShortcut.Execute,
            WorkspaceShortcutPolicy.Resolve(true, true, true, true, false, false, true, true));
        Assert.Equal(WorkspaceShortcut.None,
            WorkspaceShortcutPolicy.Resolve(true, true, true, true, false, false, true, false));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void OtherWindowsEditingAndPopupsBlockBothActions(bool focused, bool editing, bool popup)
    {
        Assert.Equal(WorkspaceShortcut.None,
            WorkspaceShortcutPolicy.Resolve(true, false, true, focused, editing, popup, true, true));
        Assert.Equal(WorkspaceShortcut.None,
            WorkspaceShortcutPolicy.Resolve(true, true, true, focused, editing, popup, true, true));
    }
}
