using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud.Island;
using Ruri.Core.Interfaces;
using Ruri.Core.Island;
using Ruri.Core.Quests;
using Ruri.ProgressionRuns;

namespace Ruri.IslandRuns;

/// <summary>One read of the island with the proposal made from it.</summary>
internal sealed record IslandLook(
    IslandState State, IslandPlan Plan, int? Seafarer, int? Islander, int DemandDays, string? Clock, DateTimeOffset ReadAt);

/// <summary>
/// 无人岛: going there and back, reading what only loads with its window, and the owner's allowed steps.
/// Windows are opened by talking to the mammet that owns them (no window is opened from afar except the pouch);
/// a menu row is picked only when exactly one row has the expected text, and no question is ever answered with yes
/// except the two travel ones. Every step reads back what it changed and stops the run when that did not happen.
/// Pending Manual Validation.
/// </summary>
internal sealed class IslandRunner
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(8);

    private readonly ProgressionHub _hub;
    private readonly IslandObserver _observer;
    private readonly IslandDriver _driver;
    private readonly Func<INavigator?> _navigator;
    private readonly Func<CancellationToken, Task<bool>> _onHomeWorld;

    /// <summary>Back to the home world (the island cannot be reached from another one).</summary>
    private readonly Func<CancellationToken, Task<bool>>? _goHome;
    private readonly string _demandPath;
    private readonly IPluginLog _log;
    private readonly SemaphoreSlim _demandGate = new(1, 1);
    private IslandDemandLog? _demand;

    public IslandRunner(
        ProgressionHub hub,
        IslandObserver observer,
        IslandDriver driver,
        Func<INavigator?> navigator,
        Func<CancellationToken, Task<bool>> onHomeWorld,
        string demandPath,
        IPluginLog log,
        Func<CancellationToken, Task<bool>>? goHome = null)
    {
        _goHome = goHome;
        _hub = hub;
        _observer = observer;
        _driver = driver;
        _navigator = navigator;
        _onHomeWorld = onHomeWorld;
        _demandPath = demandPath;
        _log = log;
    }

    public IslandCatalog Catalog => _observer.Catalog;

    public IslandDriver Driver => _driver;

    private void Report(string text) => _hub.Report($"无人岛：{text}");

    // ---------------- travel ----------------

    /// <summary>Why a trip cannot start now; null when it can (or when already there).</summary>
    public async Task<string?> ObstacleAsync(CancellationToken cancellationToken)
    {
        if (await OnIslandAsync(cancellationToken).ConfigureAwait(false))
            return null;
        var quest = await _hub.Game.Journal.IsQuestCompleteAsync(IslandPlaces.UnlockQuest, cancellationToken).ConfigureAwait(false);
        var home = await _onHomeWorld(cancellationToken).ConfigureAwait(false);
        var (position, busy) = await _hub.Game.ReadStandingAsync(cancellationToken).ConfigureAwait(false);
        return IslandPlaces.Obstacle(quest, home, busy || position is null);
    }

    public async Task<bool> OnIslandAsync(CancellationToken cancellationToken)
        => await _driver.PresenceAsync(cancellationToken).ConfigureAwait(false) is { Territory: IslandPlaces.Territory, InSanctuary: true };

    public async Task<string> GoAsync(CancellationToken cancellationToken)
    {
        if (await OnIslandAsync(cancellationToken).ConfigureAwait(false))
            return await ArrivedAsync(cancellationToken).ConfigureAwait(false);
        if (_goHome is not null && !await _onHomeWorld(cancellationToken).ConfigureAwait(false))
        {
            Report("先回原服");
            await _goHome(cancellationToken).ConfigureAwait(false);
        }

        if (await ObstacleAsync(cancellationToken).ConfigureAwait(false) is { } obstacle)
            throw new ProgressionException(obstacle);
        var ferry = new QuestNpcLocation(IslandPlaces.FerryNpc, IslandPlaces.FerryName, IslandPlaces.FerryTerritory, IslandPlaces.FerryPosition);
        Report("去找摆渡员巴尔丁");
        await _hub.GoToQuestNpcAsync(ferry, cancellationToken).ConfigureAwait(false);
        await TalkAsync(IslandPlaces.FerryNpc, IslandPlaces.FerryName, cancellationToken).ConfigureAwait(false);
        Report("坐船去岛上");
        var picked = false;
        await UntilAsync(async () =>
        {
            if (await OnIslandAsync(cancellationToken).ConfigureAwait(false))
                return true;
            if (await _driver.QuestionAsync(cancellationToken).ConfigureAwait(false) is { } question)
            {
                if (!picked || !question.Contains(IslandPlaces.GoQuestion, StringComparison.Ordinal))
                    await RefuseAsync(question, cancellationToken).ConfigureAwait(false);
                else
                    await _hub.Game.ConfirmYesnoAsync([IslandPlaces.GoQuestion], cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (await PickAsync(IslandPlaces.GoRow, IslandPlaces.FerryName, cancellationToken).ConfigureAwait(false))
                picked = true;
            else
                await _hub.Game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }, TimeSpan.FromSeconds(60), "没能坐船到岛上", cancellationToken).ConfigureAwait(false);
        return await ArrivedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ArrivedAsync(CancellationToken cancellationToken)
    {
        await _hub.Game.WaitIdleAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var presence = await _driver.PresenceAsync(cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < 60 && presence is not { Rank: > 0 }; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            presence = await _driver.PresenceAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!presence.InSanctuary || presence.Rank == 0)
            throw await FailAsync("到了岛上，但岛屿数据没有载入", cancellationToken).ConfigureAwait(false);
        return presence.OwnIsland ? $"到了自己的岛上（等级 {presence.Rank}）。" : "现在在别人的岛上，只能看，不能操作。";
    }

    public async Task<string> LeaveAsync(CancellationToken cancellationToken)
    {
        if (!await OnIslandAsync(cancellationToken).ConfigureAwait(false))
            return "本来就不在岛上。";
        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
        Report("去码头离岛");
        await WalkAsync(IslandPlaces.ExitPosition, "离岛的码头", cancellationToken).ConfigureAwait(false);
        await TalkAsync(IslandPlaces.ExitObject, "离岛的船", cancellationToken).ConfigureAwait(false);
        await UntilAsync(async () =>
        {
            if (!await OnIslandAsync(cancellationToken).ConfigureAwait(false))
                return (await _driver.PresenceAsync(cancellationToken).ConfigureAwait(false)).Territory is not (0 or IslandPlaces.Territory);
            if (await _driver.QuestionAsync(cancellationToken).ConfigureAwait(false) is { } question)
            {
                if (question.Contains(IslandPlaces.ExitQuestion, StringComparison.Ordinal))
                    await _hub.Game.ConfirmYesnoAsync([IslandPlaces.ExitQuestion], cancellationToken).ConfigureAwait(false);
                else
                    await RefuseAsync(question, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _hub.Game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
            }

            return false;
        }, TimeSpan.FromSeconds(45), "没能离开小岛", cancellationToken).ConfigureAwait(false);
        await _hub.Game.WaitIdleAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return "离岛了，回到莫拉比造船厂。";
    }

    // ---------------- reading ----------------

    /// <summary>Reads memory; on the island it also has the supply board brought up to date and the pouch loaded.</summary>
    public async Task<IslandLook> LookAsync(bool load, CancellationToken cancellationToken)
    {
        if (load && await _driver.PresenceAsync(cancellationToken).ConfigureAwait(false) is { InSanctuary: true, OwnIsland: true, Rank: > 0 })
        {
            if (!await _driver.RefreshDemandAsync(cancellationToken).ConfigureAwait(false))
                _log.Warning($"[Island] Supply board did not come: {await _driver.DumpAsync(cancellationToken).ConfigureAwait(false)}");
            if (!await _driver.LoadPouchAsync(cancellationToken).ConfigureAwait(false))
                _log.Warning("[Island] Pouch counts did not load.");
        }

        var state = await _observer.ReadAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var season = IslandDemandLog.SeasonOf(now);
        string? clock = null;
        await _demandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        IslandPlan plan;
        int days;
        try
        {
            var log = _demand ??= File.Exists(_demandPath)
                ? IslandDemandLog.Parse(await File.ReadAllTextAsync(_demandPath, cancellationToken).ConfigureAwait(false))
                : new IslandDemandLog();
            // The day is only there when the client's one is confirmed by the clock.
            if (state is { Board: { } board, Day: { } day })
            {
                if (day == IslandDemandLog.DayOf(now))
                {
                    log.Add(season, day, board);
                    await File.WriteAllTextAsync(_demandPath, log.Serialize(), cancellationToken).ConfigureAwait(false);
                }
            }
            else if (state.Board is not null)
            {
                clock = "供需表读到了，但工房数据没有载入，这次没有记录（点「预览」会打开工房面板）。";
            }

            days = log.Season == season ? log.Days : 0;
            plan = await Task.Run(() => IslandPlanner.Plan(_observer.Catalog, state, log, season), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _demandGate.Release();
        }

        return new IslandLook(
            state,
            plan,
            await _driver.CowriesAsync(IslandCosts.SeafarerCowry, cancellationToken).ConfigureAwait(false),
            await _driver.CowriesAsync(IslandCosts.IslanderCowry, cancellationToken).ConfigureAwait(false),
            days,
            clock,
            now);
    }

    /// <summary>Opens the workshop and granary windows by talking to their mammets, reads, closes them. Changes nothing.</summary>
    public async Task<IslandLook> OpenAndLookAsync(CancellationToken cancellationToken)
    {
        await NeedOwnIslandAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var notes = new List<string>();
            var agendaOpen = await OpenAsync(IslandPlaces.Workshop, IslandDriver.AgendaAddon, cancellationToken).ConfigureAwait(false);
            if (!agendaOpen)
                notes.Add($"{IslandPlaces.Workshop.Missing}。");
            var look = await LookAsync(load: true, cancellationToken).ConfigureAwait(false);
            if (!agendaOpen)
                _log.Information($"[Island] {IslandPlaces.Workshop.Missing}");
            else if (look.State.Day is { } today && await _driver.ReadAgendaAsync(today, Products(), cancellationToken).ConfigureAwait(false) is { } agenda)
            {
                _log.Information($"[Island] Agenda of cycle {agenda.Cycle}: {string.Join(" ", agenda.Entries.Select(static e => $"{e.Workshop}@{e.StartSlot}={e.ProductId}x{e.Hours}{(e.Locked ? "*" : string.Empty)}"))}");
                // The schedule of today counts in the plan; read it with the window still open.
                look = await LookAsync(load: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _log.Warning($"[Island] Agenda not read: {await _driver.DumpAsync(cancellationToken).ConfigureAwait(false)}");
            }

            await CloseAsync(cancellationToken).ConfigureAwait(false);
            if (!look.State.Granaries.Any(static g => g.Level > 0)
                || !await OpenAsync(IslandPlaces.Granary, IslandDriver.GranaryAddon, cancellationToken).ConfigureAwait(false))
            {
                notes.Add($"{IslandPlaces.Granary.Missing}。");
            }
            else
            {
                if (!await _driver.WaitGranariesAsync(cancellationToken).ConfigureAwait(false))
                    _log.Warning($"[Island] Granary window not read: {await _driver.DumpAsync(cancellationToken).ConfigureAwait(false)}");
                await CloseAsync(cancellationToken).ConfigureAwait(false);
                var after = await _observer.ReadAsync(cancellationToken).ConfigureAwait(false);
                look = look with { State = after with { Today = look.State.Today } };
            }

            if (notes.Count > 0)
                look = look with { State = look.State with { Problems = [.. look.State.Problems, .. notes] } };
            _log.Information($"[Island] {await _driver.DumpAsync(cancellationToken).ConfigureAwait(false)}");
            return look;
        }
        finally
        {
            await CloseQuietlyAsync().ConfigureAwait(false);
        }
    }

    private IReadOnlySet<int> Products() => _observer.Catalog.Products.Select(static p => p.Id).ToHashSet();

    // ---------------- the allowed steps ----------------

    public IslandActionPlan Actions(IslandLook look, IslandActionOptions options)
        => IslandActionPlanner.Build(_observer.Catalog, look.State, look.Plan, options, look.Seafarer);

    /// <summary>Does what the settings allow. Collecting comes first (it brings materials), exporting last.</summary>
    public async Task<string> RunAsync(Func<IslandActionOptions> settings, CancellationToken cancellationToken)
    {
        var options = settings();
        if (!options.Enabled)
            throw new ProgressionException("没有打开「允许操作无人岛」。");
        await GoAsync(cancellationToken).ConfigureAwait(false);
        await NeedOwnIslandAsync(cancellationToken).ConfigureAwait(false);
        var done = new List<string>();
        try
        {
            var look = await OpenAndLookAsync(cancellationToken).ConfigureAwait(false);
            var first = Actions(look, options);
            foreach (var line in IslandReport.Actions(_observer.Catalog, first))
                _log.Information($"[Island] {line}");
            if (options.CollectGranary)
                await CollectGranariesAsync(done, cancellationToken).ConfigureAwait(false);
            if (options.CollectPasture && first.Leavings > 0)
                await CollectPastureAsync(done, cancellationToken).ConfigureAwait(false);
            if (options.CollectFarm && first.CareYield > 0)
                await CollectFarmAsync(done, cancellationToken).ConfigureAwait(false);
            if (options.ManualFarm && first.Harvest.Count > 0)
                await HarvestAsync(first.Harvest, done, cancellationToken).ConfigureAwait(false);

            // Plan again with what came in. The settings may have been switched off meanwhile.
            options = settings();
            if (!options.Enabled)
                throw new ProgressionException("「允许操作无人岛」关掉了，停在这里。");
            if (options.Schedule)
                await ScheduleAsync(options, done, cancellationToken).ConfigureAwait(false);
            look = await LookAsync(load: true, cancellationToken).ConfigureAwait(false);
            var second = Actions(look, options);
            if (second.Expeditions.Count > 0)
                await SendAsync(second.Expeditions, options, done, cancellationToken).ConfigureAwait(false);
            if (second.Plantings.Count > 0)
                await PlantAsync(second.Plantings, options, done, cancellationToken).ConfigureAwait(false);
            if (options.Export)
                await ExportAsync(options, done, cancellationToken).ConfigureAwait(false);
            foreach (var reason in second.Skipped)
                done.Add($"不做：{reason}");
            return done.Count == 0 ? "岛上没有要做的事。" : string.Join("\n", done);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && done.Count > 0)
        {
            throw new ProgressionException($"{ex.Message}（已完成：{string.Join("；", done)}）");
        }
        finally
        {
            await CloseQuietlyAsync().ConfigureAwait(false);
        }
    }

    private async Task CollectGranariesAsync(List<string> done, CancellationToken cancellationToken)
    {
        var state = await _observer.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (state.GranaryRuns?.Any(static r => r.HasResources) != true
            || !await OpenOrNoteAsync(IslandPlaces.Granary, IslandDriver.GranaryAddon, done, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (!await _driver.WaitGranariesAsync(cancellationToken).ConfigureAwait(false))
            throw await FailAsync("仓库窗口没有数据", cancellationToken).ConfigureAwait(false);
        state = await _observer.ReadAsync(cancellationToken).ConfigureAwait(false);
        foreach (var run in (state.GranaryRuns ?? []).Where(static r => r.HasResources))
        {
            var gains = IslandActionPlanner.Resources(run);
            var pouch = (await _observer.ReadAsync(cancellationToken).ConfigureAwait(false)).Pouch
                ?? throw await FailAsync("开拓包没有读到，没有收仓库", cancellationToken).ConfigureAwait(false);
            if (IslandActionPlanner.Overflow(pouch, gains) is { Count: > 0 } over)
            {
                done.Add($"仓库 {run.Slot + 1} 没收：{string.Join("、", over.Select(_observer.Catalog.PouchName))} 会超过上限");
                continue;
            }

            Report($"收仓库 {run.Slot + 1}");
            if (!await _driver.CollectGranaryAsync(run.Slot, cancellationToken).ConfigureAwait(false))
                throw await FailAsync($"仓库 {run.Slot + 1} 不能收", cancellationToken).ConfigureAwait(false);
            await UntilStateAsync(s => s.GranaryRuns?.FirstOrDefault(r => r.Slot == run.Slot) is { HasResources: false }, $"仓库 {run.Slot + 1} 没有收到", cancellationToken)
                .ConfigureAwait(false);
            done.Add($"收了仓库 {run.Slot + 1}（{gains.Values.Sum()} 个）");
        }

        await CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SendAsync(IReadOnlyList<IslandExpeditionStep> steps, IslandActionOptions options, List<string> done, CancellationToken cancellationToken)
    {
        if (!await OpenOrNoteAsync(IslandPlaces.Granary, IslandDriver.GranaryAddon, done, cancellationToken).ConfigureAwait(false))
            return;
        if (!await _driver.WaitGranariesAsync(cancellationToken).ConfigureAwait(false))
            throw await FailAsync("仓库窗口没有数据", cancellationToken).ConfigureAwait(false);
        foreach (var step in steps)
        {
            Report($"仓库 {step.Granary + 1} 派去{step.Area.Name}");
            if (!await _driver.SendExpeditionAsync(step, options.CowryReserve, cancellationToken).ConfigureAwait(false))
                throw await FailAsync($"仓库 {step.Granary + 1} 不能派去{step.Area.Name}", cancellationToken).ConfigureAwait(false);
            await UntilStateAsync(s => s.GranaryRuns?.FirstOrDefault(r => r.Slot == step.Granary) is { } run && run.AreaId == step.Area.Id && run.DaysLeft == step.Days,
                $"仓库 {step.Granary + 1} 没有出发", cancellationToken).ConfigureAwait(false);
            done.Add($"仓库 {step.Granary + 1} 派去{step.Area.Name} {step.Days} 天（{step.Cost} 青船币）");
        }

        await CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CollectPastureAsync(List<string> done, CancellationToken cancellationToken)
    {
        if (!await OpenOrNoteAsync(IslandPlaces.Pasture, IslandDriver.PastureAddon, done, cancellationToken).ConfigureAwait(false))
            return;
        var state = await _observer.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (state.Animals is not { } animals || state.Pouch is not { } pouch || IslandActionPlanner.Leavings(_observer.Catalog, animals) is not { } gains)
            throw await FailAsync("牧场或开拓包没有读到，没有收", cancellationToken).ConfigureAwait(false);
        var total = gains.Values.Sum();
        if (total > 0 && IslandActionPlanner.Overflow(pouch, gains) is { Count: > 0 } over)
        {
            done.Add($"牧场没收：{string.Join("、", over.Select(_observer.Catalog.PouchName))} 会超过上限");
        }
        else if (total > 0)
        {
            Report("收牧场");
            if (!await _driver.CollectPastureAsync(cancellationToken).ConfigureAwait(false))
                throw await FailAsync("牧场不能收", cancellationToken).ConfigureAwait(false);
            await UntilStateAsync(static s => s.Animals is { } now && now.All(static a => a.Leavings1 == 0 && a.Leavings2 == 0), "牧场没有收到", cancellationToken).ConfigureAwait(false);
            done.Add($"收了牧场（{total} 个）");
        }

        await CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CollectFarmAsync(List<string> done, CancellationToken cancellationToken)
    {
        if (!await OpenOrNoteAsync(IslandPlaces.Farm, IslandDriver.FarmAddon, done, cancellationToken).ConfigureAwait(false))
            return;
        var before = (await _observer.ReadAsync(cancellationToken).ConfigureAwait(false)).Farm?.Sum(static s => s.Yield) ?? 0;
        if (before > 0)
        {
            Report("收托管的作物");
            if (!await _driver.CollectFarmAsync(cancellationToken).ConfigureAwait(false))
                throw await FailAsync("托管的作物不能收（可能会超过上限）", cancellationToken).ConfigureAwait(false);
            await UntilStateAsync(static s => s.Farm is { } now && now.All(static f => f.Yield == 0), "托管的作物没有收到", cancellationToken).ConfigureAwait(false);
            done.Add($"收了托管的作物（{before} 个）");
        }

        await CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ScheduleAsync(IslandActionOptions options, List<string> done, CancellationToken cancellationToken)
    {
        if (!await OpenOrNoteAsync(IslandPlaces.Workshop, IslandDriver.AgendaAddon, done, cancellationToken).ConfigureAwait(false))
            return;
        var known = Products();

        // Everything the agenda already holds claims materials: the rest of today, this season and the next.
        var start = await LookAsync(load: true, cancellationToken).ConfigureAwait(false);
        if (start.State.Day is not { } today)
            throw await FailAsync("工房日没有读到，没有排班", cancellationToken).ConfigureAwait(false);
        var claimed = new List<int>();
        var agendas = new Dictionary<int, IslandAgenda>();
        Report("读工房的日程");
        for (var cycle = today + 1; cycle <= 13; cycle++)
            agendas[cycle] = await AgendaAsync(cycle, known, cancellationToken).ConfigureAwait(false);
        // Today last: the window then shows today and its schedule counts in the plan.
        agendas[today] = await AgendaAsync(today, known, cancellationToken).ConfigureAwait(false);
        if (agendas[today].CycleInProgress != today)
            throw await FailAsync("工房窗口的日期和岛屿数据不一致，没有排班", cancellationToken).ConfigureAwait(false);
        claimed.AddRange(agendas.Values.SelectMany(static a => a.Entries).Where(static e => !e.Locked).Select(static e => e.ProductId));
        var look = await LookAsync(load: false, cancellationToken).ConfigureAwait(false);
        if (look.State.Pouch is not { } pouch)
            throw await FailAsync("开拓包没有读到，没有排班", cancellationToken).ConfigureAwait(false);
        var wanted = Actions(look, options).Crafts;
        if (wanted.Count == 0)
        {
            done.Add("没有排班");
            await CloseAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var day in wanted.GroupBy(static c => c.Day).OrderBy(static g => g.Key))
        {
            var (missing, conflict) = IslandSchedule.Compare(day.ToArray(), agendas[day.Key]);
            if (conflict is not null)
            {
                done.Add(conflict);
                break;
            }

            if (missing.Count == 0)
            {
                done.Add($"第 {day.Key + 1} 天已经排好了");
                continue;
            }

            var allocated = IslandSchedule.Materials(_observer.Catalog, claimed);
            if (IslandSchedule.Shortage(_observer.Catalog, missing, pouch, allocated) is { Count: > 0 } lack)
            {
                done.Add($"第 {day.Key + 1} 天没排：材料不够（{string.Join("，", lack.Select(l => $"{_observer.Catalog.PouchName(l.Key)} 差 {l.Value}"))}）");
                break;
            }

            Report($"排第 {day.Key + 1} 天的工房");
            await AgendaAsync(day.Key, known, cancellationToken).ConfigureAwait(false);
            var entered = new List<IslandCraft>();
            foreach (var craft in missing.OrderBy(static c => c.Workshop).ThenBy(static c => c.StartSlot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await _driver.ScheduleAsync(craft, cancellationToken).ConfigureAwait(false))
                    throw await FailAsync($"第 {craft.Day + 1} 天工房 {craft.Workshop + 1} 的 {craft.StartSlot} 点不能安排", cancellationToken).ConfigureAwait(false);
                entered.Add(craft);
                // Asked once, read until it shows; never sent again.
                var shown = false;
                for (var i = 0; i < 5 && !shown; i++)
                {
                    await Task.Delay(i == 0 ? 400 : 1000, cancellationToken).ConfigureAwait(false);
                    var agenda = await AgendaAsync(day.Key, known, cancellationToken).ConfigureAwait(false);
                    shown = agenda.Entries.Any(e => e.Workshop == craft.Workshop && e.StartSlot == craft.StartSlot && e.ProductId == craft.ProductId);
                }

                if (!shown)
                    throw await FailAsync($"第 {craft.Day + 1} 天工房 {craft.Workshop + 1} 的安排没有出现在日程里", cancellationToken).ConfigureAwait(false);
            }

            var (left, odd) = IslandSchedule.Compare(day.ToArray(), await AgendaAsync(day.Key, known, cancellationToken).ConfigureAwait(false));
            if (left.Count > 0 || odd is not null)
                throw await FailAsync($"第 {day.Key + 1} 天的日程和方案不一样", cancellationToken).ConfigureAwait(false);
            claimed.AddRange(entered.Select(static c => c.ProductId));
            done.Add($"排了第 {day.Key + 1} 天（{entered.Count} 件）");
        }

        await CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IslandAgenda> AgendaAsync(int cycle, IReadOnlySet<int> known, CancellationToken cancellationToken)
        => await _driver.ReadAgendaAsync(cycle, known, cancellationToken).ConfigureAwait(false)
            ?? throw await FailAsync($"第 {cycle + 1} 天的日程没有读到", cancellationToken).ConfigureAwait(false);

    private async Task HarvestAsync(IReadOnlyList<int> slots, List<string> done, CancellationToken cancellationToken)
    {
        await WalkAsync(IslandPlaces.Farm.Position, "耕地", cancellationToken).ConfigureAwait(false);
        await SetModeAsync(IslandDriver.ModeHarvest, "收获", 0, cancellationToken).ConfigureAwait(false);
        var count = 0;
        foreach (var slot in slots)
        {
            if (await ApproachAsync(slot, cancellationToken).ConfigureAwait(false) != true)
                continue;
            Report($"收第 {slot + 1} 块地");
            var before = (await _observer.ReadAsync(cancellationToken).ConfigureAwait(false)).Farm?.FirstOrDefault(s => s.Slot == slot);
            if (before is null || !await _driver.UsePlotAsync(slot, IslandDriver.ModeHarvest, 0, cancellationToken).ConfigureAwait(false))
                throw await FailAsync($"第 {slot + 1} 块地不能收", cancellationToken).ConfigureAwait(false);
            await UntilStateAsync(s => s.Farm?.FirstOrDefault(f => f.Slot == slot) is { } now && (now.SeedPouchId == 0 || now.Growth < before.Growth),
                $"第 {slot + 1} 块地没有收到", cancellationToken).ConfigureAwait(false);
            count++;
        }

        await SetModeAsync(IslandDriver.ModeFree, "自由", 0, cancellationToken).ConfigureAwait(false);
        if (count > 0)
            done.Add($"手动收了 {count} 块地");
    }

    private async Task PlantAsync(IReadOnlyList<IslandPlanting> plantings, IslandActionOptions options, List<string> done, CancellationToken cancellationToken)
    {
        var cared = plantings.Where(static p => p.Care).ToList();
        if (cared.Count > 0)
        {
            if (!await OpenOrNoteAsync(IslandPlaces.Farm, IslandDriver.FarmAddon, done, cancellationToken).ConfigureAwait(false))
                return;
            foreach (var planting in cared)
            {
                Report($"托管第 {planting.Slot + 1} 块地");
                var seed = _observer.Catalog.Pouch[planting.SeedPouchId];
                if (!await _driver.EntrustAsync(planting.Slot, seed.ItemId, options.CowryReserve, cancellationToken).ConfigureAwait(false))
                    throw await FailAsync($"第 {planting.Slot + 1} 块地不能托管", cancellationToken).ConfigureAwait(false);
                await UntilStateAsync(s => s.Farm?.FirstOrDefault(f => f.Slot == planting.Slot) is { UnderCare: true } now && now.SeedPouchId == planting.SeedPouchId,
                    $"第 {planting.Slot + 1} 块地没有托管上", cancellationToken).ConfigureAwait(false);
            }

            done.Add($"托管了 {cared.Count} 块地（每天 {cared.Count * IslandCosts.CarePerDay} 青船币）");
            await CloseAsync(cancellationToken).ConfigureAwait(false);
        }

        var manual = plantings.Where(static p => !p.Care).ToList();
        if (manual.Count == 0)
            return;
        await WalkAsync(IslandPlaces.Farm.Position, "耕地", cancellationToken).ConfigureAwait(false);
        var count = 0;
        foreach (var group in manual.GroupBy(static p => p.SeedPouchId))
        {
            var seed = _observer.Catalog.Pouch[group.Key];
            await SetModeAsync(IslandDriver.ModeSow, "播种", seed.ItemId, cancellationToken).ConfigureAwait(false);
            foreach (var planting in group)
            {
                if (await ApproachAsync(planting.Slot, cancellationToken).ConfigureAwait(false) != true)
                    throw await FailAsync($"第 {planting.Slot + 1} 块地选不中", cancellationToken).ConfigureAwait(false);
                Report($"种第 {planting.Slot + 1} 块地");
                if (!await _driver.UsePlotAsync(planting.Slot, IslandDriver.ModeSow, seed.ItemId, cancellationToken).ConfigureAwait(false))
                    throw await FailAsync($"第 {planting.Slot + 1} 块地不能种", cancellationToken).ConfigureAwait(false);
                await UntilStateAsync(s => s.Farm?.FirstOrDefault(f => f.Slot == planting.Slot)?.SeedPouchId == planting.SeedPouchId,
                    $"第 {planting.Slot + 1} 块地没有种上", cancellationToken).ConfigureAwait(false);
                count++;
            }
        }

        await SetModeAsync(IslandDriver.ModeFree, "自由", 0, cancellationToken).ConfigureAwait(false);
        done.Add($"手动种了 {count} 块地（要自己浇水）");
    }

    /// <summary>True when the plot is next to the player and can be targeted, false when it cannot be targeted, null when it is not in sight.</summary>
    private async Task<bool?> ApproachAsync(int slot, CancellationToken cancellationToken)
    {
        if (await _driver.PlotAsync(slot, cancellationToken).ConfigureAwait(false) is not { } plot)
            return null;
        if (!plot.Targetable)
            return false;
        if (plot.Distance > 4f)
            await WalkAsync(plot.Position, $"第 {slot + 1} 块地", cancellationToken).ConfigureAwait(false);
        await _hub.Game.EnsureOnFootAsync("Island plot", cancellationToken).ConfigureAwait(false);
        return (await _driver.PlotAsync(slot, cancellationToken).ConfigureAwait(false)) is { Targetable: true, Distance: <= 5f };
    }

    private async Task SetModeAsync(uint mode, string name, uint itemId, CancellationToken cancellationToken)
    {
        await SetAsync(mode, false, name, 0, m => m.Mode == mode, $"没能切到{name}模式", cancellationToken).ConfigureAwait(false);
        if (itemId != 0)
            await SetAsync(mode, true, null, itemId, m => m.Mode == mode && m.ItemId == itemId, "没能选中种子", cancellationToken).ConfigureAwait(false);
    }

    private async Task SetAsync(uint mode, bool items, string? text, uint itemId, Func<IslandMode, bool> ok, string failure, CancellationToken cancellationToken)
    {
        if (await _driver.ModeAsync(cancellationToken).ConfigureAwait(false) is { } now && ok(now))
            return;
        if (!await _driver.OpenModeListAsync(items, cancellationToken).ConfigureAwait(false))
            throw await FailAsync(failure, cancellationToken).ConfigureAwait(false);
        // The list comes after a short animation of the HUD.
        await UntilAsync(() => _driver.PickFromListAsync(text, itemId, cancellationToken), StepTimeout, failure, cancellationToken).ConfigureAwait(false);
        await UntilAsync(async () => await _driver.ModeAsync(cancellationToken).ConfigureAwait(false) is { } set && ok(set), StepTimeout, failure, cancellationToken).ConfigureAwait(false);
        _log.Information($"[Island] HUD mode {mode}, item {itemId}.");
    }

    private async Task ExportAsync(IslandActionOptions options, List<string> done, CancellationToken cancellationToken)
    {
        var look = await LookAsync(load: true, cancellationToken).ConfigureAwait(false);
        var exports = Actions(look, options).Exports;
        if (exports.Count == 0)
            return;
        if (!await OpenOrNoteAsync(IslandPlaces.Exporter, IslandDriver.ShopAddon, done, cancellationToken).ConfigureAwait(false))
            return;
        var sold = 0;
        foreach (var export in exports)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IslandShop? shop = null;
            await UntilAsync(async () => (shop = await _driver.ShopAsync(cancellationToken).ConfigureAwait(false)) is not null, StepTimeout, "出口窗口没有数据", cancellationToken)
                .ConfigureAwait(false);
            var item = shop!.Items.SingleOrDefault(i => i.PouchId == export.PouchId);
            if (item is null || item.UnitValue != export.UnitValue || item.Islander != export.Islander)
                throw await FailAsync($"出口窗口里的{_observer.Catalog.PouchName(export.PouchId)}和数据表不一样", cancellationToken).ConfigureAwait(false);
            var (count, cap) = item.Islander ? (shop.IslanderCount, shop.IslanderCap) : (shop.SeafarerCount, shop.SeafarerCap);
            // What the plan and the reserve need stays, counted from what the window shows now.
            var keep = Math.Max(0, options.ExportReserve) + look.Plan.Workshop.MaterialUse.GetValueOrDefault(export.PouchId);
            var amount = IslandActionPlanner.Fitting(export with { Amount = Math.Min(export.Amount, item.Count - keep) }, count, cap);
            if (amount <= 0)
                continue;
            if (shop.SelectedTab != item.Tab)
            {
                if (!await _driver.SelectShopTabAsync(item.Tab, cancellationToken).ConfigureAwait(false))
                    throw await FailAsync("出口窗口不能换页", cancellationToken).ConfigureAwait(false);
                await UntilAsync(async () => (await _driver.ShopAsync(cancellationToken).ConfigureAwait(false))?.SelectedTab == item.Tab, StepTimeout, "出口窗口没有换页", cancellationToken)
                    .ConfigureAwait(false);
            }

            Report($"出口 {_observer.Catalog.PouchName(export.PouchId)} × {amount}");
            if (!await _driver.OpenShippingAsync(item, cancellationToken).ConfigureAwait(false))
                throw await FailAsync($"{_observer.Catalog.PouchName(export.PouchId)} 不能出口", cancellationToken).ConfigureAwait(false);
            if (!await _hub.Game.WaitAddonAsync(IslandDriver.ShippingAddon, StepTimeout, cancellationToken).ConfigureAwait(false)
                || !await _driver.ShipAsync(item, amount, cancellationToken).ConfigureAwait(false))
            {
                throw await FailAsync("出口数量窗口和预想的不一样", cancellationToken).ConfigureAwait(false);
            }

            await UntilAsync(async () =>
            {
                // The game asks when the materials are planned for the workshops or the coins are full: never agreed to.
                if (await _driver.QuestionAsync(cancellationToken).ConfigureAwait(false) is { } question)
                {
                    await _driver.RefuseAsync(cancellationToken).ConfigureAwait(false);
                    throw new ProgressionException($"出口时游戏问「{question}」，已经选否，停在这里。");
                }

                return (await _driver.ShopAsync(cancellationToken).ConfigureAwait(false))?.Items.FirstOrDefault(i => i.PouchId == export.PouchId)?.Count == item.Count - amount;
            }, StepTimeout, $"{_observer.Catalog.PouchName(export.PouchId)} 没有出口成功", cancellationToken).ConfigureAwait(false);
            sold++;
            done.Add($"出口 {_observer.Catalog.PouchName(export.PouchId)} × {amount}");
        }

        if (sold == 0)
            done.Add("没有出口（扣掉保留数没有多的，或者货币满了）");
        await CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---------------- windows ----------------

    private async Task NeedOwnIslandAsync(CancellationToken cancellationToken)
    {
        if (await _driver.PresenceAsync(cancellationToken).ConfigureAwait(false) is not { Territory: IslandPlaces.Territory, InSanctuary: true, OwnIsland: true, Rank: > 0 })
            throw new ProgressionException("要先到自己的岛上（点「去岛上」）。");
    }

    private async Task<bool> OpenOrNoteAsync(IslandMammet mammet, string addon, List<string> done, CancellationToken cancellationToken)
    {
        if (await OpenAsync(mammet, addon, cancellationToken).ConfigureAwait(false))
            return true;
        done.Add($"不做：{mammet.Missing}");
        return false;
    }

    /// <summary>Walks to a mammet and opens its window from its menu. False when the mammet is not there to talk to.</summary>
    private async Task<bool> OpenAsync(IslandMammet mammet, string addon, CancellationToken cancellationToken)
    {
        await NeedOwnIslandAsync(cancellationToken).ConfigureAwait(false);
        if (await _driver.IsPanelOpenAsync(addon, cancellationToken).ConfigureAwait(false))
            return true;
        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
        Report($"去找{mammet.Name}");
        var position = await _hub.Game.NpcPositionAsync(mammet.NpcId, cancellationToken).ConfigureAwait(false) ?? mammet.Position;
        await WalkAsync(position, mammet.Name, cancellationToken).ConfigureAwait(false);
        // Objects near the player can take a moment to show up.
        var there = false;
        for (var i = 0; i < 10 && !there; i++)
        {
            there = await _driver.CanTalkAsync(mammet.NpcId, cancellationToken).ConfigureAwait(false);
            if (!there)
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        if (!there)
        {
            Report(mammet.Missing);
            return false;
        }

        await TalkAsync(mammet.NpcId, mammet.Name, cancellationToken).ConfigureAwait(false);
        // A first visit shows a tutorial over the window; it can come a moment after the window itself.
        var settled = 0;
        await UntilAsync(async () =>
        {
            if (await _driver.CloseTutorialAsync(cancellationToken).ConfigureAwait(false))
            {
                settled = 0;
                return false;
            }

            if (await _driver.IsPanelOpenAsync(addon, cancellationToken).ConfigureAwait(false))
                return ++settled >= 3;
            if (await _driver.QuestionAsync(cancellationToken).ConfigureAwait(false) is { } question)
            {
                await RefuseAsync(question, cancellationToken).ConfigureAwait(false);
                return false;
            }

            // The workshop mammet may first show what was sold.
            if (!await PickAsync(mammet.MenuRow, mammet.Name, cancellationToken).ConfigureAwait(false)
                && !await _hub.Game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false)
                && await _driver.IsPanelOpenAsync("MJICraftSales", cancellationToken).ConfigureAwait(false))
            {
                await _driver.ClosePanelsAsync(cancellationToken).ConfigureAwait(false);
            }

            return false;
        }, TimeSpan.FromSeconds(20), $"{mammet.Name}的窗口没有打开", cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Picks the one menu row with this text. True when it was picked, false when no menu is open.</summary>
    private async Task<bool> PickAsync(string row, string npc, CancellationToken cancellationToken)
    {
        var menu = await _hub.Game.Journal.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
        if (menu.Entries.Count == 0)
            return false;
        var index = IslandPlaces.Row(menu.Entries, row);
        if (index < 0)
        {
            await EndTalkAsync(cancellationToken).ConfigureAwait(false);
            throw await FailAsync($"{npc}的菜单里没有「{row}」（{string.Join("、", menu.Entries)}）", cancellationToken).ConfigureAwait(false);
        }

        return await _hub.Game.Journal.PickMenuEntryAsync(menu.Addon, index, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefuseAsync(string question, CancellationToken cancellationToken)
    {
        await _driver.RefuseAsync(cancellationToken).ConfigureAwait(false);
        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
        throw new ProgressionException($"游戏问了没预料到的问题「{question}」，已经选否，停在这里。");
    }

    private async Task CloseAsync(CancellationToken cancellationToken)
    {
        await _driver.ClosePanelsAsync(cancellationToken).ConfigureAwait(false);
        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CloseQuietlyAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await CloseAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"[Island] Windows not closed: {ex.Message}");
        }
    }

    /// <summary>Closes leftover menus with their last row and clicks through goodbye lines until the player is free.</summary>
    private async Task EndTalkAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 15; i++)
        {
            if (await _hub.Game.Trade.CancelSelectStringAsync(cancellationToken).ConfigureAwait(false)
                || await _hub.Game.FireCallbackAsync("SelectIconString", [-1], cancellationToken).ConfigureAwait(false)
                || await _hub.Game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false)
                || await _driver.CloseTutorialAsync(cancellationToken).ConfigureAwait(false)
                || await _driver.ClosePanelsAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (await _hub.Game.WaitFreeAsync(TimeSpan.FromMilliseconds(600), cancellationToken).ConfigureAwait(false))
                return;
        }
    }

    private async Task TalkAsync(uint id, string name, CancellationToken cancellationToken)
    {
        await _hub.Game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (!await _hub.Game.InteractByNpcIdAsync(id, cancellationToken).ConfigureAwait(false))
            throw await FailAsync($"没能和{name}互动", cancellationToken).ConfigureAwait(false);
    }

    private async Task WalkAsync(System.Numerics.Vector3 position, string name, CancellationToken cancellationToken)
    {
        // Other islands and zones use the same coordinates; only this territory is walked in.
        bool Near(float? distance) => distance is <= 4.5f;
        if (Near(await _hub.Game.DistanceToAsync(IslandPlaces.Territory, position, cancellationToken).ConfigureAwait(false)))
            return;
        var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await _hub.Game.DistanceToAsync(IslandPlaces.Territory, position, cancellationToken).ConfigureAwait(false) is null)
                throw new ProgressionException("已经不在岛上了。");
            await navigator.TravelTo(position, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (Near(await _hub.Game.DistanceToAsync(IslandPlaces.Territory, position, cancellationToken).ConfigureAwait(false)))
                return;
            // The island's mesh may still be built right after arriving.
            await Task.Delay(4000, cancellationToken).ConfigureAwait(false);
        }

        if (await _hub.Game.DistanceToAsync(IslandPlaces.Territory, position, cancellationToken).ConfigureAwait(false) is <= 7f)
            return;
        throw await FailAsync($"没能走到{name}", cancellationToken).ConfigureAwait(false);
    }

    private Task UntilStateAsync(Func<IslandState, bool> condition, string failure, CancellationToken cancellationToken)
        => UntilAsync(async () => condition(await _observer.ReadAsync(cancellationToken).ConfigureAwait(false)), StepTimeout, failure, cancellationToken);

    private async Task UntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string failure, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await condition().ConfigureAwait(false))
        {
            if (DateTime.UtcNow >= deadline)
                throw await FailAsync(failure, cancellationToken).ConfigureAwait(false);
            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The message for the player; what the game looked like goes to the log.</summary>
    private async Task<ProgressionException> FailAsync(string message, CancellationToken cancellationToken)
    {
        try
        {
            _log.Warning($"[Island] {message}: {await _driver.DumpAsync(cancellationToken).ConfigureAwait(false)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning($"[Island] {message} (no dump: {ex.Message})");
        }

        return new ProgressionException($"{message}，停在这里（详情在日志）。");
    }
}
