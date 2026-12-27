using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>Jumps while walking straight at a point.</summary>
internal sealed class JumpStepHandler : IQuestStepHandler
{
    private const float DefaultStopDistance = 1f;
    private const float DefaultDelaySeconds = 0.5f;
    private const float HeightTolerance = 0.5f;

    /// <summary>A single jump that ends further away has missed.</summary>
    private const float MissDistance = 3f;
    private const int MaxJumps = 50;

    public int Order => QuestInteractionOrder.Jump;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.Jump;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.JumpDestination is not { } jump)
            return QuestStepResult.Failed("数据没有写跳到哪里");
        var stop = jump.StopDistance ?? DefaultStopDistance;
        var pause = TimeSpan.FromSeconds(Math.Max(jump.DelaySeconds ?? DefaultDelaySeconds, 0.1f));
        if (await QuestStepWaits.DistanceAsync(context, jump.Position, ct).ConfigureAwait(false) <= stop)
            return QuestStepResult.Done;
        using var walking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var walk = context.Travel.DirectAsync([jump.Position], false, stop, walking.Token);
        try
        {
            await StartedAsync(context, walk, ct).ConfigureAwait(false);
            await context.Delay(pause, ct).ConfigureAwait(false);
            await context.Game.JumpAsync(ct).ConfigureAwait(false);
            if (jump.Type is QuestJumpType.RepeatedJumps)
                return await RepeatAsync(context, jump, stop, pause, ct).ConfigureAwait(false);
            await JumpWhileHeldUpAsync(context, jump.Position, walk, ct).ConfigureAwait(false);
            var why = await walk.ConfigureAwait(false);
            await QuestStepWaits.FreeOfAsync(context, QuestPlayerState.Jumping, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return await QuestStepWaits.DistanceAsync(context, jump.Position, ct).ConfigureAwait(false) > stop + MissDistance
                ? QuestStepResult.Retry(why ?? "没有跳到目标点")
                : QuestStepResult.Done;
        }
        finally
        {
            await walking.CancelAsync().ConfigureAwait(false);
            try
            {
                await walk.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The walk is only ended early by this step.
            }

            await context.Travel.StopAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A jump before the first step goes straight up and the edge is then run into (quest 4519, 2026-11-24).</summary>
    private static async Task StartedAsync(QuestStepContext context, Task walk, CancellationToken ct)
    {
        if (await context.Game.PositionAsync(ct).ConfigureAwait(false) is not { } start)
            return;
        for (var i = 0; i < 20 && !walk.IsCompleted; i++)
        {
            if (await context.Game.PositionAsync(ct).ConfigureAwait(false) is { } now && Vector3.Distance(start, now) > 0.15f)
                return;
            await context.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Jumps again whenever the player stands against something on the way.</summary>
    private static async Task JumpWhileHeldUpAsync(QuestStepContext context, Vector3 goal, Task walk, CancellationToken ct)
    {
        Vector3? last = null;
        for (var jumps = 0; jumps < MaxJumps && !walk.IsCompleted;)
        {
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            var position = await context.Game.PositionAsync(ct).ConfigureAwait(false);
            if (state.HasFlag(QuestPlayerState.Jumping) || position is not { } now)
            {
                last = null;
            }
            else
            {
                if (last is { } before && Vector3.Distance(before, now) < 0.2f && Vector3.Distance(now, goal) > DefaultStopDistance
                    && await context.Game.JumpAsync(ct).ConfigureAwait(false))
                {
                    jumps++;
                    last = null;
                }
                else
                {
                    last = now;
                }
            }

            await Task.WhenAny(walk, context.Delay(TimeSpan.FromMilliseconds(250), ct)).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
    }

    private static async Task<QuestStepResult> RepeatAsync(QuestStepContext context, QuestJumpDestination jump, float stop, TimeSpan pause, CancellationToken ct)
    {
        await context.Delay(pause * 2, ct).ConfigureAwait(false);
        var timer = new QuestTimer(context, TimeSpan.FromMinutes(3));
        for (var jumps = 0; jumps < MaxJumps && !timer.Expired();)
        {
            if (!(await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.Jumping))
            {
                if (await context.Game.PositionAsync(ct).ConfigureAwait(false) is { } position
                    && (Vector3.Distance(position, jump.Position) <= stop || position.Y >= jump.Position.Y - HeightTolerance))
                    return QuestStepResult.Done;
                if (await context.Game.JumpAsync(ct).ConfigureAwait(false))
                    jumps++;
            }

            await context.Delay(pause, ct).ConfigureAwait(false);
        }

        return QuestStepResult.Failed("跳了很多次都没跳上去");
    }
}

/// <summary>Goes under water.</summary>
internal sealed class DiveStepHandler(IQuestInteractionGame game) : IQuestStepHandler
{
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(2);
    private const int MaxRetries = 3;

    public int Order => QuestInteractionOrder.Dive;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.Dive;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        for (var tries = 0; tries <= MaxRetries; tries++)
        {
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            if (state.HasFlag(QuestPlayerState.Diving))
                return QuestStepResult.Done;
            if ((state & (QuestPlayerState.Swimming | QuestPlayerState.Mounted)) == 0)
                return QuestStepResult.NeedsPlayer("没有在水面上，潜不下去");
            await game.DiveAsync(ct).ConfigureAwait(false);
            if (await QuestStepWaits.UntilAsync(
                    context,
                    async token => (await context.Game.StateAsync(token).ConfigureAwait(false)).HasFlag(QuestPlayerState.Diving),
                    tries == 0 ? FirstWait : RetryWait,
                    ct).ConfigureAwait(false))
                return QuestStepResult.Done;
        }

        return (await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.Diving)
            ? QuestStepResult.Done
            : QuestStepResult.NeedsPlayer("没能下潜，请手动下潜");
    }
}

/// <summary>Puts on one item.</summary>
internal sealed class EquipItemStepHandler(IQuestInteractionGame game) : IQuestStepHandler
{
    private const int Attempts = 3;

    public int Order => QuestInteractionOrder.EquipItem;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.EquipItem;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct) =>
        context.Step.ItemId is { } item
            ? await EquipAsync(context, game, item, ct).ConfigureAwait(false) is { } why ? QuestStepResult.Failed(why) : QuestStepResult.Done
            : QuestStepResult.Failed("数据没有写要装备什么");

    /// <summary>Null when the item is worn.</summary>
    internal static async Task<string?> EquipAsync(QuestStepContext context, IQuestInteractionGame game, uint item, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            if (await game.IsEquippedAsync(item, ct).ConfigureAwait(false))
                return null;
            await QuestStepWaits.FreeOfAsync(context, QuestStepWaits.Busy | QuestPlayerState.InCombat, TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            await context.Game.EquipItemAsync(item, ct).ConfigureAwait(false);
            await QuestStepWaits.UntilAsync(context, token => game.IsEquippedAsync(item, token), TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }

        return await game.IsEquippedAsync(item, ct).ConfigureAwait(false) ? null : $"没能装备道具（{item}）：身上没有，或游戏不让装备";
    }
}

/// <summary>Takes off one item.</summary>
internal sealed class UnequipItemStepHandler(IQuestInteractionGame game) : IQuestStepHandler
{
    private const int Attempts = 3;

    public int Order => QuestInteractionOrder.UnequipItem;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.UnequipItem;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.ItemId is not { } item)
            return QuestStepResult.Failed("数据没有写要卸下什么");
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            if (!await game.IsEquippedAsync(item, ct).ConfigureAwait(false))
                return QuestStepResult.Done;
            await QuestStepWaits.FreeOfAsync(context, QuestStepWaits.Busy | QuestPlayerState.InCombat, TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            await game.UnequipItemAsync(item, ct).ConfigureAwait(false);
            await context.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }

        return await game.IsEquippedAsync(item, ct).ConfigureAwait(false)
            ? QuestStepResult.Failed($"没能卸下道具（{item}）：兵装库可能满了")
            : QuestStepResult.Done;
    }
}

/// <summary>Puts on the recommended gear as a step, or before fights and duties.</summary>
internal sealed class EquipRecommendedStepHandler(bool beforeFights, Func<QuestInteractionSettings> settings) : IQuestStepHandler
{
    /// <summary>Base class, job and the crystal that makes one the other.</summary>
    private static readonly (uint Class, uint Job, uint Crystal)[] Crystals =
    [
        (1, 19, 4542), (2, 20, 4543), (3, 21, 4544), (4, 22, 4545), (5, 23, 4546), (6, 24, 4547), (7, 25, 4548), (26, 27, 4549), (29, 30, 7886),
    ];

    public int Order => beforeFights ? QuestInteractionOrder.EquipBeforeFight : QuestInteractionOrder.EquipRecommended;

    public bool Handles(QuestStepContext context)
    {
        if (!beforeFights)
            return context.Step.Type is QuestStepType.EquipRecommended;
        return settings().EquipBeforeFights
            && context.Step.Type is QuestStepType.Duty or QuestStepType.SinglePlayerDuty or QuestStepType.Combat
            // Gear the quest asks for stays on.
            && context.SequenceSteps.All(static step => step.Type is not QuestStepType.EquipItem);
    }

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if ((await context.Game.StateAsync(ct).ConfigureAwait(false) & (QuestPlayerState.InCombat | QuestPlayerState.InDuty)) != 0)
            return QuestStepResult.Done;
        if (!beforeFights && await QuestJobs.IsOtherClassAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        await QuestStepWaits.IdleAsync(context, QuestStepWaits.IdleLimit, ct).ConfigureAwait(false);
        if (beforeFights)
            await TakeCrystalAsync(context, ct).ConfigureAwait(false);
        // Better gear is a help, not a condition.
        if (!await context.Game.EquipRecommendedAsync(ct).ConfigureAwait(false))
            context.Report("没能换上推荐装备，继续做任务");
        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }

    private static async Task TakeCrystalAsync(QuestStepContext context, CancellationToken ct)
    {
        var current = (await context.Game.JobAsync(ct).ConfigureAwait(false)).ClassJob;
        var entry = Crystals.FirstOrDefault(crystal => crystal.Class == current);
        if (entry.Crystal == 0
            || await context.Game.AcceptJobsAsync(context.Quest, ct).ConfigureAwait(false) is not { } jobs
            || !jobs.Contains(entry.Job)
            || (await context.Game.ItemStockAsync(entry.Crystal, ct).ConfigureAwait(false)).Total <= 0)
            return;
        if (!await context.Game.EquipItemAsync(entry.Crystal, ct).ConfigureAwait(false))
            return;
        if (await QuestStepWaits.UntilAsync(
                context,
                async token => (await context.Game.JobAsync(token).ConfigureAwait(false)).ClassJob == entry.Job,
                TimeSpan.FromSeconds(5),
                ct).ConfigureAwait(false))
            await context.Game.SaveGearsetAsync(true, ct).ConfigureAwait(false);
    }
}

/// <summary>Hands the next quest a hand-in names to whoever wants it; nothing is accepted by itself.</summary>
internal sealed class NextQuestStepHandler(IQuestNextSink? sink) : IQuestStepHandler
{
    public int Order => QuestInteractionOrder.NextQuest;

    public bool Handles(QuestStepContext context) =>
        sink is not null && context.Step is { Type: QuestStepType.CompleteQuest, NextQuestId: not null };

    public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (QuestElementId.FromQuestRow(context.Step.NextQuestId ?? 0) is { } next && next != context.Quest)
            sink?.SetNext(context.Quest, next);
        return Task.FromResult(QuestStepResult.Done);
    }
}
