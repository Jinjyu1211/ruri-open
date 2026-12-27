using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>
/// Gathers the items of a step with ruri's own engine: chooses the point, changes the class, goes through the point's
/// travel steps with the same handlers as any step, then gathers.
/// </summary>
/// <param name="point">Own data of a point.</param>
/// <param name="pointsWithQuestItem">Points whose own data lists the item.</param>
/// <param name="handlers">All step handlers; asked when a step runs, as this one is among them.</param>
public sealed class QuestGatherHandler(
    Func<uint, QuestGatheringPoint?> point,
    Func<uint, IEnumerable<uint>> pointsWithQuestItem,
    Func<IReadOnlyList<IQuestStepHandler>> handlers) : IQuestStepHandler
{
    private static readonly TimeSpan TerritoryLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StockLimit = TimeSpan.FromSeconds(3);

    public int Order => QuestStepOrder.Gather;

    public bool Handles(QuestStepContext context) => context.Step.Type == QuestStepType.Gather;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.ItemsToGather.Count == 0)
            return QuestStepResult.Failed("数据没有写要采什么");
        foreach (var item in context.Step.ItemsToGather)
        {
            if (await IsOwnedAsync(context, item, ct).ConfigureAwait(false))
                continue;
            var result = await GatherAsync(context, item, ct).ConfigureAwait(false);
            if (result.Outcome != QuestStepOutcome.Done)
                return result;
        }

        return QuestStepResult.Done;
    }

    internal static async Task<bool> IsOwnedAsync(QuestStepContext context, QuestGatherItem item, CancellationToken ct)
    {
        var owned = item.Collectability is { } collectability and > 0
            ? await context.Game.CollectableStockAsync(item.ItemId, collectability, ct).ConfigureAwait(false)
            : (await context.Game.ItemStockAsync(item.ItemId, ct).ConfigureAwait(false)).Total;
        return owned >= item.ItemCount;
    }

    private async Task<QuestStepResult> GatherAsync(QuestStepContext context, QuestGatherItem item, CancellationToken ct)
    {
        var (found, job) = await ChooseAsync(context, item.ItemId, ct).ConfigureAwait(false);
        if (job == 0)
            return QuestStepResult.Failed("不知道这件物品在哪采、用哪个职业");
        if (await QuestJobs.EnsureAsync(context, job, ct).ConfigureAwait(false) is { } noJob)
            return QuestStepResult.Failed(noJob);
        if (found is not null)
        {
            var travelled = await TravelAsync(context, found, ct).ConfigureAwait(false);
            if (travelled.Outcome != QuestStepOutcome.Done)
                return travelled;
        }

        context.Report("采集任务物品");
        var why = await context.Work.GatherAsync(item, found, job, ct).ConfigureAwait(false);
        var owned = await QuestStepWaits.UntilAsync(
            context, token => IsOwnedAsync(context, item, token), StockLimit, ct).ConfigureAwait(false);
        if (!owned)
            return QuestStepResult.Failed(why is null ? "采集结束了，但数量还不够" : $"采集没有完成：{why}");
        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }

    /// <summary>The step's point, else a point of the item that has own data, for the class that fits best.</summary>
    private async Task<(QuestGatheringPoint? Point, uint Job)> ChooseAsync(QuestStepContext context, uint item, CancellationToken ct)
    {
        var accepted = (await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false)).AcceptedClassJob;
        var current = (await context.Game.JobAsync(ct).ConfigureAwait(false)).ClassJob;
        uint[] wishes = [accepted, current, context.Options.GatheringJob];
        var sources = await context.Game.GatherSourcesAsync(item, ct).ConfigureAwait(false) ?? [];

        var candidates = new List<(QuestGatheringPoint? Point, uint Job)>();
        if (context.Step.GatheringPoint is { } named)
        {
            var data = point(named);
            var known = sources.FirstOrDefault(source => source.Point == named).ClassJob;
            candidates.Add((data, known != 0 ? known : JobOf(data)));
        }
        else
        {
            foreach (var source in sources)
                candidates.Add((point(source.Point), source.ClassJob));
            foreach (var id in pointsWithQuestItem(item))
            {
                if (point(id) is { } data)
                    candidates.Add((data, JobOf(data)));
            }
        }

        var best = candidates
            .Where(static candidate => candidate.Job != 0)
            .OrderBy(static candidate => candidate.Point is null)
            .ThenBy(candidate => Array.IndexOf(wishes, candidate.Job) is var rank and >= 0 ? rank : wishes.Length)
            .FirstOrDefault();
        if (best.Job != 0)
            return best;
        // Nothing is known about the item: the engine may still know it, with a class the step points to.
        var fallback = RequiredJob(context);
        return (candidates.FirstOrDefault().Point, fallback != 0 ? fallback : wishes.FirstOrDefault(static job => job is QuestJobs.Miner or QuestJobs.Botanist));
    }

    private static uint RequiredJob(QuestStepContext context)
    {
        var jobs = context.Step.RequiredQuestAcceptedJob.Concat(context.Step.RequiredCurrentJob)
            .SelectMany(context.Names.ClassJobs)
            .Where(static job => job is QuestJobs.Miner or QuestJobs.Botanist)
            .Distinct()
            .ToArray();
        return jobs.Length == 1 ? jobs[0] : 0;
    }

    private static uint JobOf(QuestGatheringPoint? data)
    {
        if (data is null)
            return 0;
        if (data.NameEn.EndsWith("_MIN", StringComparison.Ordinal))
            return QuestJobs.Miner;
        return data.NameEn.EndsWith("_BTN", StringComparison.Ordinal) ? QuestJobs.Botanist : 0;
    }

    private async Task<QuestStepResult> TravelAsync(QuestStepContext context, QuestGatheringPoint data, CancellationToken ct)
    {
        if (data.Steps.Count == 0)
            return QuestStepResult.Done;
        var steps = data.Steps.ToArray();
        if (data.Groups.SelectMany(static group => group.Nodes).SelectMany(static node => node.Locations).FirstOrDefault() is { } first)
            steps[0] = steps[0] with { Position = steps[0].Position ?? first.Position, Fly = steps[0].Fly ?? true };
        var all = handlers().OrderBy(static handler => handler.Order).ToArray();
        try
        {
            for (var index = 0; index < steps.Length; index++)
            {
                var inner = context with { Step = steps[index], StepIndex = index, SequenceSteps = steps };
                context.Windows.SetStep(inner);
                var result = await RunTravelStepAsync(inner, all, ct).ConfigureAwait(false);
                if (result.Outcome is not (QuestStepOutcome.Done or QuestStepOutcome.Skipped))
                    return result;
            }
        }
        finally
        {
            context.Windows.SetStep(context);
        }

        return await QuestStepWaits.TerritoryAsync(context, [steps[^1].Territory], TerritoryLimit, ct).ConfigureAwait(false)
            ? QuestStepResult.Done
            : QuestStepResult.Retry("没有到达采集点所在的地图");
    }

    private async Task<QuestStepResult> RunTravelStepAsync(
        QuestStepContext context, IReadOnlyList<IQuestStepHandler> all, CancellationToken ct)
    {
        if (context.Step.TargetTerritory is { } target && target != context.Step.Territory
            && await context.Game.TerritoryAsync(ct).ConfigureAwait(false) == target)
            return QuestStepResult.Skipped("已经在目标地图");
        foreach (var handler in all)
        {
            if (ReferenceEquals(handler, this) || !handler.Handles(context))
                continue;
            var result = await handler.RunAsync(context, ct).ConfigureAwait(false);
            if (result.Outcome != QuestStepOutcome.Done)
                return result;
        }

        return QuestStepResult.Done;
    }
}

