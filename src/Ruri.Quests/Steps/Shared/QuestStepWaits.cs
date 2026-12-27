using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;

namespace Ruri.Quests.Steps.Shared;

/// <summary>Waits with an end. Only waited time counts, so they run without real time in tests.</summary>
internal static class QuestStepWaits
{
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    /// <summary>The pause between the parts of a step: a talk or cutscene that follows another has started by then.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);

    /// <summary>A window that nothing answers is told to the player after a moment, and ends the wait later.</summary>
    public static readonly TimeSpan RefusalNotice = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan RefusalLimit = TimeSpan.FromSeconds(25);

    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(5);

    /// <summary>States in which the game takes no commands.</summary>
    public const QuestPlayerState Busy = QuestPlayerState.Occupied | QuestPlayerState.Loading | QuestPlayerState.Cutscene
        | QuestPlayerState.Casting | QuestPlayerState.Jumping;

    /// <summary>Loading screens, cutscenes and duties count this much less against a limit.</summary>
    private const int SlowFactor = 10;

    private const QuestPlayerState Slow = QuestPlayerState.Loading | QuestPlayerState.Cutscene | QuestPlayerState.InDuty;

    /// <summary>False when the condition did not hold within the limit, the player died, or a window stays unanswered.</summary>
    /// <param name="idleLimit">Ends the wait when nothing goes on (no talk, window or fight) for this long.</param>
    /// <param name="manual">The player does something by hand: windows are theirs.</param>
    public static async Task<bool> UntilAsync(
        QuestStepContext context, Func<CancellationToken, Task<bool>> condition, TimeSpan limit, CancellationToken ct,
        TimeSpan? idleLimit = null, bool manual = false)
    {
        var waited = TimeSpan.Zero;
        var idle = TimeSpan.Zero;
        var refused = TimeSpan.Zero;
        var told = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await condition(ct).ConfigureAwait(false))
                return true;
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            if (waited >= limit || state.HasFlag(QuestPlayerState.Dead) || idle >= idleLimit)
                return false;
            refused = !manual && context.Windows.LastRefusal is { Length: > 0 } ? refused + Poll : TimeSpan.Zero;
            if (refused >= RefusalLimit)
                return false;
            if (refused >= RefusalNotice && !told)
            {
                told = true;
                context.Report($"有窗口没有处理，等你操作{Refusal(context)}");
            }

            if (idleLimit is not null)
            {
                var working = (state & (Busy | QuestPlayerState.InCombat)) != 0 || await context.Windows.IsBusyAsync(ct).ConfigureAwait(false);
                idle = working ? TimeSpan.Zero : idle + Poll;
            }

            await context.Delay(Poll, ct).ConfigureAwait(false);
            waited += (state & Slow) != 0 ? Poll / SlowFactor : Poll;
        }
    }

    /// <summary>The player has none of the states.</summary>
    public static Task<bool> FreeOfAsync(QuestStepContext context, QuestPlayerState states, TimeSpan limit, CancellationToken ct) =>
        UntilAsync(
            context,
            async token => (await context.Game.StateAsync(token).ConfigureAwait(false) & states) == 0,
            limit,
            ct);

    /// <summary>Nothing holds the player and no window of the step is open.</summary>
    public static Task<bool> IdleAsync(QuestStepContext context, TimeSpan limit, CancellationToken ct) =>
        UntilAsync(
            context,
            async token => (await context.Game.StateAsync(token).ConfigureAwait(false) & Busy) == 0
                && !await context.Windows.IsBusyAsync(token).ConfigureAwait(false),
            limit,
            ct);

    /// <summary>The player is in one of the territories and the loading screen is gone.</summary>
    public static Task<bool> TerritoryAsync(
        QuestStepContext context, IReadOnlyCollection<uint> territories, TimeSpan limit, CancellationToken ct, TimeSpan? idleLimit = null) =>
        UntilAsync(
            context,
            async token =>
            {
                var current = await context.Game.TerritoryAsync(token).ConfigureAwait(false);
                foreach (var territory in territories)
                {
                    if (territory == current)
                        return !(await context.Game.StateAsync(token).ConfigureAwait(false)).HasFlag(QuestPlayerState.Loading);
                }

                return false;
            },
            limit,
            ct,
            idleLimit);

    /// <summary>The quest left the sequence the step belongs to: accepted, moved on or handed in.</summary>
    public static async Task<bool> HasMovedOnAsync(QuestStepContext context, CancellationToken ct)
    {
        var progress = await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false);
        return context.Sequence == 0
            ? progress.Accepted
            : !progress.Accepted || progress.Sequence != context.Sequence;
    }

    /// <summary>The quest variables have the step's completion flags.</summary>
    public static async Task<bool> FlagsMatchAsync(QuestStepContext context, CancellationToken ct)
    {
        var progress = await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false);
        return progress.Accepted && QuestVariableFlags.Matches([.. progress.Variables], context.Step.CompletionFlags);
    }

    /// <summary>Snapshot for the step's conditions, with the "never fly" setting applied.</summary>
    public static async Task<QuestWorld> WorldAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        var items = new HashSet<uint>();
        if (step.ItemId is { } item)
            items.Add(item);
        foreach (var gathered in step.ItemsToGather)
            items.Add(gathered.ItemId);
        uint[] objects = step.Target is { } target ? [target] : [];
        var world = await context.Game.WorldAsync(context.Quest, items, objects, ct).ConfigureAwait(false);
        return context.Options.NeverFly ? world with { FlyingTerritories = new HashSet<uint>() } : world;
    }

    /// <summary>"（reason）" of the last window that was not answered, or nothing.</summary>
    public static string Refusal(QuestStepContext context) =>
        context.Windows.LastRefusal is { Length: > 0 } refusal ? $"（{refusal}）" : string.Empty;

    public static async Task<float> DistanceAsync(QuestStepContext context, Vector3 position, CancellationToken ct) =>
        await context.Game.PositionAsync(ct).ConfigureAwait(false) is { } player
            ? Vector3.Distance(player, position)
            : float.PositiveInfinity;

    /// <summary>False when the player is still mounted after a while.</summary>
    public static async Task<bool> DismountAsync(QuestStepContext context, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            if (!state.HasFlag(QuestPlayerState.Mounted))
                return true;
            if (state.HasFlag(QuestPlayerState.InFlight))
                await context.Travel.LandAsync(ct).ConfigureAwait(false);
            await context.Game.MountAsync(false, ct).ConfigureAwait(false);
            if (await FreeOfAsync(context, QuestPlayerState.Mounted, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                return true;
        }

        return false;
    }
}
