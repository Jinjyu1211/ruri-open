using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Ruri.Quests.Movement;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Allied;

/// <summary>A daily the society offers today.</summary>
/// <param name="Issuer">Data id of the npc that offers it.</param>
/// <param name="Rank">Rank it asks for.</param>
public sealed record AlliedDaily(QuestElementId Quest, string Name, uint Issuer, int Rank);

/// <summary>Dailies of one society as the game has them now.</summary>
/// <param name="Rank">0 = not unlocked.</param>
/// <param name="Allowance">Dailies of all societies that can still be accepted today.</param>
/// <param name="JournalRoom">Quests that still fit into the journal.</param>
/// <param name="Offered">Neither accepted nor done today.</param>
/// <param name="Accepted">In the journal.</param>
public sealed record AlliedDailyState(
    uint Tribe, string Name, int Rank, int Allowance, int JournalRoom, IReadOnlyList<AlliedDaily> Offered, IReadOnlyList<AlliedDaily> Accepted);

/// <summary>Reads the dailies; implementations marshal to the game thread.</summary>
public interface IAlliedDailyGame
{
    /// <summary>Null when the society is unknown or the game data is not loaded.</summary>
    Task<AlliedDailyState?> ReadAsync(uint tribe, CancellationToken ct);
}

/// <summary>Items a daily still needs made.</summary>
/// <param name="Job">Class the daily was accepted with; 0 = unknown.</param>
public sealed record AlliedCraft(AlliedDaily Daily, uint ItemId, int Count, bool HighQuality, uint Job);

public sealed record AlliedDailyRequest
{
    /// <summary>BeastTribe row.</summary>
    public required uint Tribe { get; init; }

    /// <summary>Dailies accepted at most; the ones in the journal are done in any case.</summary>
    public int Maximum { get; init; } = 3;

    /// <summary>Which dailies may be accepted and done; null = all that have a path.</summary>
    public Func<AlliedDaily, bool>? Include { get; init; }

    /// <summary>Changes to the class the daily is accepted and done with; tells why it cannot. Null = any class.</summary>
    public Func<AlliedDaily, CancellationToken, Task<string?>>? UseJob { get; init; }

    /// <summary>
    /// Makes the items of several dailies in one order, as far as their materials are there. What it leaves out every
    /// daily makes for itself. Null on success, otherwise why not.
    /// </summary>
    public Func<IReadOnlyList<AlliedCraft>, CancellationToken, Task<string?>>? Craft { get; init; }
}

/// <param name="Detail">Plain Chinese summary.</param>
/// <param name="HandedIn">Dailies that were completed.</param>
/// <param name="Results">Last result of every daily that was tried.</param>
public sealed record AlliedDailyResult(string Detail, int HandedIn, IReadOnlyList<QuestRunResult> Results)
{
    public bool Success => Results.All(static result => result.Success);
}

/// <summary>
/// Does today's dailies of a society: accepts them all, goes around once for everything they want (crafts in one order),
/// then hands them all in (Ixal and Sahagin dailies are done one by one). A daily that
/// cannot be done is left in the journal, and the others go on.
/// </summary>
public sealed class AlliedDailyRunner
{
    /// <summary>Fails one after the other that end the run: something is wrong beyond a single quest.</summary>
    private const int MaxFailures = 2;

    /// <summary>Stops of the tour for each daily at most.</summary>
    private const int MaxStops = 12;

    /// <summary>Reads fail while a zone loads; tried again every second.</summary>
    private const int MaxReads = 60;

    private readonly IAlliedDailyGame _dailies;
    private readonly IQuestGame _game;
    private readonly Func<QuestElementId, QuestPath?> _path;
    private readonly Func<QuestElementId, QuestRunGoal, CancellationToken, Task<QuestRunResult>> _run;

    /// <param name="run">Runs one quest as far as asked (<see cref="QuestRunner.RunAsync(QuestElementId, QuestRunGoal, QuestEngineOptions, Action{string}, CancellationToken)"/>).</param>
    public AlliedDailyRunner(
        IAlliedDailyGame dailies, IQuestGame game, Func<QuestElementId, QuestPath?> path,
        Func<QuestElementId, QuestRunGoal, CancellationToken, Task<QuestRunResult>> run)
    {
        _dailies = dailies ?? throw new ArgumentNullException(nameof(dailies));
        _game = game ?? throw new ArgumentNullException(nameof(game));
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _run = run ?? throw new ArgumentNullException(nameof(run));
    }

