namespace Ruri.Ui.Lumin;

// Plain data passed to Lumin components. Kept free of ImGui so UI policies that produce
// them stay unit-testable.

/// <summary>One step of the LuminFeedback.Stepper workflow indicator.</summary>
public readonly record struct LuminStep(string Label, LuminStepState State, string? Hint = null);

public enum LuminStepState
{
    Pending,
    Current,
    Done,
    Blocked,
}

/// <summary>One tile of a LuminFeedback.StatTiles row.</summary>
public readonly record struct LuminStat(string Label, string Value, LuminTone Tone = LuminTone.Neutral, string? Tooltip = null);

/// <summary>Visual weight of a command button.</summary>
public enum LuminButtonKind
{
    /// <summary>The one main action of a screen (filled accent).</summary>
    Primary,

    /// <summary>Ordinary actions (raised widget surface).</summary>
    Secondary,

    /// <summary>Destructive but recoverable actions (soft red).</summary>
    Danger,

    /// <summary>The emergency stop (filled red, white text).</summary>
    Emergency,

    /// <summary>Attention actions such as acknowledging a latched stop (soft amber).</summary>
    Warning,

    /// <summary>Low-emphasis toolbar actions (transparent until hovered).</summary>
    Ghost,
}
