using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Dailies;
using Ruri.Core.Interfaces;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// Mining / botany leves in the field: go to the start, 开始 in the journal, gather at the leve's own
/// nodes, and collect the reward at the issuer (领取报酬). Also what happens to accepted leves when a run
/// ends early. Experimental (off by default), Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    private static readonly TimeSpan NodeRest = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan NodeTrouble = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LeaveLimit = TimeSpan.FromSeconds(40);

    /// <summary>Addon 12679 / 12680: leaving a node half gathered.</summary>
    private const string LeaveNodePrompt = "确定要中止采集";

    // ---------------- leves ruri accepted ----------------

    /// <summary>Set by the plugin: the saved ledger lines, and how to save them.</summary>
    public Func<IReadOnlyList<string>>? ReadLeveLedger { get; set; }

    public Action<IReadOnlyList<string>>? SaveLeveLedger { get; set; }

    private async Task<string?> LeveOwnerAsync(CancellationToken cancellationToken)
        => GainLedgerOwner is { } read ? await read(cancellationToken).ConfigureAwait(false) : null;

    private async Task RememberLeveAsync(uint leveId)
    {
        var owner = await LeveOwnerAsync(CancellationToken.None).ConfigureAwait(false);
        var ledger = new LeveLedger(ReadLeveLedger?.Invoke());
        if (ledger.Add(owner, leveId))
            SaveLeveLedger?.Invoke(ledger.Lines);
    }

    /// <summary>Forgets what left the journal in the meantime.</summary>
    private async Task RefreshLeveLedgerAsync(CancellationToken cancellationToken)
    {
        var owner = await LeveOwnerAsync(cancellationToken).ConfigureAwait(false);
        var (_, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
        var ledger = new LeveLedger(ReadLeveLedger?.Invoke());
        if (ledger.Keep(owner, journal.Select(static a => a.LeveId).ToHashSet()))
            SaveLeveLedger?.Invoke(ledger.Lines);
    }

    private async Task<bool> IsOwnLeveAsync(uint leveId, CancellationToken cancellationToken)
        => new LeveLedger(ReadLeveLedger?.Invoke()).Contains(await LeveOwnerAsync(cancellationToken).ConfigureAwait(false), leveId);

    /// <summary>
    /// Gives up a leve of the journal, only when ruri accepted it and it is not under way. Null when it is
    /// gone, else why it is still there.
    /// </summary>
    internal async Task<string?> AbandonLeveAsync(uint leveId, CancellationToken cancellationToken)
    {
        var name = (await LevesAsync().ConfigureAwait(false)).FirstOrDefault(l => l.LeveId == leveId)?.Name;
        if (name is null)
            return "不认识这个理符";
        var (_, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
        if (FieldLeves.ProgressOf(journal, leveId) == LeveProgress.Gone)
            return null;
        if (!await IsOwnLeveAsync(leveId, cancellationToken).ConfigureAwait(false))
            return $"{name} 不是 ruri 接的，不放弃";
        if (await Dailies.ReadActiveLeveAsync(cancellationToken).ConfigureAwait(false) is { } active && active.LeveId == leveId)
            return $"{name} 正在进行，不能放弃";
        try
        {
            if (!await ShowLeveInJournalAsync(leveId, name, static (d, id, n) => d.CanGiveUp(id, n), cancellationToken).ConfigureAwait(false)
                || !await Dailies.PressLeveGiveUpAsync(leveId, name, cancellationToken).ConfigureAwait(false))
                return $"任务日志里没能对 {name} 点「放弃」";
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                if (await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is { } text)
                {
                    if (!LevePrompts.IsAbandonOf(text, name))
                    {
                        _log.Information($"[Leves] Not the give-up question of {name}: {text}");
                        await _game.FireCallbackAsync("SelectYesno", [1], cancellationToken).ConfigureAwait(false);
                        return $"确认框不对（{LevePrompts.Plain(text)}），没有放弃 {name}";
                    }

                    await _game.ConfirmYesnoAsync([text], cancellationToken).ConfigureAwait(false);
                }

                var (_, now) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
                if (now.All(a => a.LeveId != leveId))
                {
                    Report($"理符：放弃了 {name}");
                    await RefreshLeveLedgerAsync(cancellationToken).ConfigureAwait(false);
                    return null;
                }
            }

            return $"{name} 没能放弃";
        }
        finally
        {
            await CloseLeveJournalAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Failed field leves of earlier runs only take places in the journal.</summary>
    private async Task DropFailedLevesAsync(CancellationToken cancellationToken)
    {
        var (_, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (leveId, _) in journal.Where(a => FieldLeves.ProgressOf(journal, a.LeveId) == LeveProgress.Failed))
        {
            if (await IsOwnLeveAsync(leveId, cancellationToken).ConfigureAwait(false)
                && await AbandonLeveAsync(leveId, cancellationToken).ConfigureAwait(false) is { } kept)
                Report($"理符：{kept}");
        }
    }

    /// <summary>
    /// The run stops early (stop button, error): windows are closed, and leves this run accepted are given
    /// up when the player wants that. Never throws.
    /// </summary>
    private async Task LeaveLevesAsync(IReadOnlyCollection<uint> acceptedNow, bool abandon)
    {
        using var limit = new CancellationTokenSource(LeaveLimit);
        try
        {
            if (await _game.IsAddonReadyAsync(DailiesDriver.GatheringAddon, limit.Token).ConfigureAwait(false))
                await LeaveNodeAsync(limit.Token).ConfigureAwait(false);
            await Dailies.CloseGuildLeveAsync(limit.Token).ConfigureAwait(false);
            await CloseLeveJournalAsync().ConfigureAwait(false);
            if (await Dailies.ReadActiveLeveAsync(limit.Token).ConfigureAwait(false) is { } active)
                Report($"理符：{(await LevesAsync().ConfigureAwait(false)).FirstOrDefault(l => l.LeveId == active.LeveId)?.Name} 还在进行，没有中止（时间到了会失败）");
            if (!abandon)
                return;
            await EndTalkAsync(limit.Token).ConfigureAwait(false);
            var (_, journal) = await Dailies.ReadLeveStateAsync(limit.Token).ConfigureAwait(false);
            foreach (var leveId in acceptedNow.Where(id => FieldLeves.ProgressOf(journal, id) is LeveProgress.Open or LeveProgress.Failed))
            {
                if (await AbandonLeveAsync(leveId, limit.Token).ConfigureAwait(false) is { } problem)
                    Report($"理符：{problem}");
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"[Leves] Cleanup after the stop did not finish: {ex.Message}");
        }
    }

    // ---------------- journal ----------------

    /// <summary>Opens the journal on the leve and waits until its page is as wanted.</summary>
    private async Task<bool> ShowLeveInJournalAsync(uint leveId, string name, Func<LeveDetail, uint, string, bool> wanted, CancellationToken cancellationToken)
    {
        await Dailies.OpenLeveJournalAsync(leveId, cancellationToken).ConfigureAwait(false);
        LeveDetail? detail = null;
        for (var i = 0; i < 16; i++)
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            detail = await Dailies.ReadLeveDetailAsync(cancellationToken).ConfigureAwait(false);
            if (detail is not null && wanted(detail, leveId, name))
                return true;
        }

        _log.Information($"[Leves] Journal of {name} ({leveId}): {detail?.ToString() ?? "JournalDetail not open"}");
        return false;
    }

    private async Task CloseLeveJournalAsync()
    {
        try
        {
            await _game.CloseAddonAsync(DailiesDriver.JournalDetailAddon, CancellationToken.None).ConfigureAwait(false);
            await _game.CloseAddonAsync(DailiesDriver.JournalAddon, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"[Leves] Journal not closed: {ex.Message}");
        }
    }

    // ---------------- run ----------------

    /// <summary>
    /// Runs the field leves one after the other, then collects all rewards (one talk each) so the zones are
    /// not left and entered again for every one. Returns why each was not done (null = reward taken).
    /// </summary>
    private async Task<IReadOnlyList<(LeveInfo Leve, string? Problem)>> RunFieldLevesAsync(IReadOnlyList<LeveInfo> leves, CancellationToken cancellationToken)
    {
        var result = new List<(LeveInfo, string?)>();
        var finished = new List<LeveInfo>();
        var here = leves.Count == 0 ? 0 : await CurrentStartAsync(leves, cancellationToken).ConfigureAwait(false);
        var ordered = leves.OrderByDescending(l => l.Start!.TerritoryId == here).ThenBy(static l => l.Start!.TerritoryId).ThenBy(static l => l.JobId).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var leve = ordered[i];
            string? problem;
            try
            {
                problem = await RunFieldLeveAsync(leve, returnToIssuer: i == ordered.Count - 1, cancellationToken).ConfigureAwait(false);
            }
            catch (ProgressionException ex)
            {
                problem = ex.Message;
            }

            if (problem is null)
            {
                finished.Add(leve);
                continue;
            }

            Report($"理符：{leve.Name} {problem}");
            result.Add((leve, problem));
            var (_, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
            // A failed one only takes a place in the journal: trying again costs as much as a new one.
            if (FieldLeves.ProgressOf(journal, leve.LeveId) == LeveProgress.Failed
                && await IsOwnLeveAsync(leve.LeveId, cancellationToken).ConfigureAwait(false)
                && await AbandonLeveAsync(leve.LeveId, cancellationToken).ConfigureAwait(false) is { } kept)
                Report($"理符：{kept}");
        }

        foreach (var leve in finished.OrderBy(static l => l.Client!.NpcId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? problem;
            try
            {
                problem = await CollectFieldRewardAsync(leve, cancellationToken).ConfigureAwait(false);
            }
            catch (ProgressionException ex)
            {
                problem = ex.Message;
            }

            result.Add((leve, problem is null ? null : $"做完了，{problem}"));
            Report(problem is null ? $"理符：领了 {leve.Name} 的报酬" : $"理符：{leve.Name} 做完了，{problem}");
        }

        return result;
    }

    private async Task<uint> CurrentStartAsync(IEnumerable<LeveInfo> leves, CancellationToken cancellationToken)
    {
        foreach (var start in leves.Select(static l => l.Start!).DistinctBy(static s => s.TerritoryId))
        {
            if (await _game.DistanceToAsync(start.TerritoryId, start.Position, cancellationToken).ConfigureAwait(false) is not null)
                return start.TerritoryId;
        }

        return 0;
    }

    /// <summary>Does one field leve until its objective is met. Null when it is, else why not.</summary>
    internal async Task<string?> RunFieldLeveAsync(LeveInfo leve, bool returnToIssuer, CancellationToken cancellationToken)
    {
        if (!LevePlanner.IsPlayableField(leve))
            return "不支持这种理符";
        var (_, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
        switch (FieldLeves.ProgressOf(journal, leve.LeveId))
        {
            case LeveProgress.Completed:
                return null;
            case LeveProgress.Open:
                break;
            case LeveProgress.Failed:
                return "已经失败，重新挑战要再花限额，没有做";
            case LeveProgress.Gone:
                return "不在任务日志里";
            default:
                return "状态读不懂，没有做";
        }

        var active = await Dailies.ReadActiveLeveAsync(cancellationToken).ConfigureAwait(false);
        if (active is not null && active.LeveId != leve.LeveId)
            return "另一个理符正在进行";
        if (active is null && await Dailies.IsBoundByDutyAsync(cancellationToken).ConfigureAwait(false))
            return "正在别的任务里";
        if (active is null)
        {
            await SwitchJobAsync(leve.JobId, cancellationToken).ConfigureAwait(false);
            if (await ReachAndStartAsync(leve, cancellationToken).ConfigureAwait(false) is { } problem)
                return problem;
        }

        Report($"理符：{leve.Name} 开始（{JobNames.Name(leve.JobId)}，限时 {leve.TimeLimitMinutes} 分）");
        return await GatherFieldLeveAsync(leve, returnToIssuer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Set by the plugin: the nearest walkable point (search box half sizes), null = none.</summary>
    public Func<Vector3, float, float, CancellationToken, Task<Vector3?>>? NearestWalkable { get; set; }

    private const float FloorReach = 250f;
    private const float StartReach = 40f;
    private const int StartPlaces = 6;

    /// <summary>The ground under (or above) a mark; null = no ground there.</summary>
    private async Task<Vector3?> FloorAsync(Vector3 mark, CancellationToken cancellationToken)
        => NearestWalkable is { } nearest ? await nearest(mark, 5f, FloorReach, cancellationToken).ConfigureAwait(false) : mark;

    /// <summary>Into the leve's zone (teleport only) and until the zone's navmesh answers.</summary>
    private async Task EnterFieldZoneAsync(LeveInfo leve, INavigator navigator, CancellationToken cancellationToken)
    {
        var start = leve.Start!;
        var zone = string.IsNullOrEmpty(start.Name) ? ZoneName(start.TerritoryId) : start.Name;
        if (await _game.DistanceToAsync(start.TerritoryId, start.Position, cancellationToken).ConfigureAwait(false) is null)
        {
            await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
            Report($"前往{zone} {leve.Name}");
            if (await AetheryteForAsync(start.TerritoryId, start.Position, zone, cancellationToken).ConfigureAwait(false) is not { RowId: not 0 } aetheryte)
                throw new ProgressionException($"{zone}没有以太之光，去不了");
            if (await navigator.TeleportToAetheryte(aetheryte.RowId, aetheryte.PlaceName.ValueNullable?.Name.ExtractText() ?? zone, start.TerritoryId,
                    cancellationToken).ConfigureAwait(false) != true)
                throw new ProgressionException($"没能传送到{zone}");
            await _game.WaitIdleAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }

        // The mesh of a new zone loads for a while; without it no ground is found anywhere.
        for (var i = 0; i < 60; i++)
        {
            if (await Dailies.PlayerPositionAsync(cancellationToken).ConfigureAwait(false) is { } here
                && await FloorAsync(here, cancellationToken).ConfigureAwait(false) is not null)
                return;
            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
        }

        throw new ProgressionException("导航网格没有准备好");
    }

    /// <summary>
    /// Places on the ground to start the leve from, best first: under the mark of the sheet and those of the
    /// map, then around them. None twice.
    /// </summary>
    private async Task<IReadOnlyList<Vector3>> StartFloorsAsync(LeveInfo leve, CancellationToken cancellationToken)
    {
        var start = leve.Start!;
        var markers = (await Dailies.ReadLeveMarkersAsync(cancellationToken).ConfigureAwait(false))
            .Where(m => !m.Active && m.TerritoryId == start.TerritoryId && m.ObjectiveId == leve.LeveId).Select(static m => m.Position).ToList();
        var marks = new List<Vector3> { start.Position };
        marks.AddRange(markers.Where(m => FieldLeves.MapDistance(m, start.Position) > 5f));
        var floors = new List<Vector3>();
        var probes = marks.Select(FieldLeves.Probes).ToList();
        for (var i = 0; i < probes[0].Count && floors.Count < StartPlaces; i++)
        {
            foreach (var probe in probes.Select(p => p[i]))
            {
                if (floors.Count < StartPlaces && await FloorAsync(probe, cancellationToken).ConfigureAwait(false) is { } floor
                    && floors.All(f => Vector3.Distance(f, floor) > 8f))
                    floors.Add(floor);
            }
        }

        _log.Information($"[Leves] Start of {leve.Name}: marks {string.Join(" ", marks)}; ground {(floors.Count == 0 ? "none" : string.Join(" ", floors))}.");
        return floors;
    }

    /// <summary>Goes to the start (several places, each tried once) and starts the leve. Null once it runs, else why not.</summary>
    private async Task<string?> ReachAndStartAsync(LeveInfo leve, CancellationToken cancellationToken)
    {
        var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
        var start = leve.Start!;
        await EnterFieldZoneAsync(leve, navigator, cancellationToken).ConfigureAwait(false);
        var floors = await StartFloorsAsync(leve, cancellationToken).ConfigureAwait(false);
        var problem = floors.Count == 0 ? "开始地点附近找不到能站的地方" : null;
        var triedAt = new List<Vector3>();
        foreach (var floor in floors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Report($"理符：去 {leve.Name} 的开始地点");
            var arrived = await navigator.TravelTo(floor, cancellationToken: cancellationToken).ConfigureAwait(false);
            await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            if (await Dailies.PlayerPositionAsync(cancellationToken).ConfigureAwait(false) is not { } here)
                continue;
            var off = FieldLeves.MapDistance(here, start.Position);
            _log.Information($"[Leves] {leve.Name}: {(arrived ? "at" : "did not reach")} {floor}, player {here}, {off:0} y from the mark on the map.");
            if (!arrived && off > StartReach)
            {
                problem ??= $"走不到开始地点（还差 {off:0} 米）";
                continue;
            }

            // Where 开始 was refused it is not asked again.
            if (triedAt.Any(t => Vector3.Distance(t, here) < 3f))
                continue;
            triedAt.Add(here);
            var (why, elsewhere) = await StartFieldLeveAsync(leve, cancellationToken).ConfigureAwait(false);
            if (why is null)
                return null;
            problem = why;
            if (!elsewhere)
                return why;
        }

        return problem ?? "没能开始";
    }

    /// <summary>
    /// Presses 开始 in the journal and confirms what is known to come; no problem once the leve runs.
    /// Elsewhere = 开始 cannot be pressed here, another place may do.
    /// </summary>
    internal async Task<(string? Problem, bool Elsewhere)> StartFieldLeveAsync(LeveInfo leve, CancellationToken cancellationToken)
    {
        try
        {
            // A question left over from the leve before (the trip back).
            await AnswerLeveYesnoAsync(LeveStage.HandIn, cancellationToken).ConfigureAwait(false);
            if (!await _game.EnsureOnFootAsync("Leve start", cancellationToken).ConfigureAwait(false))
                return ("下不了坐骑", true);
            if (!await ShowLeveInJournalAsync(leve.LeveId, leve.Name, static (d, id, n) => d.CanStart(id, n), cancellationToken).ConfigureAwait(false))
            {
                var detail = await Dailies.ReadLeveDetailAsync(cancellationToken).ConfigureAwait(false);
                if (detail is null)
                    return ("打不开任务日志", false);
                if (!detail.Shows(leve.LeveId, leve.Name))
                    return ("任务日志没有显示这个理符", false);
                return LevePrompts.Plain(detail.StartLabel) is { Length: > 0 } label && label != LeveDetail.Start
                    ? ($"日志里的按钮是「{label}」，没有点", false)
                    : ("日志里的「开始」点不了（不在开始地点，或没装备工具、在组队）", true);
            }

            if (!await Dailies.PressLeveStartAsync(leve.LeveId, leve.Name, cancellationToken).ConfigureAwait(false))
                return ("没能点「开始」", false);
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                if (await IsRunningAsync().ConfigureAwait(false))
                    return (null, false);
                if (await _game.IsAddonReadyAsync(DailiesDriver.GuildLeveDifficultyAddon, cancellationToken).ConfigureAwait(false))
                {
                    await Dailies.ConfirmLeveDifficultyAsync(cancellationToken).ConfigureAwait(false);
                    // One press is enough; give the game time before looking again.
                    await Task.Delay(800, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (await AnswerLeveYesnoAsync(LeveStage.Start, cancellationToken).ConfigureAwait(false) is false)
                    return ("确认框没有点「是」，没有开始", false);
            }

            return ("点了「开始」但没有开始", false);
        }
        finally
        {
            if (await _game.IsAddonReadyAsync(DailiesDriver.GuildLeveDifficultyAddon, CancellationToken.None).ConfigureAwait(false))
                await _game.CloseAddonAsync(DailiesDriver.GuildLeveDifficultyAddon, CancellationToken.None).ConfigureAwait(false);
            await CloseLeveJournalAsync().ConfigureAwait(false);
        }

        async Task<bool> IsRunningAsync()
            => await Dailies.ReadActiveLeveAsync(cancellationToken).ConfigureAwait(false) is { } active
                ? active.LeveId == leve.LeveId
                // The director is not seen: not in a duty before, in one now.
                : await Dailies.IsBoundByDutyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gathers at the leve's nodes until the objective is met. Null when it is, else why not.</summary>
    internal async Task<string?> GatherFieldLeveAsync(LeveInfo leve, bool returnToIssuer, CancellationToken cancellationToken)
    {
        var start = leve.Start!;
        var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Max(1, leve.TimeLimitMinutes) + 1);
        var leaveAlone = new List<(Vector3 Position, DateTime Until)>();
        var lookedAt = new List<Vector3>();
        var gathered = 0;
        var idleSince = (DateTime?)null;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (_, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
            switch (FieldLeves.ProgressOf(journal, leve.LeveId))
            {
                case LeveProgress.Completed:
                    Report($"理符：{leve.Name} 目标完成（采了 {gathered} 个点）");
                    await LeaveFieldAsync(returnToIssuer, cancellationToken).ConfigureAwait(false);
                    return null;
                case LeveProgress.Failed:
                    await LeaveFieldAsync(false, cancellationToken).ConfigureAwait(false);
                    return $"失败了（采了 {gathered} 个点）";
                case LeveProgress.Gone:
                    return "从任务日志里消失了";
            }

            // The leve ended without the journal showing how yet.
            if (await Dailies.ReadActiveLeveAsync(cancellationToken).ConfigureAwait(false) is null
                && !await Dailies.IsBoundByDutyAsync(cancellationToken).ConfigureAwait(false))
            {
                idleSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - idleSince > TimeSpan.FromSeconds(15))
                    return $"已经不在进行（采了 {gathered} 个点）";
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                continue;
            }

            idleSince = null;
            if (await _game.IsAddonReadyAsync(DailiesDriver.GatheringAddon, cancellationToken).ConfigureAwait(false))
            {
                await GatherOpenNodeAsync(leve, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var nodes = await Dailies.FindLeveNodesAsync(leve.NodeIds, cancellationToken).ConfigureAwait(false);
            var here = await Dailies.PlayerPositionAsync(cancellationToken).ConfigureAwait(false) ?? start.Position;
            if (FieldLeves.NextNode(nodes, leaveAlone, here, DateTime.UtcNow) is not { } next)
            {
                // A node that was just gathered may come back next to the player.
                var resting = leaveAlone.Any(l => l.Until > DateTime.UtcNow && l.Until < DateTime.UtcNow + NodeRest);
                var markers = (await Dailies.ReadLeveMarkersAsync(cancellationToken).ConfigureAwait(false))
                    .Where(m => m.Active && m.TerritoryId == start.TerritoryId).Select(static m => m.Position).ToList();
                if (FieldLeves.NextSearchPoint(markers, start.Position, lookedAt, here) is { } point)
                {
                    lookedAt.Add(point);
                    // Marks may hang in the air; where there is no ground at all nothing is looked for.
                    if (await FloorAsync(point, cancellationToken).ConfigureAwait(false) is { } ground)
                    {
                        Report($"理符：{leve.Name} 找采集点");
                        await navigator.TravelTo(ground, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    if (!resting && lookedAt.Count > 0)
                        _log.Information($"[Leves] {leve.Name}: every place looked at ({lookedAt.Count}), starting over.");
                    lookedAt.Clear();
                    await Task.Delay(3000, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            // Four nodes that come back, or every node once: look everywhere again, or not here again.
            if (leve.Rule == FieldLeveRule.Procurance)
                lookedAt.Clear();
            else
                lookedAt.Add(next.Position);
            if (!await ReachNodeAsync(navigator, next.NodeId, next.Position, here, cancellationToken).ConfigureAwait(false))
            {
                _log.Information($"[Leves] Node {next.NodeId} at {next.Position} did not open.");
                leaveAlone.Add((next.Position, DateTime.UtcNow + NodeTrouble));
                continue;
            }

            await GatherOpenNodeAsync(leve, cancellationToken).ConfigureAwait(false);
            gathered++;
            leaveAlone.Add((next.Position, DateTime.UtcNow + NodeRest));
            Report($"理符：{leve.Name} 采了 {gathered} 个点");
        }

        return $"时间到了没做完（采了 {gathered} 个点）";
    }

    /// <summary>Walks to a node and opens it; a second, closer try when it does not open.</summary>
    private async Task<bool> ReachNodeAsync(INavigator navigator, uint nodeId, Vector3 position, Vector3 here, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            // First the ground next to the node, then the node itself: never the same walk twice.
            var stand = attempt == 0 && NearestWalkable is { } nearest
                ? await nearest(position, 2.5f, 4f, cancellationToken).ConfigureAwait(false) ?? position
                : position;
            if ((attempt > 0 || Vector3.Distance(here, position) > 2.5f)
                && !await navigator.TravelTo(stand, cancellationToken: cancellationToken).ConfigureAwait(false)
                && await Dailies.PlayerPositionAsync(cancellationToken).ConfigureAwait(false) is { } near && Vector3.Distance(near, position) > 5f)
                continue;
            if (!await _game.EnsureOnFootAsync("Leve node", cancellationToken).ConfigureAwait(false))
                continue;
            await _game.WaitIdleAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            if (await Dailies.OpenLeveNodeAsync(nodeId, position, cancellationToken).ConfigureAwait(false)
                && await _game.WaitAddonAsync(DailiesDriver.GatheringAddon, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    /// <summary>Gathers the open node until its window closes: the leve's item, else the surest one.</summary>
    internal async Task GatherOpenNodeAsync(LeveInfo leve, CancellationToken cancellationToken)
    {
        var stuck = 0;
        var last = -1;
        for (var swing = 0; swing < 30; swing++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (await Dailies.IsExecutingGatherAsync(cancellationToken).ConfigureAwait(false))
                continue;
            if (await Dailies.ReadGatheringAsync(cancellationToken).ConfigureAwait(false) is not { } window)
                break;
            if (window.Integrity <= 0)
                continue;
            var slot = FieldLeves.PickSlot(window.Slots, leve.EventItemId);
            stuck = window.Integrity == last ? stuck + 1 : 0;
            last = window.Integrity;
            if (slot < 0 || stuck >= 5)
            {
                _log.Information($"[Leves] Leaving the node: slot {slot}, integrity {window.Integrity}, "
                                 + $"items {string.Join(",", window.Slots.Select(static s => s.ItemId))}.");
                await LeaveNodeAsync(cancellationToken).ConfigureAwait(false);
                break;
            }

            if (!await Dailies.GatherSlotAsync(slot, cancellationToken).ConfigureAwait(false))
                break;
            // Let the swing start, then wait until it is over before the next one.
            await Task.Delay(600, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < 20 && await Dailies.IsExecutingGatherAsync(cancellationToken).ConfigureAwait(false); i++)
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        for (var i = 0; i < 20 && await Dailies.IsGatheringAsync(cancellationToken).ConfigureAwait(false); i++)
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes the gathering window (and says yes to leaving the node half gathered).</summary>
    private async Task LeaveNodeAsync(CancellationToken cancellationToken)
    {
        await Dailies.CloseGatheringAsync(cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < 8 && await Dailies.IsGatheringAsync(cancellationToken).ConfigureAwait(false); i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            await _game.ConfirmYesnoAsync([LeaveNodePrompt], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until the game lets go of the finished leve; the free trip back to the issuer is taken when
    /// nothing else is left to do out here, every other question gets a no.
    /// </summary>
    private async Task LeaveFieldAsync(bool returnToIssuer, CancellationToken cancellationToken)
    {
        var calm = 0;
        for (var i = 0; i < 80 && calm < 10; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            // LeveStage.HandIn knows no question, so it answers no.
            if (await AnswerLeveYesnoAsync(returnToIssuer ? LeveStage.Return : LeveStage.HandIn, cancellationToken).ConfigureAwait(false) is not null)
            {
                calm = 0;
                continue;
            }

            var busy = await Dailies.IsLeveFanfareAsync(cancellationToken).ConfigureAwait(false)
                       || await Dailies.IsBoundByDutyAsync(cancellationToken).ConfigureAwait(false)
                       || await Dailies.ReadActiveLeveAsync(cancellationToken).ConfigureAwait(false) is not null;
            calm = busy ? 0 : calm + 1;
        }

        await _game.WaitIdleAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Talks to the issuer and takes the reward of a finished field leve; null when it left the journal.</summary>
    internal async Task<string?> CollectFieldRewardAsync(LeveInfo leve, CancellationToken cancellationToken)
    {
        var (_, before) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
        if (FieldLeves.ProgressOf(before, leve.LeveId) != LeveProgress.Completed)
            return "还没做完，没有去领";
        if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) == 0)
            return "背包满了，没有去领报酬（清出空位再开始一次就会领）";
        // The exp goes to the job the player is on.
        await SwitchJobAsync(leve.JobId, cancellationToken).ConfigureAwait(false);
        var issuer = leve.Client!;
        await GoToNpcAsync(issuer.TerritoryId, issuer.Position, issuer.Name, ZoneName(issuer.TerritoryId), cancellationToken).ConfigureAwait(false);
        await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (!await _game.InteractByNpcIdAsync(issuer.NpcId, cancellationToken).ConfigureAwait(false))
            return $"没能和{issuer.Name}交谈";
        var rewards = 0;
        var picked = 0;
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            var (_, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
            if (await Dailies.TakeLeveRewardAsync(rewards, cancellationToken).ConfigureAwait(false))
            {
                rewards++;
                continue;
            }

            if (journal.All(a => a.LeveId != leve.LeveId))
            {
                await EndTalkAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (await AnswerLeveYesnoAsync(LeveStage.HandIn, cancellationToken).ConfigureAwait(false) is false)
                break;
            var menu = await Dailies.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
            if (menu.Count > 0)
            {
                var row = LeveMenus.Row(menu, leve.Name) is var named && named >= 0 ? named : LeveMenus.Row(menu, LeveMenus.Reward);
                if (row < 0 || ++picked > 6)
                {
                    _log.Information($"[Leves] {issuer.Name} menu without a reward: {string.Join(" | ", menu)}");
                    break;
                }

                await Dailies.PickMenuAsync(row, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
        }

        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
        return "没能领到报酬（还在日志里，再开始一次会接着领）";
    }

    // ---------------- dry run / debug ----------------

    /// <summary>Everything that can be said about a field leve without doing anything.</summary>
    public async Task<string> DescribeFieldLeveAsync(uint leveId, CancellationToken cancellationToken)
    {
        if ((await LevesAsync().ConfigureAwait(false)).FirstOrDefault(l => l.LeveId == leveId) is not { } leve)
            return "没有这个理符";
        var lines = new List<string> { $"{leve.Name}（{JobNames.Name(leve.JobId)} Lv{leve.Level}，{leve.AllowanceCost} 限额，{leve.GilReward} 金币）" };
        var (allowances, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
        var progress = FieldLeves.ProgressOf(journal, leveId);
        lines.Add($"限额 {allowances}；日志：{(progress == LeveProgress.Gone ? "没接" : ProgressName(progress))}"
                  + (await IsOwnLeveAsync(leveId, cancellationToken).ConfigureAwait(false) ? "（ruri 接的）" : string.Empty));
        var level = (await _game.ReadJobLevelsAsync([leve.JobId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(leve.JobId);
        lines.Add($"{JobNames.Name(leve.JobId)} {level} 级{(level < leve.Level ? "，等级不够" : string.Empty)}");
        if (leve.Kind != LeveKind.FieldGather)
            return string.Join("\n", lines.Append($"要交 {ItemName(leve.ItemId)}×{leve.TotalItems}（分 {leve.HandIns} 次）给 {leve.Client?.Name}"));
        lines.Add(LevePlanner.IsPlayableField(leve)
            ? $"做法：{FieldRuleName(leve.Rule)}" + (leve.EventItemCount > 0 ? $"，物品 {leve.EventItemId}×{leve.EventItemCount}" : string.Empty)
              + (leve.NodesToVisit > 0 ? $"，{leve.NodesToVisit} 个点" : string.Empty) + $"，限时 {leve.TimeLimitMinutes} 分"
            : "不支持这种理符（会引来敌人，或缺数据）");
        if (leve.Start is { } start)
        {
            var ground = await _game.DistanceToAsync(start.TerritoryId, start.Position, cancellationToken).ConfigureAwait(false) is null
                ? null
                : await FloorAsync(start.Position, cancellationToken).ConfigureAwait(false);
            lines.Add($"开始点下面的地面：{(ground is { } floor ? floor.ToString() : "（不在这个区域，或没有）")}");
            var aetheryte = await AetheryteForAsync(start.TerritoryId, start.Position, start.Name, cancellationToken).ConfigureAwait(false);
            lines.Add($"开始点：{ZoneName(start.TerritoryId)} {start.Position}，传送到 {aetheryte?.PlaceName.ValueNullable?.Name.ExtractText() ?? "（没有以太之光）"}"
                      + (await _game.DistanceToAsync(start.TerritoryId, start.Position, cancellationToken).ConfigureAwait(false) is { } distance ? $"，现在离 {distance:0} 米" : string.Empty));
        }

        var markers = (await Dailies.ReadLeveMarkersAsync(cancellationToken).ConfigureAwait(false)).Where(m => m.ObjectiveId == leveId || m.Active).ToList();
        lines.Add($"地图标记：{(markers.Count == 0 ? "没有" : string.Join("；", markers.Select(static m => $"{(m.Active ? "进行中" : "开始")} {m.Position} r{m.Radius:0}")))}");
        var nodes = await Dailies.FindLeveNodesAsync(leve.NodeIds, cancellationToken).ConfigureAwait(false);
        lines.Add($"看得到的采集点：{nodes.Count} 个{(nodes.Count == 0 ? string.Empty : "（" + string.Join("、", nodes.Select(static n => $"{n.NodeId}@{n.Position}")) + "）")}");
        lines.Add($"报酬：{leve.Client?.Name} 的「{LeveMenus.Reward}」");
        return string.Join("\n", lines);
    }

    /// <summary>Debug: the leve under way and what the map marks.</summary>
    public async Task<string> DescribeActiveLeveAsync(CancellationToken cancellationToken)
    {
        var bound = await Dailies.IsBoundByDutyAsync(cancellationToken).ConfigureAwait(false);
        var active = await Dailies.ReadActiveLeveAsync(cancellationToken).ConfigureAwait(false);
        return $"任务中 {bound}；" + (active is null
            ? "没有进行中的理符"
            : $"理符 {active.LeveId} {(active.Gathering ? "采集" : "战斗")} 阶段 {active.Sequence} 目标「{active.Objective}」到 {active.EndsAt?.ToLocalTime():HH:mm:ss}；{string.Join("；", active.Todos)}");
    }

    public async Task<string> DescribeLeveMarkersAsync(CancellationToken cancellationToken)
        => string.Join("\n", (await Dailies.ReadLeveMarkersAsync(cancellationToken).ConfigureAwait(false))
            .Select(static m => $"{m.ObjectiveId} {(m.Active ? "进行中" : "日志")} 地图 {m.TerritoryId} {m.Position} r{m.Radius:0}").DefaultIfEmpty("没有标记"));

    /// <summary>Debug: one stage of a field leve (start / gather / reward).</summary>
    public async Task<string> RunFieldStageAsync(string stage, uint leveId, CancellationToken cancellationToken)
    {
        if ((await LevesAsync().ConfigureAwait(false)).FirstOrDefault(l => l.LeveId == leveId && l.Kind == LeveKind.FieldGather) is not { Start: not null } leve)
            return "没有这个野外理符";
        string? problem;
        switch (stage)
        {
            case "start":
                var (_, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
                if (FieldLeves.ProgressOf(journal, leveId) != LeveProgress.Open)
                    return $"日志里：{ProgressName(FieldLeves.ProgressOf(journal, leveId))}";
                await SwitchJobAsync(leve.JobId, cancellationToken).ConfigureAwait(false);
                problem = await ReachAndStartAsync(leve, cancellationToken).ConfigureAwait(false);
                break;
            case "gather":
                problem = await GatherFieldLeveAsync(leve, returnToIssuer: true, cancellationToken).ConfigureAwait(false);
                break;
            default:
                problem = await CollectFieldRewardAsync(leve, cancellationToken).ConfigureAwait(false);
                break;
        }

        return problem ?? "完成";
    }
}
