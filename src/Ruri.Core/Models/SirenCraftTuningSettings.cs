namespace Ruri.Core.Models;

/// <summary>
/// Persisted user-adjustable SirenCraft 0.1.5 solver parameters. Null means "untouched",
/// so upstream defaults apply automatically if they change in a future release.
/// Mirrors SirenCraft.Solver.Tuning without a Core-to-Solver dependency.
/// </summary>
public sealed class SirenCraftTuningSettings
{
    /// <summary>每快一秒，最多愿意少多少把握（百分点）.</summary>
    public float? Pace { get; set; }
    /// <summary>最高目标的把握低于百分之几，就改成各档一起权衡.</summary>
    public float? SafeBelow { get; set; }
    /// <summary>限时计分任务里的 Pace.</summary>
    public float? TimedPace { get; set; }
    /// <summary>往后看几层（2 或 3）.</summary>
    public float? Depth { get; set; }

    public bool IsDefault
        => Pace is null && SafeBelow is null && TimedPace is null && Depth is null;

    public SirenCraftTuningSettings Clone() => new()
    {
        Pace = Pace,
        SafeBelow = SafeBelow,
        TimedPace = TimedPace,
        Depth = Depth,
    };
}
