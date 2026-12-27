using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>Gathering log completion with discard of what the run gathered.</summary>
internal sealed partial class ProgressionHub
{
    public sealed record GatheringLogRequest(
        uint JobId,
        bool IncludeTimed,
        bool IncludeFolklore,
        bool Discard,
        int MinFreeSlots,
        IReadOnlyCollection<uint> KeepItems)
    {
        /// <summary>At most this many entries per run.</summary>
        public int MaxItems { get; init; } = 200;
    }

    public sealed record GatheringLogPreview(int Total, int Done, GatheringLogPlan Plan)
    {
        public uint JobId { get; init; }
        public bool IncludeTimed { get; init; }
        public bool IncludeFolklore { get; init; }
        public int MaxItems { get; init; }
        public DateTimeOffset ReadAt { get; init; } = DateTimeOffset.UtcNow;

        public bool Matches(GatheringLogRequest request)
            => JobId == request.JobId && IncludeTimed == request.IncludeTimed
               && IncludeFolklore == request.IncludeFolklore && MaxItems == request.MaxItems;
    }

    private volatile GatheringLogPreview? _logPreview;
    public GatheringLogPreview? LastLogPreview => _logPreview;

    public async Task<GatheringLogPreview> PreviewGatheringLogAsync(GatheringLogRequest request, CancellationToken cancellationToken)
    {
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var entries = catalogs.GatheringLog.Where(entry => entry.ClassJobId == request.JobId).ToArray();
        var done = await _game.ReadGatheredLogItemsAsync(entries.Select(static entry => entry.GatheringItemId), cancellationToken)
            .ConfigureAwait(false);
        var levels = await _game.ReadJobLevelsAsync([request.JobId], cancellationToken).ConfigureAwait(false);
        var marked = entries.Select(entry => entry with { Completed = done.Contains(entry.GatheringItemId) }).ToArray();
        var plan = GatheringLogPlanner.Plan(marked, request.JobId, levels.GetValueOrDefault(request.JobId), new GatheringLogOptions
        {
            IncludeTimedNodes = request.IncludeTimed,
            IncludeFolklore = request.IncludeFolklore,
            MaxItems = request.MaxItems,
        });
        var preview = new GatheringLogPreview(entries.Length, marked.Count(static entry => entry.Completed), plan)
        {
            JobId = request.JobId,
            IncludeTimed = request.IncludeTimed,
            IncludeFolklore = request.IncludeFolklore,
            MaxItems = request.MaxItems,
        };
        _logPreview = preview;
        return preview;
    }