    /// <summary>Tells steps of other classes apart; without it all steps count for the order of the tour.</summary>
    public IQuestNameResolver? Names { get; init; }

    /// <summary>Where a gather step without a position leads, in order; only for the order of the tour.</summary>
    public Func<QuestStep, uint, CancellationToken, Task<IReadOnlyList<TourPlace>>>? GatherPlaces { get; init; }

    /// <summary>Delay of all waits, so tests run without real time.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public async Task<AlliedDailyResult> RunAsync(AlliedDailyRequest request, Action<string> report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(report);
        if (await ReadAsync(() => _dailies.ReadAsync(request.Tribe, ct), ct).ConfigureAwait(false) is not { } state)
            return new AlliedDailyResult("读不到友好部族的日常", 0, []);
        if (state.Rank <= 0)
            return new AlliedDailyResult($"{state.Name}还没有解锁", 0, []);

        var run = new Run(this, request, report);
        await AcceptAsync(request, state, run, ct).ConfigureAwait(false);
        // What was accepted is read again: a refused accept must not be taken for done.
        var now = await ReadAsync(() => _dailies.ReadAsync(request.Tribe, ct), ct).ConfigureAwait(false) ?? state;
        var open = now.Accepted.Where(daily => MayDo(request, daily)).ToList();
        if (open.Count == 0)
            return run.Result(state.Name, "没有能自动做的日常");
        // Dailies that could not be accepted say nothing about the ones in the journal.
        run.Begin();
        await DoAsync(state.Name, request, open, run, ct).ConfigureAwait(false);
        return run.Result(state.Name, "没有做成");
    }

    private async Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await read().ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (attempt < MaxReads)
            {
                await Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
    }

    private bool MayDo(AlliedDailyRequest request, AlliedDaily daily) =>
        _path(daily.Quest) is { Disabled: false } && request.Include?.Invoke(daily) != false;

    private async Task AcceptAsync(AlliedDailyRequest request, AlliedDailyState state, Run run, CancellationToken ct)
    {
        var room = Math.Min(Math.Min(request.Maximum, state.Allowance), state.JournalRoom);
        // The npc of the highest rank gives the most reputation; its dailies are accepted in one visit.
        var wanted = state.Offered.Where(daily => MayDo(request, daily))
            .OrderByDescending(static daily => daily.Rank).ThenBy(static daily => daily.Issuer).ThenBy(static daily => daily.Quest.Value);
        foreach (var daily in wanted)
        {
            if (room <= 0 || run.Stopped)
                return;
            run.Report($"{state.Name}：接「{daily.Name}」");
            var result = await run.TryAsync(daily, QuestRunGoal.Accept, ct).ConfigureAwait(false);
            if (result.Success)
                room--;
        }
    }

    private async Task DoAsync(string society, AlliedDailyRequest request, IReadOnlyList<AlliedDaily> open, Run run, CancellationToken ct)
    {
        var batch = open.Where(static daily => AlliedSocieties.BatchOf(daily.Quest) is not null).ToList();
        if (batch.Count > 1)
        {
            run.Report($"{society}：一起做{string.Concat(batch.Select(static daily => $"「{daily.Name}」"))}");
            await TourAsync(society, request, batch, run, ct).ConfigureAwait(false);
            var ready = batch.Count(run.IsReady);
            if (ready > 1)
                run.Report($"{society}：一起交 {ready} 个日常");
        }

        // What is done already comes first and is handed in all the same.
        foreach (var daily in open.OrderBy(daily => !run.IsReady(daily)).ToArray())
        {
            if (run.HasFailed(daily) || (run.Stopped && !run.IsReady(daily)))
                continue;
            if (!run.IsReady(daily))
                run.Report($"做「{daily.Name}」");
            await run.TryAsync(daily, QuestRunGoal.Complete, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Brings the dailies to the hand-in, one sequence at a time, in the order that takes the least time.</summary>
    private async Task TourAsync(string society, AlliedDailyRequest request, IReadOnlyList<AlliedDaily> batch, Run run, CancellationToken ct)
    {
        var costs = new Dictionary<uint, AlliedTravelCost>();
        var craft = request.Craft;
        AlliedDaily? last = null;
        for (var stop = 0; stop < batch.Count * MaxStops && !run.Stopped; stop++)
        {
            var legs = new List<Leg>();
            foreach (var daily in batch.Where(daily => !run.HasFailed(daily) && !run.IsReady(daily)))
            {
                var leg = await ReadAsync(() => ReadLegAsync(daily, ct), ct).ConfigureAwait(false);
                if (leg.Stops.Count == 0)
                    run.MarkReady(daily);
                else
                    legs.Add(leg);
            }

            if (legs.Count == 0)
                return;
            var next = legs.FirstOrDefault(leg => leg.Daily == last) is { } same
                && await ReadAsync(() => MustGoOnAsync(ct), ct).ConfigureAwait(false)
                ? same
                : legs[await ReadAsync(() => NextAsync(legs, costs, ct), ct).ConfigureAwait(false)];
            var crafts = legs.SelectMany(static leg => leg.Crafts).ToArray();
            if (craft is not null && next.Crafts.Count > 0 && crafts.Length > 1
                && await craft(crafts, ct).ConfigureAwait(false) is { } why)
            {
                run.Report($"{society}：一起制作没成（{why}），改为各做各的");
                craft = null;
            }

            if (next.Daily != last)
                run.Report($"做「{next.Daily.Name}」");
            last = next.Daily;
            await run.TryAsync(
                next.Daily,
                next.Progress.Sequence == byte.MaxValue ? QuestRunGoal.PrepareHandIn : QuestRunGoal.LeaveSequence,
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>Something lent or carried would be lost on the way to another daily.</summary>
    private async Task<bool> MustGoOnAsync(CancellationToken ct)
    {
        if (AlliedSocieties.Mounts.ContainsKey(await _game.MountIdAsync(ct).ConfigureAwait(false)))
            return true;
        foreach (var status in MoveRules.SprintBlockingStatuses)
        {
            if (await _game.HasStatusAsync(status, ct).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    private async Task<int> NextAsync(IReadOnlyList<Leg> legs, Dictionary<uint, AlliedTravelCost> costs, CancellationToken ct)
    {
        if (legs.Count == 1)
            return 0;
        TourPlace? start = await _game.PositionAsync(ct).ConfigureAwait(false) is { } position
            ? new TourPlace(await _game.TerritoryAsync(ct).ConfigureAwait(false), position)
            : null;
        var end = legs[0].HandIn;
        var places = legs.SelectMany(static leg => leg.Stops).SelectMany(static stop => stop.Places).ToList();
        if (end is { } handIn)
            places.Add(handIn);
        foreach (var territory in places.Select(static place => place.Territory).Distinct().Where(territory => !costs.ContainsKey(territory)).ToArray())
            costs[territory] = await AlliedTravelCost.LoadAsync(_game, [territory], ct).ConfigureAwait(false);
        return AlliedTour.Order(
            start, legs.Select(static leg => leg.Stops).ToArray(), end, (from, to) => costs[to.Territory].Between(from, to))[0];
    }

    /// <summary>What a daily still asks for, up to its hand-in.</summary>
    private async Task<Leg> ReadLegAsync(AlliedDaily daily, CancellationToken ct)
    {
        var progress = await _game.ProgressAsync(daily.Quest, ct).ConfigureAwait(false);
        var stops = new List<TourStop>();
        IReadOnlyList<AlliedCraft> crafts = [];
        TourPlace? handIn = null;
        foreach (var sequence in _path(daily.Quest)!.Sequences
                     .Where(sequence => sequence.Sequence >= progress.Sequence).OrderBy(static sequence => sequence.Sequence))
        {
            var current = sequence.Sequence == progress.Sequence;
            var last = sequence.Sequence == byte.MaxValue;
            var work = last ? QuestRunner.WorkBeforeHandIn(sequence.Steps) : sequence.Steps.Count;
            if (last && sequence.Steps.Skip(work).FirstOrDefault(static step => step.Position is not null) is { Position: { } goal } hand)
                handIn = new TourPlace(hand.Territory, goal);
            var steps = sequence.Steps.Take(work).Where(step => Applies(step, progress, current)).ToArray();
            if (last && steps.Length == 0)
                continue;
            var (places, leading) = await PlacesAsync(steps, progress.AcceptedClassJob, ct).ConfigureAwait(false);
            if (current)
                crafts = await MissingAsync(daily, leading, progress.AcceptedClassJob, ct).ConfigureAwait(false);
            stops.Add(new TourStop(places, current ? crafts.Count > 0 : leading.Count > 0));
        }

        return new Leg(daily, progress, stops, crafts, handIn);
    }

    /// <summary>Where the steps lead, and the crafts among them that come before any trip.</summary>
    private async Task<(IReadOnlyList<TourPlace> Places, IReadOnlyList<QuestStep> Crafts)> PlacesAsync(
        IReadOnlyList<QuestStep> steps, uint job, CancellationToken ct)
    {
        var places = new List<TourPlace>();
        var crafts = new List<QuestStep>();
        foreach (var step in steps)
        {
            if (step.Type == QuestStepType.Craft && places.Count == 0)
                crafts.Add(step);
            if (step.Position is { } position)
                places.Add(new TourPlace(step.Territory, position));
            else if (step.Type == QuestStepType.Gather && GatherPlaces is { } gather)
                places.AddRange(await gather(step, job, ct).ConfigureAwait(false));
        }

        return (places, crafts);
    }

    private bool Applies(QuestStep step, QuestProgress progress, bool current)
    {
        if (step.Disabled
            || (Names is { } names && QuestStepRules.MatchesJob(step.RequiredQuestAcceptedJob, progress.AcceptedClassJob, names) == QuestConditionState.NotMet))
            return false;
        // Later sequences begin with other variables.
        if (!current || progress.Variables is not { Count: > 0 } variables)
            return true;
        var bytes = variables.ToArray();
        return !QuestStepRules.IsCompletedByFlags(step, bytes) && QuestStepRules.MeetsRequiredVariables(step, bytes);
    }

    private async Task<IReadOnlyList<AlliedCraft>> MissingAsync(
        AlliedDaily daily, IReadOnlyList<QuestStep> steps, uint job, CancellationToken ct)
    {
        var result = new List<AlliedCraft>();
        foreach (var step in steps)
        {
            var (missing, highQuality) = await QuestCraftHandler.MissingAsync(_game, step, ct).ConfigureAwait(false);
            if (missing > 0 && step.ItemId is { } item)
                result.Add(new AlliedCraft(daily, item, missing, highQuality, job));
        }

        return result;
    }

    /// <param name="Crafts">What its present sequence begins with making.</param>
    private sealed record Leg(
        AlliedDaily Daily, QuestProgress Progress, IReadOnlyList<TourStop> Stops, IReadOnlyList<AlliedCraft> Crafts, TourPlace? HandIn);

    /// <summary>What has been tried so far.</summary>
    private sealed class Run(AlliedDailyRunner owner, AlliedDailyRequest request, Action<string> report)
    {
        private readonly Dictionary<QuestElementId, QuestRunResult> _results = [];
        private readonly HashSet<QuestElementId> _ready = [];
        private readonly HashSet<QuestElementId> _handedIn = [];
        private int _failures;

        public bool Stopped { get; private set; }

        public void Report(string text) => report(text);

        public void Begin()
        {
            _failures = 0;
            Stopped = false;
        }

        public bool HasFailed(AlliedDaily daily) => _results.TryGetValue(daily.Quest, out var result) && !result.Success;

        public bool IsReady(AlliedDaily daily) => _ready.Contains(daily.Quest);

        public void MarkReady(AlliedDaily daily) => _ready.Add(daily.Quest);

        public async Task<QuestRunResult> TryAsync(AlliedDaily daily, QuestRunGoal goal, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var result = request.UseJob is { } useJob && await useJob(daily, ct).ConfigureAwait(false) is { } noJob
                ? new QuestRunResult(daily.Quest, QuestRunOutcome.Blocked, $"「{daily.Name}」：{noJob}")
                : await owner._run(daily.Quest, goal, ct).ConfigureAwait(false);
            _results[daily.Quest] = result;
            if (!result.Success)
            {
                // Not being offered after all says nothing about the other dailies.
                if (result.Outcome != QuestRunOutcome.Blocked)
                    Stopped |= ++_failures >= MaxFailures;
                report(result.Detail);
                return result;
            }

            _failures = 0;
            if (result.Outcome == QuestRunOutcome.ReadyToHandIn)
                _ready.Add(daily.Quest);
            if (result.Outcome == QuestRunOutcome.Completed)
            {
                _handedIn.Add(daily.Quest);
                report(result.Detail);
            }

            return result;
        }

        public AlliedDailyResult Result(string society, string nothing)
        {
            var failed = _results.Values.Where(static result => !result.Success).ToArray();
            var text = _handedIn.Count > 0 ? $"{society}：交了 {_handedIn.Count} 个日常" : $"{society}：{nothing}";
            if (failed.Length > 0)
                text += $"；{failed.Length} 个没做成：{string.Join("；", failed.Select(static result => result.Detail))}";
            return new AlliedDailyResult(text, _handedIn.Count, [.. _results.Values]);
        }
    }
}
