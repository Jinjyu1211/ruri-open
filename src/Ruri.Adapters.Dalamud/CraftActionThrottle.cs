using System;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Reads and waits on the in-game action animation lock. This mirrors Artisan's
/// <c>ActionManagerEx.AnimationLock</c>: the remaining lock seconds live as the third
/// float of the ActionManager instance (offset +8).
/// </summary>
public static class CraftActionThrottle
{
    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(15);
    private const int PollIntervalMs = 50;

    /// <summary>Remaining animation lock in seconds; 0 when the player is free to act.</summary>
    public static unsafe float AnimationLock
        => ((float*)ActionManager.Instance())[2];

    /// <summary>
    /// Waits until the animation lock clears. Timeouts throw so the fail-closed executor
    /// treats it as an indeterminate step instead of silently continuing.
    /// </summary>
    public static async Task WaitForAnimationLockAsync(CancellationToken ct = default)
    {
        var deadline = MonotonicClock.UtcNow + LockWaitTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            float remaining;
            try
            {
                remaining = AnimationLock;
            }
            catch (AccessViolationException)
            {
                // ActionManager not addressable in this state; treat as unlocked.
                return;
            }

            if (remaining <= 0f)
                return;
            if (MonotonicClock.UtcNow > deadline)
                throw new TimeoutException("等待技能动画结束超时");

            await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
        }
    }
}