    public async Task<string> RunGatheringLogAsync(GatheringLogRequest request, CancellationToken cancellationToken)
    {
        if (request.JobId is not (16 or 17))
            throw new ProgressionException("采集笔记只支持采矿工和园艺工。");
        var preview = await PreviewGatheringLogAsync(request, cancellationToken).ConfigureAwait(false);
        if (preview.Plan.Count == 0)
        {
            var text = GatheringLogPlanner.NothingToDoText(JobNames.Name(request.JobId), preview.Done, preview.Total, preview.Plan);
            Report(text);
            return text;
        }

        await SwitchJobAsync(request.JobId, cancellationToken).ConfigureAwait(false);
        // What was owned before the run is never discarded; only items the log shows the run gathered are.
        var before = request.Discard ? await ReadDiscardBaselineAsync(cancellationToken).ConfigureAwait(false) : null;
        var runItems = new HashSet<uint>();
        var keep = request.KeepItems.ToHashSet();
        int completed = 0, failed = 0, discarded = 0, index = 0;
        var deferred = new List<GatheringLogEntry>();
        var problems = new List<string>();
        string? stopReason = null;
        string? lastRefusal = null;
        var refusals = 0;
        // A refusal before anything started (engine busy, vnavmesh missing) hits every entry alike.
        void NoteFailure(GatheringLogEntry entry, string detail, bool refused)
        {
            failed++;
            problems.Add($"{entry.Name}：{detail.TrimEnd('。')}");
            Report($"采集笔记：{entry.Name} 没采成（{detail.TrimEnd('。')}）");
            refusals = refused && detail == lastRefusal ? refusals + 1 : refused ? 1 : 0;
            lastRefusal = refused ? detail : null;
            if (refusals >= 3)
                stopReason = $"连续 {refusals} 条都不能开始采集：{detail.TrimEnd('。')}";
        }

        void Publish(string current, bool finished = false)
            => _logRun = new LogRunProgress("gather", request.JobId, index, preview.Plan.Count, current, completed, failed, discarded, finished);
        Publish("准备中");

        async Task DiscardIfNeededAsync(bool force)
        {
            if (before is null)
                return;
            var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
            if (!force && free >= request.MinFreeSlots)
                return;
            if (await ReadDiscardStateAsync(cancellationToken).ConfigureAwait(false) is not { } state)
                return;
            var stacks = GatherDiscardPolicy.Select(state.Inventory, before, runItems.Where(id => !IsExcludedFromGains(id)).ToHashSet(),
                state.Gearsets, keep, Ruri.Adapters.Dalamud.ProgressionGame.IsDiscardable);
            if (stacks.Count == 0)
                return;
            Report($"背包剩 {free} 格：丢弃本次为笔记采到的 {stacks.Count} 组物品");
            discarded += await _game.DiscardAsync(stacks, cancellationToken).ConfigureAwait(false);
        }

        // Entries still missing; a node visited for one of them also gives the others it holds.
        var pending = preview.Plan.Todo.ToDictionary(static entry => entry.GatheringItemId);
        // Every planned entry was missing from the log at the start: one that is logged now was gathered by this run.
        async Task NoteGatheredAsync()
        {
            var logged = await _game.ReadGatheredLogItemsAsync(preview.Plan.Todo.Select(static e => e.GatheringItemId), cancellationToken)
                .ConfigureAwait(false);
            runItems.UnionWith(preview.Plan.Todo.Where(e => logged.Contains(e.GatheringItemId)).Select(static e => e.ItemId));
        }

        async Task GatherOneAsync(GatheringLogEntry entry, bool mayDefer, DateTimeOffset? otherReadyAt = null)
        {
            index++;
            pending.Remove(entry.GatheringItemId);
            // Already taken as a bonus from an earlier entry's node.
            if ((await _game.ReadGatheredLogItemsAsync([entry.GatheringItemId], cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                completed++;
                _logPreview = preview with { Done = preview.Done + completed, ReadAt = DateTimeOffset.UtcNow };
                Report($"采集笔记 {index}/{preview.Plan.Count}：{entry.Name} 已在前面顺带采到");
                Publish(entry.Name);
                return;
            }

            await NoteGatheredAsync().ConfigureAwait(false);
            await DiscardIfNeededAsync(force: false).ConfigureAwait(false);
            if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) <= 0)
            {
                stopReason = request.Discard
                    ? "背包满了，也没有能丢弃的（只丢弃这次采到的）"
                    : "背包满了（没有开「丢弃采到的物品」）";
                return;
            }

            Report($"采集笔记 {index}/{preview.Plan.Count}：{entry.Name}（{entry.Level} 级）");
            Publish(entry.Name);
            try
            {
                var gathering = _gathering() ?? throw new ProgressionException("采集引擎不可用。");
                var result = await gathering.ExecuteGatherAsync(new Ruri.Core.Integrations.GatherExecutionRequest(entry.ItemId, 1)
                {
                    Collectable = entry.Collectable,
                    MayDefer = mayDefer,
                    OtherGatherReadyAt = otherReadyAt,
                    ReturnWhenDone = false,
                    BonusItemIds = pending.Values.Where(static other => !other.Collectable)
                        .Select(static other => other.ItemId).Distinct().ToArray(),
                }, cancellationToken).ConfigureAwait(false);
                if (result.Deferred && mayDefer)
                {
                    deferred.Add(entry);
                    pending[entry.GatheringItemId] = entry;
                    index--;
                    return;
                }

                if (result.Disposition != Ruri.Core.Integrations.ExternalRunDisposition.Completed)
                {
                    _log.Warning($"[GatheringLog] {entry.Name}: {result.Detail}");
                    NoteFailure(entry, result.Detail ?? "采集没有完成", result.Disposition == Ruri.Core.Integrations.ExternalRunDisposition.Rejected);
                    return;
                }

                var gathered = await _game.ReadGatheredLogItemsAsync([entry.GatheringItemId], cancellationToken).ConfigureAwait(false);
                if (gathered.Count > 0)
                {
                    refusals = 0;
                    completed++;
                    runItems.Add(entry.ItemId);
                    _logPreview = preview with { Done = preview.Done + completed, ReadAt = DateTimeOffset.UtcNow };
                }
                else
                {
                    NoteFailure(entry, "采到了，但笔记没有记录", refused: false);
                }

                Publish(entry.Name);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warning(ex, $"[GatheringLog] {entry.Name} failed.");
                NoteFailure(entry, ex.Message, refused: false);
            }
        }

        // Which of the put-back timed entries to do next, and when another one is up.
        async Task<(TimedGatherChoice? Choice, DateTimeOffset? OtherReadyAt)> ChooseDeferredAsync(IGatheringAvailability availability)
        {
            var previews = await Task.WhenAll(deferred.Select(entry => availability.PreviewGatherAsync(entry.ItemId, cancellationToken)))
                .ConfigureAwait(false);
            var candidates = new List<TimedGatherCandidate>(deferred.Count);
            for (var i = 0; i < previews.Length; i++)
            {
                var info = previews[i] ?? default;
                candidates.Add(new TimedGatherCandidate(deferred[i].ItemId, 1, info.Wait, info.WindowEnd)
                {
                    InCurrentZone = info.InCurrentZone,
                    CurrentJob = info.CurrentJob,
                });
            }

            var now = DateTimeOffset.UtcNow;
            var choice = TimedGatherPlanner.Choose(candidates, now);
            return (choice, TimedGatherPlanner.OtherReadyAt(candidates, choice?.Index ?? 0, now));
        }

        // Timed entries are kept aside: the ones whose window opens meanwhile are taken between the
        // others, the rest after everything else, soonest window first.
        var attempts = new Dictionary<uint, int>();
        var lastCheck = DateTimeOffset.MinValue;
        var availability = _gathering() as IGatheringAvailability;
        if (availability is not null)
            deferred.AddRange(preview.Plan.Todo.Where(static entry => entry.TimedOnly));
        // Zone by zone: after each teleport, everything the zone has comes first (2026-11-23: by level
        // alone the whole botanist log needed 229 zone changes, this way 43).
        var normal = preview.Plan.Todo.Where(entry => availability is null || !entry.TimedOnly).ToList();
        var here = new HashSet<uint>();
        async Task ReadZoneAsync()
        {
            if (availability is null)
                return;
            var left = normal.ToArray();
            var previews = await Task.WhenAll(left.Select(entry => availability.PreviewGatherAsync(entry.ItemId, cancellationToken)))
                .ConfigureAwait(false);
            here = left.Where((_, i) => previews[i] is { InCurrentZone: true, Wait: var wait } && wait <= TimeSpan.Zero)
                .Select(static entry => entry.GatheringItemId).ToHashSet();
        }

        await ReadZoneAsync().ConfigureAwait(false);
        while (normal.Count > 0 && stopReason is null)
        {
            while (stopReason is null && availability is not null && deferred.Count > 0 && DateTimeOffset.UtcNow - lastCheck > TimeSpan.FromMinutes(1))
            {
                lastCheck = DateTimeOffset.UtcNow;
                if ((await ChooseDeferredAsync(availability).ConfigureAwait(false)).Choice
                    is not { Kind: TimedGatherChoiceKind.Open } open)
                    break;
                var timed = deferred[open.Index];
                deferred.RemoveAt(open.Index);
                await GatherOneAsync(timed, mayDefer: true).ConfigureAwait(false);
                await ReadZoneAsync().ConfigureAwait(false);
                if (deferred.Contains(timed))
                    break;
                lastCheck = DateTimeOffset.MinValue;
            }

            if (stopReason is not null)
                break;
            var next = GatheringLogPlanner.NextIndex(normal, here);
            var entry = normal[next];
            normal.RemoveAt(next);
            await GatherOneAsync(entry, mayDefer: true).ConfigureAwait(false);
            if (!normal.Any(left => here.Contains(left.GatheringItemId)))
                await ReadZoneAsync().ConfigureAwait(false);
        }

        while (deferred.Count > 0 && stopReason is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (choice, otherReadyAt) = availability is not null
                ? await ChooseDeferredAsync(availability).ConfigureAwait(false)
                : (null, null);
            var timed = deferred[choice?.Index ?? 0];
            deferred.Remove(timed);
            var attempt = attempts[timed.GatheringItemId] = attempts.GetValueOrDefault(timed.GatheringItemId) + 1;
            // Put back again only while another entry is up sooner, and at most a few times.
            await GatherOneAsync(timed, mayDefer: otherReadyAt is not null && attempt <= 3, otherReadyAt).ConfigureAwait(false);
        }

        await NoteGatheredAsync().ConfigureAwait(false);
        await DiscardIfNeededAsync(force: false).ConfigureAwait(false);

        Publish("完成", finished: true);
        var summary = $"{JobNames.Name(request.JobId)}采集笔记：新完成 {completed} 条，失败 {failed} 条，丢弃 {discarded} 组。"
                      + (stopReason is not null ? $"提前停下：{stopReason}。" : string.Empty)
                      + (problems.Count > 0 ? $"没采成：{string.Join("；", problems.Take(5))}{(problems.Count > 5 ? $" 等 {problems.Count} 条" : string.Empty)}。" : string.Empty);
        Report(summary);
        return summary;
    }

