using System;
using System.Threading;

namespace Ruri.Core.Automation;

/// <summary>
/// The "没有发现该套装中主手上的X。要用适合同职业的Y替换该装备吗？" confirmation the game shows when a
/// gear set's item is gone (a relic tool upgraded into a new item). ruri answers it only right
/// after a gear set change ruri asked for itself, never for the player's own clicks.
/// </summary>
public static class GearsetReplacePrompt
{
    private static long _requestedAt = long.MinValue;

    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    /// <summary>Call right before asking the game to equip a gear set.</summary>
    public static void MarkRequested() => Volatile.Write(ref _requestedAt, Environment.TickCount64);

    public static bool IsArmed => IsArmedAt(Volatile.Read(ref _requestedAt), Environment.TickCount64);

    public static bool IsArmedAt(long requestedAt, long now)
        => requestedAt != long.MinValue && now >= requestedAt && now - requestedAt <= (long)Window.TotalMilliseconds;

    public static bool Matches(string? text)
        => text is not null
           && text.Contains("没有发现该套装中", StringComparison.Ordinal)
           && text.Contains("替换该装备吗", StringComparison.Ordinal);
}
