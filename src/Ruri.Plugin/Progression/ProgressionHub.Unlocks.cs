using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Progression;
using Ruri.Core.Automation;
using Ruri.Core.Quests;

namespace Ruri.ProgressionRuns;

/// <summary>
/// Unlock steps: runs the prerequisite quest chain of a feature (allied society unlock / rank-up
/// story quests, relic line prerequisites and stage quests), one quest at a time, checking completion
/// in the game after each. Ruri's quest engine does them; quests it has no path for go to Questionable,
/// which ruri then supervises.
/// The chain comes from the Quest sheet (<see cref="QuestChainPlanner"/>). Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>The unfinished prerequisite chain of <paramref name="target"/> (oldest first).</summary>
    public async Task<QuestChainPlan> PlanQuestChainAsync(uint target, bool includeTarget, CancellationToken cancellationToken)
    {
        var catalog = await QuestCatalogAsync().ConfigureAwait(false);
        // Collect the whole prerequisite tree once, then read completion for all of it.
        var tree = new HashSet<uint>();
        var stack = new Stack<uint>([target]);
        while (stack.Count > 0 && tree.Count < 2000)
        {
            var id = stack.Pop();
            if (!tree.Add(id) || catalog.Requirement(id) is not { } req)
                continue;
            foreach (var p in req.Previous)
                stack.Push(p);
        }

        var done = await _game.ReadCompletedQuestsAsync(tree, cancellationToken).ConfigureAwait(false);
        return QuestChainPlanner.Plan(target, catalog.Requirement, done.Contains, includeTarget);
    }

    /// <summary>
    /// Runs the chain up to <paramref name="target"/> (and the target itself unless
    /// <paramref name="includeTarget"/> is off). Returns null when everything is done, otherwise why it stopped.
    /// </summary>
    public async Task<string?> RunQuestChainAsync(uint target, string label, bool includeTarget, CancellationToken cancellationToken)
    {
        var plan = await PlanQuestChainAsync(target, includeTarget, cancellationToken).ConfigureAwait(false);
        if (plan.Blocker is { } blocker && plan.Quests.Count == 0)
            return $"{label}：{blocker}";
        if (plan.Quests.Count == 0)
            return null;
        Report($"{label}：要先做 {plan.Quests.Count} 个任务（{string.Join(" → ", plan.Quests.Take(6).Select(static q => q.Name))}{(plan.Quests.Count > 6 ? " …" : string.Empty)}）");
        foreach (var quest in plan.Quests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await RunStoryQuestAsync(quest, cancellationToken).ConfigureAwait(false))
                return $"{label}：任务「{quest.Name}」（{quest.QuestId}）没能自动完成，请手动完成后再试";
        }

        return plan.Blocker is { } after ? $"{label}：{after}" : null;
    }

    /// <summary>
    /// Set by the plugin: ruri's own quest engine (quest sheet row, report) → null when it has no path
    /// for the quest. Questionable is only the fallback for those.
    /// </summary>
    public Func<uint, Action<string>, CancellationToken, Task<Ruri.Quests.Engine.QuestRunResult?>>? QuestEngine { get; set; }

    /// <summary>The engine's result for a quest, or null when Questionable has to do it.</summary>
    private async Task<bool?> RunWithEngineAsync(uint questId, string name, CancellationToken cancellationToken)
    {
        if (QuestEngine is not { } engine)
            return null;
        Report($"任务「{name}」：开始");
        if (await engine(questId, Report, cancellationToken).ConfigureAwait(false) is not { } result)
            return null;
        Report(result.Detail);
        return result.Success;
    }

    /// <summary>Runs one quest to its end: with ruri's engine, or with Questionable when ruri has no path for it.</summary>
    private async Task<bool> RunStoryQuestAsync(QuestRequirement quest, CancellationToken cancellationToken)
    {
        if ((await _game.ReadCompletedQuestsAsync([quest.QuestId], cancellationToken).ConfigureAwait(false)).Count > 0)
            return true;
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        // DoH/DoL-only quests (allied society unlocks, relic quests) are accepted on such a job.
        var current = await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false);
        if (quest.Jobs.Count > 0 && !quest.Jobs.Contains(current))
        {
            var levels = await _game.ReadJobLevelsAsync(quest.Jobs, cancellationToken).ConfigureAwait(false);
            var job = quest.Jobs.Where(j => levels.GetValueOrDefault(j) >= quest.Level).DefaultIfEmpty(quest.Jobs[0]).First();
            await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        }
        else if (quest.BattleOnly && Ruri.Core.Progression.JobNames.All.Contains(current))
        {
            // Battle-job quests: the highest battle job that has a gear set (fights are Questionable's
            // combat plugin's business).
            var battle = await BestBattleJobAsync(cancellationToken).ConfigureAwait(false);
            if (battle == 0)
            {
                Report($"「{quest.Name}」要用战斗职业接，但没找到有套装的战斗职业");
                return false;
            }

            var result = await _jobs.SwitchJobAsync(battle, cancellationToken).ConfigureAwait(false);
            if (result.Disposition != AutomationDisposition.Completed)
            {
                Report($"切换到战斗职业失败：{result.Detail}");
                return false;
            }
        }

        if (await RunWithEngineAsync(quest.QuestId, quest.Name, cancellationToken).ConfigureAwait(false) is { } engineResult)
            return engineResult;
        if (!_questionable.GetStatus().Available)
            throw new ProgressionException($"ruri 没有任务「{quest.Name}」的路径，Questionable 也没装或没启用，请手动完成。");
        var shortId = (quest.QuestId - 0x10000).ToString();
        Report($"Questionable：开始任务「{quest.Name}」");
        var begin = await _questionable.BeginQuestAsync(shortId, cancellationToken).ConfigureAwait(false);
        if (begin.Disposition != AutomationDisposition.Completed)
        {
            Report($"Questionable 没有开始「{quest.Name}」：{begin.Detail}");
            return false;
        }

        // A quest ruri knows the steps of (gather / craft for a society) is finished by ruri itself when
        // Questionable gets stuck on it.
        var own = (await QuestCatalogAsync().ConfigureAwait(false)).Quest(quest.QuestId);
        var ownJob = await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false);
        var ownWork = own is not null && (own.GatherItemByJob.ContainsKey(ownJob) || own.CraftsFor(ownJob).Count > 0);
        if (await WaitForQuestAsync(quest.QuestId, quest.Name, shortId, cancellationToken, ownWork ? 0 : QuestStallRestarts).ConfigureAwait(false))
            return true;
        if (!ownWork || !await Journal.IsQuestAcceptedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false))
            return false;
        Report($"「{quest.Name}」剩下的步骤由 ruri 自己做");
        await _game.EnsureOnFootAsync("Quest", cancellationToken).ConfigureAwait(false);
        return await RunQuestToEndAsync(own!, ownJob, cancellationToken).ConfigureAwait(false);
    }

    private static readonly TimeSpan QuestStallLimit = TimeSpan.FromSeconds(60);
    private const int QuestStallRestarts = 3;

    /// <summary>
    /// Waits until the game lists the quest as completed. Questionable stopping, or standing still
    /// after a few restarts, or the time limit ends the wait; Questionable is stopped then.
    /// </summary>
    private async Task<bool> WaitForQuestAsync(uint questId, string name, string shortId, CancellationToken cancellationToken,
        int maxRestarts = QuestStallRestarts)
    {
        var deadline = DateTime.UtcNow + QuestTimeout;
        DateTime? idleSince = null;
        var watch = new QuestStallWatch(QuestStallLimit);
        var restarts = 0;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                if ((await _game.ReadCompletedQuestsAsync([questId], cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    Report($"任务「{name}」完成");
                    return true;
                }

                if (_questionable.GetStatus().IsRunning)
                {
                    idleSince = null;
                    var sequence = await _game.Journal.QuestSequenceAsync(questId, cancellationToken).ConfigureAwait(false);
                    var (position, busy) = await _game.ReadStandingAsync(cancellationToken).ConfigureAwait(false);
                    if (!watch.IsStalled(position, sequence, busy, DateTimeOffset.UtcNow))
                        continue;
                    if (++restarts > maxRestarts)
                    {
                        Report($"Questionable 一直停在原地，「{name}」没有完成");
                        return false;
                    }

                    // Landing by hand also gets it out of a landing step it cannot do.
                    Report($"Questionable 原地 {QuestStallLimit.TotalSeconds:0} 秒没动，停下、下坐骑、重新开始「{name}」（第 {restarts} 次）");
                    await _questionable.StopAsync(cancellationToken).ConfigureAwait(false);
                    await _game.EnsureOnFootAsync("Quest", cancellationToken).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                    watch.Reset();
                    var again = await _questionable.BeginQuestAsync(shortId, cancellationToken).ConfigureAwait(false);
                    if (again.Disposition != AutomationDisposition.Completed)
                    {
                        Report($"Questionable 没有重新开始「{name}」：{again.Detail}");
                        return false;
                    }

                    continue;
                }

                idleSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - idleSince >= QuestIdleGrace)
                {
                    Report($"Questionable 停下了，「{name}」没有完成");
                    return false;
                }
            }

            Report($"「{name}」{QuestTimeout.TotalMinutes:0} 分钟没有完成");
            return false;
        }
        finally
        {
            if (_questionable.GetStatus().IsRunning)
                await _questionable.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Job ids of the battle jobs (not base classes, not blue mage).</summary>
    private static readonly uint[] BattleJobs = [19, 20, 21, 22, 23, 24, 25, 27, 28, 30, 31, 32, 33, 34, 35, 37, 38, 39, 40, 41, 42];

    /// <summary>The highest-level battle job with a saved gear set, or 0.</summary>
    private Task<uint> BestBattleJobAsync(CancellationToken cancellationToken) => BestJobAsync(BattleJobs, cancellationToken);

    /// <summary>The highest-level job of these with a saved gear set, or 0.</summary>
    private async Task<uint> BestJobAsync(IReadOnlyList<uint> jobs, CancellationToken cancellationToken)
    {
        var levels = await _game.ReadJobLevelsAsync(jobs, cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.OrderByDescending(j => levels.GetValueOrDefault(j)))
        {
            if (levels.GetValueOrDefault(job) <= 0)
                break;
            var (set, _) = await _game.FindGearsetAsync(job, cancellationToken).ConfigureAwait(false);
            if (set >= 0)
                return job;
        }

        return 0;
    }

    // ---------------------------------------------------------------- allied societies

    /// <summary>
    /// Unlocks the societies that are not unlocked yet (their unlock quest chain) and runs the
    /// rank-up story quest of every society whose reputation is capped. Returns a line per society.
    /// </summary>
    public async Task<IReadOnlyList<string>> UnlockAlliedSocietiesAsync(AlliedSocietyRequest request, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var catalog = await QuestCatalogAsync().ConfigureAwait(false);
        var overview = await ReadAlliedSocietiesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (society, state) in overview.Societies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Excluded.Contains(society.TribeId) || society.UnlockQuestId == 0)
                continue;
            if (!state.Unlocked)
            {
                var stop = await RunQuestChainAsync(society.UnlockQuestId, $"解锁{society.Name}", includeTarget: true, cancellationToken).ConfigureAwait(false);
                lines.Add(stop ?? $"{society.Name}：已解锁");
                continue;
            }

            if (!AlliedSocietyRules.IsCapped(state, society.MaxRank))
                continue;
            var rankUps = society.RankUpQuestIds.Select(id => (id, catalog.RankOf(id))).ToList();
            var done = await _game.ReadCompletedQuestsAsync(society.RankUpQuestIds, cancellationToken).ConfigureAwait(false);
            var next = QuestChainPlanner.NextRankUp(rankUps, state.Rank, done.Contains);
            if (next == 0)
                continue;
            var stopped = await RunQuestChainAsync(next, $"{society.Name}升级剧情", includeTarget: true, cancellationToken).ConfigureAwait(false);
            lines.Add(stopped ?? $"{society.Name}：升级剧情完成");
        }

        return lines;
    }

    /// <summary>Dry run: which societies would be unlocked / ranked up and how many quests that takes.</summary>
    private async Task<IReadOnlyList<string>> PreviewAlliedUnlocksAsync(AlliedSocietyRequest request, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var overview = await ReadAlliedSocietiesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (society, state) in overview.Societies)
        {
            if (request.Excluded.Contains(society.TribeId) || state.Unlocked || society.UnlockQuestId == 0)
                continue;
            var plan = await PlanQuestChainAsync(society.UnlockQuestId, includeTarget: true, cancellationToken).ConfigureAwait(false);
            lines.Add(plan.Blocker is { } b ? $"{society.Name}：{b}" : $"{society.Name}：解锁要做 {plan.Quests.Count} 个任务");
        }

        return lines;
    }

    // ---------------------------------------------------------------- relic tools

    /// <summary>
    /// Runs a relic line's prerequisite chain (and the quest that hands out the first tool box),
    /// then opens the tool box on the job so the first tool exists. Null when ready.
    /// </summary>
    internal async Task<string?> UnlockRelicLineAsync(Ruri.Core.Relic.RelicLineCatalog catalog, uint job, CancellationToken cancellationToken)
    {
        if (catalog.PrerequisiteQuestId == 0)
            return null;
        var name = Ruri.Core.Relic.RelicToolPlanner.LineName(catalog.Line);
        var stop = await RunQuestChainAsync(catalog.PrerequisiteQuestId, $"{name}前置", includeTarget: true, cancellationToken).ConfigureAwait(false);
        if (stop is not null)
            return stop;

        // The first quest of a line hands out a tool box: opened on the job, it becomes that job's tool.
        var quests = await QuestCatalogAsync().ConfigureAwait(false);
        foreach (var box in quests.RewardItems(catalog.PrerequisiteQuestId))
        {
            if (await BagCountAsync(box, cancellationToken).ConfigureAwait(false) <= 0)
                continue;
            await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
            Report($"打开 {ItemName(box)}（{Ruri.Core.Progression.JobNames.Name(job)}）");
            await _game.UseItemAsync(box, cancellationToken).ConfigureAwait(false);
            await Task.Delay(3000, cancellationToken).ConfigureAwait(false);
            await _game.ConfirmQuestYesnoAsync(cancellationToken, talking: false).ConfigureAwait(false);
            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>One-time quests a stage's upgrade quest needs first (新时代新商品, 来者不善…). Null when ready.</summary>
    internal Task<string?> UnlockRelicStageAsync(Ruri.Core.Relic.RelicJobStage stage, CancellationToken cancellationToken)
        => stage.QuestId == 0
            ? Task.FromResult<string?>(null)
            : RunQuestChainAsync(stage.QuestId, $"{stage.ToToolName}前置", includeTarget: false, cancellationToken);
}