    /// <summary>
    /// Debug: finds a normal (untimed) node of this job holding two still-missing log entries,
    /// gathers the first with the second as a bonus item and reports whether both got logged.
    /// </summary>
    public async Task<string> TestNodeBonusAsync(uint jobId, CancellationToken cancellationToken)
    {
        var preview = await PreviewGatheringLogAsync(new GatheringLogRequest(jobId, false, false, false, 1, []), cancellationToken)
            .ConfigureAwait(false);
        var todo = preview.Plan.Todo.Where(static e => !e.Collectable && !e.TimedOnly && !e.Hidden)
            .ToDictionary(static e => e.GatheringItemId);
        var bases = _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringPointBase>();
        var points = _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringPoint>();
        var transients = _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringPointTransient>();
        (GatheringLogEntry A, GatheringLogEntry B)? pair = null;
        foreach (var point in points)
        {
            if (point.GatheringPointBase.RowId == 0 || bases.GetRowOrDefault(point.GatheringPointBase.RowId) is not { } pointBase)
                continue;
            if (transients.GetRowOrDefault(point.RowId) is { } t && (t.GatheringRarePopTimeTable.RowId != 0 || t.EphemeralStartTime != 65535))
                continue;
            var here = pointBase.Item.Select(static r => r.RowId).Where(todo.ContainsKey).Distinct().Select(id => todo[id])
                .OrderBy(static e => e.Level).ToList();
            if (here.Count >= 2 && (pair is null || here[0].Level < pair.Value.A.Level))
                pair = (here[0], here[1]);
        }

        if (pair is not { } found)
            return "没有找到同一个采集点上有两条未收录的条目。";
        Report($"测试顺带采集：{found.A.Name} + {found.B.Name}");
        var gathering = _gathering() ?? throw new ProgressionException("采集引擎不可用。");
        var result = await gathering.ExecuteGatherAsync(new Ruri.Core.Integrations.GatherExecutionRequest(found.A.ItemId, 1)
        {
            ReturnWhenDone = false,
            BonusItemIds = [found.B.ItemId],
        }, cancellationToken).ConfigureAwait(false);
        var logged = await _game.ReadGatheredLogItemsAsync([found.A.GatheringItemId, found.B.GatheringItemId], cancellationToken)
            .ConfigureAwait(false);
        return $"{found.A.Name}：{(logged.Contains(found.A.GatheringItemId) ? "已收录" : "未收录")}，"
               + $"{found.B.Name}：{(logged.Contains(found.B.GatheringItemId) ? "已收录（顺带）" : "未收录")}；采集结果 {result.Disposition} {result.Detail}";
    }

    /// <summary>Timed log items of a job with the wait until each opens, soonest first (debug listing).</summary>
    public async Task<string> DescribeTimedItemsAsync(uint jobId, CancellationToken cancellationToken)
    {
        if (_gathering() is not Ruri.Core.Integrations.IGatheringAvailability availability)
            return "采集引擎不支持查询。";
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var items = catalogs.GatheringLog.Where(entry => entry.ClassJobId == jobId && entry.TimedOnly).ToArray();
        var waits = await Task.WhenAll(items.Select(entry => availability.PreviewGatherAsync(entry.ItemId, cancellationToken))).ConfigureAwait(false);
        return string.Join("；", items.Zip(waits).Where(static x => x.Second is { } a && a.Wait > TimeSpan.FromMinutes(1)).OrderBy(static x => x.Second!.Value.Wait)
            .Take(20).Select(x => $"{ItemName(x.First.ItemId)}({x.First.ItemId}) {x.Second!.Value.Wait.TotalMinutes:0}分"));
    }
}
