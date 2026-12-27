using System;

namespace Ruri.Core.Automation;

/// <summary>
/// Result used by live maintenance operations.  Unknown game state is deliberately
/// represented as <see cref="Indeterminate"/> so callers never continue as if an
/// operation had succeeded.
/// </summary>
public enum AutomationDisposition
{
    Rejected,
    Completed,
    Cancelled,
    Indeterminate,
}

public readonly record struct AutomationResult(
    AutomationDisposition Disposition,
    string? Detail = null)
{
    public static AutomationResult Rejected(string detail)
        => new(AutomationDisposition.Rejected, detail);

    public static AutomationResult Completed(string? detail = null)
        => new(AutomationDisposition.Completed, detail);

    public static AutomationResult Cancelled(string? detail = null)
        => new(AutomationDisposition.Cancelled, detail);

    public static AutomationResult Indeterminate(string detail)
        => new(AutomationDisposition.Indeterminate, detail);
}
