using System;

namespace Ruri.Core.Models;

public sealed record CombatAutomationStatus(
    bool Available,
    bool IsRunning,
    string? CurrentRotation,
    string? Detail = null)
{
    public static CombatAutomationStatus Unavailable(string detail)
        => new(false, false, null, detail);
}

public sealed record QuestAutomationStatus(
    bool Available,
    bool IsRunning,
    string? CurrentQuestId,
    string? Detail = null)
{
    public static QuestAutomationStatus Unavailable(string detail)
        => new(false, false, null, detail);
}

public sealed record DesynthesisStatus(
    bool Available,
    int ItemCount,
    string? Detail = null)
{
    public static DesynthesisStatus Unavailable(string detail)
        => new(false, 0, detail);
}

public sealed record ExpeditionStatus(
    bool Available,
    bool IsRunning,
    bool IsNavigating,
    string? Detail = null)
{
    public static ExpeditionStatus Unavailable(string detail)
        => new(false, false, false, detail);
}
