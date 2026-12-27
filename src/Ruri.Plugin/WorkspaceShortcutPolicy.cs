namespace Ruri;

internal enum WorkspaceShortcut { None, CheckPlan, Execute }

/// <summary>Checking a plan and starting live execution require different key presses.</summary>
internal static class WorkspaceShortcutPolicy
{
    public static WorkspaceShortcut Resolve(
        bool control, bool shift, bool enterPressed, bool windowFocused,
        bool editing, bool popupOpen, bool canPlan, bool canExecute)
    {
        if (!control || !enterPressed || !windowFocused || editing || popupOpen)
            return WorkspaceShortcut.None;
        return shift
            ? canExecute ? WorkspaceShortcut.Execute : WorkspaceShortcut.None
            : canPlan ? WorkspaceShortcut.CheckPlan : WorkspaceShortcut.None;
    }
}