/// <summary>Fishes with ruri's own engine until the items are owned or the quest has what it wants.</summary>
public sealed class QuestFishHandler : IQuestStepHandler
{
    private static readonly TimeSpan Watch = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan StockLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);

    /// <summary>For quests that only count the quest variables.</summary>
    private static readonly QuestGatherItem Anything = new() { ItemId = 0, ItemCount = 0 };

    public int Order => QuestStepOrder.Fish;

    public bool Handles(QuestStepContext context) => context.Step.Type == QuestStepType.Fish;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        var flags = QuestVariableFlags.IsValid(step.CompletionFlags);
        if (step.ItemsToGather.Count == 0 && !flags)
            return QuestStepResult.Failed("数据没有写要钓什么");
        var items = step.ItemsToGather.Count > 0 ? step.ItemsToGather : [Anything];
        var prepared = false;
        foreach (var item in items)
        {
            if (await IsEnoughAsync(context, item, ct).ConfigureAwait(false))
                continue;
            if (!prepared)
            {
                if (!await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
                    return QuestStepResult.Retry("没能下坐骑");
                if (await QuestJobs.EnsureAsync(context, QuestJobs.Fisher, ct).ConfigureAwait(false) is { } noJob)
                    return QuestStepResult.Failed(noJob);
                prepared = true;
            }

            context.Report("钓任务要的鱼");
            var why = await FishAsync(context, item, ct).ConfigureAwait(false);
            if (!await QuestStepWaits.UntilAsync(
                    context, token => IsEnoughAsync(context, item, token), StockLimit, ct).ConfigureAwait(false))
                return QuestStepResult.Failed(why is null ? "钓鱼结束了，但数量还不够" : $"钓鱼没有完成：{why}");
        }

        return QuestStepResult.Done;
    }

    private static async Task<bool> IsEnoughAsync(QuestStepContext context, QuestGatherItem item, CancellationToken ct) =>
        (item.ItemId != 0 && await QuestGatherHandler.IsOwnedAsync(context, item, ct).ConfigureAwait(false))
        || await QuestStepWaits.FlagsMatchAsync(context, ct).ConfigureAwait(false)
        || await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false);

    /// <summary>Runs the engine and ends it when the quest is satisfied or the limit is over.</summary>
    private static async Task<string?> FishAsync(QuestStepContext context, QuestGatherItem item, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fishing = context.Work.FishAsync(item, stop.Token);
        string? limit = null;
        try
        {
            for (var waited = TimeSpan.Zero; !fishing.IsCompleted; waited += Watch)
            {
                if (waited >= Limit)
                {
                    limit = $"{Limit.TotalMinutes:0} 分钟没有钓够";
                    break;
                }

                if (await IsEnoughAsync(context, item, ct).ConfigureAwait(false))
                    break;
                await Task.WhenAny(fishing, context.Delay(Watch, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        catch
        {
            // The engine has to be out of the water before anything else starts.
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAny(fishing, Task.Delay(StopLimit, CancellationToken.None)).ConfigureAwait(false);
            _ = fishing.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }

        if (!fishing.IsCompleted)
            await stop.CancelAsync().ConfigureAwait(false);

        try
        {
            return await fishing.ConfigureAwait(false) ?? limit;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return limit;
        }
    }
}

/// <summary>Crafts what is missing with ruri's own engine, which changes to a class that can.</summary>
public sealed class QuestCraftHandler : IQuestStepHandler
{
    private static readonly TimeSpan StockLimit = TimeSpan.FromSeconds(5);

    public int Order => QuestStepOrder.Craft;

    public bool Handles(QuestStepContext context) => context.Step.Type == QuestStepType.Craft;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step is not { ItemId: { } item, ItemCount: { } count })
            return QuestStepResult.NeedsPlayer("数据没有写要做什么，这一步要你自己做");
        var (missing, highQuality) = await MissingAsync(context.Game, context.Step, ct).ConfigureAwait(false);
        if (missing <= 0)
            return QuestStepResult.Done;
        if (!await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能下坐骑");
        context.Report("制作任务物品");
        var why = await context.Work.CraftAsync(item, missing, highQuality, ct).ConfigureAwait(false);
        if (await QuestStepWaits.UntilAsync(
                context,
                async token => await OwnedAsync(context.Game, item, highQuality, token).ConfigureAwait(false) >= count,
                StockLimit,
                ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        return QuestStepResult.Failed(why is null ? "制作结束了，但数量还不够" : $"制作没有完成：{why}");
    }

    /// <summary>How many the step still needs.</summary>
    internal static async Task<(int Missing, bool HighQuality)> MissingAsync(IQuestGame game, QuestStep step, CancellationToken ct)
    {
        if (step is not { ItemId: { } item, ItemCount: { } count })
            return (0, false);
        // Quests that ask for high quality do not say so in the data (2026-11-24, quest 2614); one that does
        // not ask takes it as well.
        var highQuality = step.ItemQuality == QuestItemQuality.HighQuality
            || (step.ItemQuality is null && await game.CanBeHighQualityAsync(item, ct).ConfigureAwait(false));
        return (count - await OwnedAsync(game, item, highQuality, ct).ConfigureAwait(false), highQuality);
    }

    private static async Task<int> OwnedAsync(IQuestGame game, uint item, bool highQuality, CancellationToken ct)
    {
        var stock = await game.ItemStockAsync(item, ct).ConfigureAwait(false);
        return highQuality ? stock.HighQuality : stock.Total;
    }
}
