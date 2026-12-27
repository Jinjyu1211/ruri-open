using FFXIVClientStructs.FFXIV.Client.Game.Control;
using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Gets the player off the mount before an action the game refuses while mounted (opening the
/// crafting log, quick synthesis, repair, the summoning bell). Without it those steps wait for
/// a window that never opens.
/// </summary>
internal static class MountGuard
{
    private const uint DismountGeneralAction = 23;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);

    public static bool IsMounted(ICondition condition)
        => condition[ConditionFlag.Mounted]
           || condition[ConditionFlag.Mounting]
           || condition[ConditionFlag.Mounting71]
           || condition[ConditionFlag.RidingPillion];

    /// <summary>
    /// Interacts with an object (framework thread). Gathering points only open when targeted and opened
    /// directly; the plain interaction does nothing on them.
    /// </summary>
    public static unsafe void Interact(global::Dalamud.Game.ClientState.Objects.Types.IGameObject target)
    {
        var system = TargetSystem.Instance();
        var address = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target.Address;
        if (system == null || address == null)
            return;
        if (target.ObjectKind == global::Dalamud.Game.ClientState.Objects.Enums.ObjectKind.GatheringPoint)
        {
            system->Target = address;
            system->OpenObjectInteraction(address);
        }
        else
        {
            system->InteractWithObject(address, false);
        }
    }

    /// <summary>Waits (a few seconds at most) until the player has stood on the ground for a moment.</summary>
    public static async Task WaitLandedAsync(IFramework framework, ICondition condition, CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(6);
        for (var clear = 0; clear < 4 && MonotonicClock.UtcNow < deadline;)
        {
            var jumping = await framework.Run(
                () => condition[ConditionFlag.Jumping] || condition[ConditionFlag.Jumping61] || condition[ConditionFlag.InFlight], cancellationToken).ConfigureAwait(false);
            clear = jumping ? 0 : clear + 1;
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>True once the player is on foot (immediately when already on foot).</summary>
    public static async Task<bool> EnsureDismountedAsync(
        IFramework framework,
        ICondition condition,
        IPluginLog log,
        string context,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        if (!await framework.Run(() => IsMounted(condition), cancellationToken).ConfigureAwait(false))
            return true;

        log.Information($"[MountGuard] {context}: dismounting first.");
        var deadline = MonotonicClock.UtcNow + (timeout ?? DefaultTimeout);
        var nextAttempt = DateTime.MinValue;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mounted = await framework.Run(() =>
            {
                if (!IsMounted(condition))
                    return false;
                if (MonotonicClock.UtcNow >= nextAttempt && !condition[ConditionFlag.Mounting] && !condition[ConditionFlag.Mounting71])
                {
                    nextAttempt = MonotonicClock.UtcNow + RetryInterval;
                    unsafe
                    {
                        var actions = ActionManager.Instance();
                        if (actions != null)
                            actions->UseAction(ActionType.GeneralAction, DismountGeneralAction);
                    }
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);
            if (!mounted)
            {
                // Landing counts as a jump; the flag can come up a moment late, and the game refuses
                // talks and gathering meanwhile ("跳跃中无法进行该操作", 2026-11-23).
                await WaitLandedAsync(framework, condition, cancellationToken).ConfigureAwait(false);
                // The dismount animation keeps the player busy for a moment after the flag clears.
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                return true;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        log.Warning($"[MountGuard] {context}: still mounted after {(timeout ?? DefaultTimeout).TotalSeconds:0} s.");
        return false;
    }
}
