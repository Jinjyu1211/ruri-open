namespace Ruri.Core.Preview;

/// <summary>
/// How an item icon slot must be rendered in the order editor.
/// </summary>
public enum IconSlotKind
{
    /// <summary>Draw the fixed-size placeholder plate (icon id 0, still loading, or failed).</summary>
    Placeholder,

    /// <summary>Draw the loaded game icon texture.</summary>
    Texture,
}

/// <summary>
/// Pure, testable decision policy for icon slots. The UI path must route every icon draw
/// through this policy so a zero/loading/failed icon always renders a fixed-size placeholder
/// instead of an empty cell, a per-frame texture request, or a crash. It never touches
/// Dalamud or ImGui, so the placeholder path is covered by unit tests.
/// </summary>
public static class IconSlotPolicy
{
    /// <summary>
    /// Decides whether an icon slot shows the placeholder or the texture. A zero icon id is
    /// always a placeholder even when a texture handle exists, because id 0 is "no icon".
    /// </summary>
    public static IconSlotKind Decide(uint iconId, bool textureAvailable)
        => iconId == 0 || !textureAvailable ? IconSlotKind.Placeholder : IconSlotKind.Texture;
}
