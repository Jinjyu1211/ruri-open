using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Progression;
using Ruri.Core.Quests;
using Ruri.QuestRuns;
using Ruri.Quests.Allied;
using Ruri.Quests.Model;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 友好部族日常 (crafting / gathering allied societies): spend today's allowance (12, at most 3 per
/// society) on quests ruri can run by itself: crafting quests and mining / botany quests (their
/// items come from quest-only nodes in the quest area). The quest engine does a society's dailies together
/// (<see cref="AlliedDailyRunner"/>); the steps it cannot do are tried from the quest's ToDo targets.
/// Quests with enemies are left out. Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    private IReadOnlyList<AlliedSociety>? _alliedSocieties;

    public sealed record AlliedSocietyOverview(int Allowance, IReadOnlyList<(AlliedSociety Society, AlliedSocietyState State)> Societies, DateTimeOffset NextReset);

    public sealed record AlliedSocietyRequest(uint PreferredCrafter, IReadOnlyList<uint> Priority, IReadOnlyList<uint> Excluded, bool DryRun = false, bool Unlock = true)
    {
        /// <summary>Also dailies without crafting or gathering whose path only walks and talks.</summary>
        public bool Talks { get; init; }
    }

    internal async Task<IReadOnlyList<AlliedSociety>> AlliedSocietiesAsync(CancellationToken cancellationToken)
    {
        if (_alliedSocieties is { } cached)
            return cached;
        var builder = await QuestCatalogAsync().ConfigureAwait(false);
        var built = await Task.Run(() => builder.AlliedSocieties(cancellationToken), cancellationToken).ConfigureAwait(false);
        _log.Information("[Allied] " + string.Join("; ", built.Select(s =>
            $"{s.TribeId} {s.Name} {s.Type}: {s.Dailies.Count} dailies ({s.Dailies.Count(static d => d.Kind == QuestWorkKind.Craft)} craft), unlock {s.UnlockQuestId}")));
        try
        {
            var paths = await QuestPaths.GetAsync().ConfigureAwait(false);
            _engineTalkQuests = paths.Quests.Where(IsOnlyTalk).Select(static path => path.Id.QuestRowId ?? 0).Where(static id => id != 0).ToHashSet();
            _engineFishQuests = paths.Quests
                .Where(static path => !path.Disabled && path.Sequences.Any(static s => s.Steps.Any(static step => step.Type == QuestStepType.Fish)))
                .Select(static path => path.Id.QuestRowId ?? 0).Where(static id => id != 0).ToHashSet();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Allied] Quest paths not readable; fishing quests are left out.");
        }

        _log.Information($"[Allied] Dailies with fishing steps: {built.Sum(static s => s.Dailies.Count(static d => _engineFishQuests.Contains(d.QuestId)))}.");
        _alliedSocieties = built;
        return built;
    }

    public async Task<AlliedSocietyOverview> ReadAlliedSocietiesAsync(CancellationToken cancellationToken)
    {
        var societies = await AlliedSocietiesAsync(cancellationToken).ConfigureAwait(false);
        var builder = await QuestCatalogAsync().ConfigureAwait(false);
        var (allowance, states) = await Journal.ReadAlliedStatesAsync(societies, builder.ReputationCap, cancellationToken).ConfigureAwait(false);
        return new AlliedSocietyOverview(
            allowance,
            societies.Select(s => (s, states[s.TribeId])).ToList(),
            AlliedSocietyRules.NextReset(DateTimeOffset.UtcNow));
    }

    /// <summary>True when ruri can run the quest by itself.</summary>
    /// <remarks>
    /// Crafting quests (also the crafter variant of Namazu quests: crafters craft, gatherers
    /// gather) and mining / botany quests with quest-only nodes. Quest steps that use objects are
    /// run from the quest's ToDo targets. Quests with enemies (some Ixal) are skipped, and fishing
    /// variants are not run (miner / botanist is used instead).
    /// </remarks>
    internal static bool CanRunAlliedQuest(RepeatableQuest quest) => AlliedSocietyRules.CanRun(quest, _engineFishQuests.Contains(quest.QuestId));

    internal static IReadOnlyList<uint> JobsFor(RepeatableQuest quest) => AlliedSocietyRules.JobsFor(quest, _engineFishQuests.Contains(quest.QuestId));

    /// <summary>Quests (sheet rows) whose path fishes; empty until the paths are loaded.</summary>
    private static volatile IReadOnlySet<uint> _engineFishQuests = new HashSet<uint>();

    /// <summary>Quests (sheet rows) whose path only walks and talks; empty until the paths are loaded.</summary>
    private static volatile IReadOnlySet<uint> _engineTalkQuests = new HashSet<uint>();

    private static bool CanTalkAlliedQuest(RepeatableQuest quest) => !quest.HasCombat && _engineTalkQuests.Contains(quest.QuestId);

    private static bool IsOnlyTalk(QuestPath path)
        => !path.Disabled && path.Sequences.All(static s => s.Steps.Count > 0 && s.Steps.All(static step =>
            step.Type is QuestStepType.AcceptQuest or QuestStepType.Interact or QuestStepType.WalkTo or QuestStepType.Say
                or QuestStepType.Emote or QuestStepType.CompleteQuest));

    /// <summary>Rounds of one run: a hand-in that raises the rank opens new dailies.</summary>
    private const int MaxAlliedRounds = 4;

    /// <summary>Set by the plugin: reads the dailies of a society and runs them together.</summary>
    public QuestEngineHost? QuestHost { get; set; }

    public async Task<string> RunAlliedSocietiesAsync(AlliedSocietyRequest request, CancellationToken cancellationToken)
    {
        // Today's dailies first (minutes), then the unlock / rank-up story quests (can be long, can get
        // stuck), then whatever those opened for today.
        var dailies = await RunAlliedDailiesAsync(request, again: false, cancellationToken).ConfigureAwait(false);
        if (!request.Unlock)
            return dailies;
        if (request.DryRun)
        {
            var preview = await PreviewAlliedUnlocksAsync(request, cancellationToken).ConfigureAwait(false);
            return preview.Count == 0 ? dailies : string.Join("；", preview) + "；" + dailies;
        }

        var unlockLines = await UnlockAlliedSocietiesAsync(request, cancellationToken).ConfigureAwait(false);
        if (unlockLines.Count == 0)
            return dailies;
        // Societies that were unlocked or went up a rank offer dailies today as well.
        dailies += await RunAlliedDailiesAsync(request, again: true, cancellationToken).ConfigureAwait(false);
        return dailies + string.Join("；", unlockLines);
    }

    /// <summary>What is left to do today, as the game has it now.</summary>
    private sealed record AlliedRound(int Allowance, IReadOnlyList<AlliedSocietyVisit> Visits, IReadOnlyList<(AlliedSociety Society, AlliedDailyState Today)> Dailies);

    /// <summary>The dailies one run may do.</summary>
    /// <param name="Left">Dailies that could not be done in this run: not tried again.</param>
    private sealed record AlliedScope(AlliedSocietyRequest Request, bool Fisher, HashSet<uint> Left)
    {
        public bool May(AlliedSociety society, AlliedDaily daily)
            => !Left.Contains(RowOf(daily))
               && QuestOf(society, daily) is { } quest
               && (CanRunAlliedQuest(quest) || (Request.Talks && CanTalkAlliedQuest(quest)))
               && (Fisher || !_engineFishQuests.Contains(quest.QuestId));
    }

    private static uint RowOf(AlliedDaily daily) => daily.Quest.QuestRowId ?? 0;

    private static RepeatableQuest? QuestOf(AlliedSociety society, AlliedDaily daily)
        => society.Dailies.FirstOrDefault(quest => quest.QuestId == RowOf(daily));

    private static string Describe(AlliedSocietyVisit visit) => $"{visit.Society.Name}×{visit.Quests}";

    private async Task<AlliedRound> PlanAlliedRoundAsync(AlliedScope scope, QuestEngineHost engine, CancellationToken cancellationToken)
    {
        var overview = await ReadAlliedSocietiesAsync(cancellationToken).ConfigureAwait(false);
        if (overview.Allowance < 0)
            throw new ProgressionException("读不到友好部族的每日额度。");
        var dailies = new List<(AlliedSociety Society, AlliedDailyState Today)>();
        var states = new Dictionary<uint, AlliedSocietyState>();
        var offered = new Dictionary<uint, int>();
        foreach (var (society, state) in overview.Societies)
        {
            states[society.TribeId] = state;
            if (!state.Unlocked || await engine.ReadAlliedDailiesAsync(society.TribeId, cancellationToken).ConfigureAwait(false) is not { } today)
                continue;
            dailies.Add((society, today));
            offered[society.TribeId] = today.Offered.Count(daily => scope.May(society, daily));
            states[society.TribeId] = state with { OpenQuestIds = today.Accepted.Where(daily => scope.May(society, daily)).Select(RowOf).ToArray() };
        }

        var visits = AlliedSocietyRules.Plan(
            overview.Allowance,
            overview.Societies.Select(static p => p.Society).ToList(),
            states,
            scope.Request.Priority,
            scope.Request.Excluded.ToHashSet(),
            society => dailies.Any(entry => entry.Society == society),
            offered);
        return new AlliedRound(overview.Allowance, visits, dailies);
    }

    private async Task<string> RunAlliedDailiesAsync(AlliedSocietyRequest request, bool again, CancellationToken cancellationToken)
    {
        var engine = QuestHost ?? throw new ProgressionException("任务引擎没有加载，友好部族日常做不了。");
        // A quest that fishes on the way (also some crafting ones) needs a fisher.
        var levels = await _game.ReadJobLevelsAsync([JobNames.Fisher], cancellationToken).ConfigureAwait(false);
        var scope = new AlliedScope(request, levels.GetValueOrDefault(JobNames.Fisher) > 0, []);
        var round = await PlanAlliedRoundAsync(scope, engine, cancellationToken).ConfigureAwait(false);
        if (request.DryRun)
            return DescribeRound(round, scope);
        if (round.Visits.Count == 0)
            return again ? string.Empty : NothingAllied(round);

        foreach (var (society, today) in round.Dailies.Where(entry => !request.Excluded.Contains(entry.Society.TribeId)))
        {
            foreach (var daily in today.Accepted.Where(daily => !scope.May(society, daily)))
                Report($"{society.Name}：已接的任务「{daily.Name.Trim()}」需要手动完成");
        }

        var startJob = await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false);
        var done = new Dictionary<uint, (string Name, int Count)>();
        for (var n = 0; n < MaxAlliedRounds && round.Visits.Count > 0; n++)
        {
            Report($"友好部族：今天剩 {round.Allowance} 个，计划 {string.Join("、", round.Visits.Select(Describe))}");
            foreach (var visit in await ByTravelAsync(round.Visits, engine, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = await RunSocietyAsync(visit, scope, engine, cancellationToken).ConfigureAwait(false);
                if (count > 0)
                    done[visit.Society.TribeId] = (visit.Society.Name, done.GetValueOrDefault(visit.Society.TribeId).Count + count);
            }

            round = await PlanAlliedRoundAsync(scope, engine, cancellationToken).ConfigureAwait(false);
        }

        if (startJob != 0 && await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) != startJob)
        {
            await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
            var restored = await _jobs.SwitchJobAsync(startJob, cancellationToken).ConfigureAwait(false);
            _log.Information($"[Allied] Back to job {startJob}: {restored.Disposition} {restored.Detail}");
        }

        var summary = done.Count == 0
            ? $"友好部族：这次一个也没交成，今天还剩 {round.Allowance} 个。"
            : $"友好部族：交了 {string.Join("、", done.Values.Select(static d => $"{d.Name}×{d.Count}"))}，今天还剩 {round.Allowance} 个。";
        Report(summary);
        return summary;
    }

    private static string NothingAllied(AlliedRound round) => round.Allowance == 0
        ? "今天的友好部族额度已经用完了。"
        : "没有能自动做的友好部族日常（部族都没解锁、今天已做完，或剩下的是战斗/对话类）。";

    /// <summary>For the preview: every unlocked society's dailies of today by name.</summary>
    private static string DescribeRound(AlliedRound round, AlliedScope scope)
    {
        var plan = round.Visits.Count == 0 ? NothingAllied(round) : $"计划 {string.Join("、", round.Visits.Select(Describe))}";
        var lists = round.Dailies.Where(static entry => entry.Today.Accepted.Count + entry.Today.Offered.Count > 0).Select(entry =>
        {
            string Name(AlliedDaily daily) => scope.May(entry.Society, daily) ? daily.Name.Trim() : $"{daily.Name.Trim()}（不做）";
            return $"{entry.Society.Name} 还有 {string.Join("、", entry.Today.Accepted.Select(daily => $"{Name(daily)}（已接）").Concat(entry.Today.Offered.Select(Name)))}";
        });
        return $"友好部族（预览）：剩 {round.Allowance} 个，{plan}；{string.Join("；", lists)}";
    }

    /// <summary>The visits in the order that takes the least travel from here.</summary>
    private async Task<IReadOnlyList<AlliedSocietyVisit>> ByTravelAsync(
        IReadOnlyList<AlliedSocietyVisit> visits, QuestEngineHost engine, CancellationToken cancellationToken)
    {
        if (visits.Count < 2)
            return visits;
        try
        {
            var game = await engine.ReadsAsync().ConfigureAwait(false);
            if (await game.PositionAsync(cancellationToken).ConfigureAwait(false) is not { } position)
                return visits;
            var start = new TourPlace(await game.TerritoryAsync(cancellationToken).ConfigureAwait(false), position);
            var camps = visits.Select(static visit => visit.Society.Dailies
                .Select(static quest => quest.Issuer).Where(static issuer => issuer is { HasPosition: true })
                .Select(static issuer => new TourPlace(issuer!.TerritoryId, issuer.Position)).Take(1).ToArray()).ToList();
            var cost = await AlliedTravelCost.LoadAsync(
                game, camps.SelectMany(static camp => camp).Select(static place => place.Territory), cancellationToken).ConfigureAwait(false);
            var order = AlliedTour.Order(
                start, camps.Select(static camp => (IReadOnlyList<TourStop>)[new TourStop(camp)]).ToArray(), null, cost.Between);
            return order.Select(index => visits[index]).ToArray();
        }
        catch (InvalidOperationException ex)
        {
            _log.Warning($"[Allied] Places not readable, societies stay in order of need: {ex.Message}");
            return visits;
        }
    }

    /// <summary>A society's dailies together; what could not be done is left out of the rest of the run.</summary>
    private async Task<int> RunSocietyAsync(AlliedSocietyVisit visit, AlliedScope scope, QuestEngineHost engine, CancellationToken cancellationToken)
    {
        var society = visit.Society;
        var result = await engine.RunAlliedDailiesAsync(
            new AlliedDailyRequest
            {
                Tribe = society.TribeId,
                Maximum = visit.Quests - visit.OpenQuestIds.Count,
                Include = daily => scope.May(society, daily),
                UseJob = (daily, ct) => ReasonAsync(() => UseAlliedJobAsync(society, daily, scope.Request, ct)),
                Craft = (crafts, ct) => ReasonAsync(() => CraftForDailiesAsync(society, crafts, ct)),
            },
            Report,
            cancellationToken).ConfigureAwait(false);
        Report(result.Detail);
        var handed = result.HandedIn;
        foreach (var failed in result.Results.Where(static r => !r.Success))
        {
            cancellationToken.ThrowIfCancellationRequested();
            scope.Left.Add(failed.Quest.QuestRowId ?? 0);
            if (await FinishAlliedQuestAsync(society, failed.Quest.QuestRowId ?? 0, cancellationToken).ConfigureAwait(false))
                handed++;
        }

        // What is still in the journal was tried; offers are only taken up again when something moved.
        if (await engine.ReadAlliedDailiesAsync(society.TribeId, cancellationToken).ConfigureAwait(false) is { } after)
            scope.Left.UnionWith((handed > 0 ? after.Accepted : after.Accepted.Concat(after.Offered)).Select(RowOf));
        return handed;
    }

    /// <summary>The engine could not do a daily: the rest of it from the quest's ToDo targets.</summary>
    private async Task<bool> FinishAlliedQuestAsync(AlliedSociety society, uint questId, CancellationToken cancellationToken)
    {
        if (society.Dailies.FirstOrDefault(q => q.QuestId == questId) is not { } quest || !CanRunAlliedQuest(quest)
            || !await Journal.IsQuestAcceptedAsync(questId, cancellationToken).ConfigureAwait(false))
            return false;
        Report($"「{quest.Name.Trim()}」剩下的步骤换个办法做");
        try
        {
            var job = await Journal.AcceptedJobAsync(questId, cancellationToken).ConfigureAwait(false);
            return await RunQuestStepsAsync(quest, job, cancellationToken).ConfigureAwait(false);
        }
        catch (ProgressionException ex)
        {
            Report($"「{quest.Name.Trim()}」：{ex.Message}");
            return false;
        }
    }

    /// <summary>A daily is synced to the class it is accepted with, and goes on with it.</summary>
    private async Task UseAlliedJobAsync(AlliedSociety society, AlliedDaily daily, AlliedSocietyRequest request, CancellationToken cancellationToken)
    {
        if (QuestOf(society, daily) is not { } quest)
            return;
        var jobs = JobsFor(quest);
        if (jobs.Count == 0)
            jobs = (society.Type == AlliedSocietyType.Gathering ? [16, 17] : JobNames.Crafters).Where(quest.AllowsJob).ToArray();
        var accepted = await Journal.AcceptedJobAsync(quest.QuestId, cancellationToken).ConfigureAwait(false);
        var job = jobs.Contains(accepted) ? accepted : await PickJobAsync(jobs, request.PreferredCrafter, cancellationToken).ConfigureAwait(false);
        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One craft order for the items of several dailies whose materials are in the bag, where the player stands.</summary>
    private async Task CraftForDailiesAsync(AlliedSociety society, IReadOnlyList<AlliedCraft> crafts, CancellationToken cancellationToken)
    {
        var orders = new List<Dictionary<string, object?>>();
        var names = new List<string>();
        foreach (var craft in crafts)
        {
            if (QuestOf(society, craft.Daily)?.CraftsFor(craft.Job).FirstOrDefault(c => c.ItemId == craft.ItemId) is not { } recipe)
                continue;
            var bag = new Dictionary<uint, int>();
            foreach (var material in recipe.MaterialsPerCraft.Keys)
                bag[material] = await BagCountAsync(material, cancellationToken).ConfigureAwait(false);
            if (QuestMenuText.CraftsFromMaterials(recipe, id => bag.GetValueOrDefault(id)) < craft.Count)
                continue;
            orders.Add(BuildOrder(craft.ItemId, recipe.RecipeId, craft.Job, craft.Count, craft.HighQuality, collectable: false));
            names.Add($"{ItemName(craft.ItemId)}×{craft.Count}");
        }

        // A single one is made by the daily itself.
        if (orders.Count < 2)
            return;
        Report($"{society.Name}：一起制作 {string.Join("、", names)}");
        if (!await _game.EnsureOnFootAsync("Allied", cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("没能下坐骑");
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        using var asIs = Ruri.Core.Execution.CraftInPlace.BeginAsIs();
        var result = await _runOrders(JsonSerializer.Serialize(orders, OrderJson), cancellationToken).ConfigureAwait(false);
        if (!result.Success)
            throw new ProgressionException(result.Detail ?? "制作没有完成");
    }

    /// <summary>The current job when it can do the quest, else the preferred crafter, else the first allowed.</summary>
    private async Task<uint> PickJobAsync(IReadOnlyList<uint> allowed, uint preferred, CancellationToken cancellationToken)
    {
        var current = await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false);
        if (allowed.Contains(current))
            return current;
        if (preferred != 0 && allowed.Contains(preferred))
            return preferred;
        return allowed.Count > 0 ? allowed[0] : throw new ProgressionException("没有能做这个任务的职业。");
    }

    /// <summary>Debug: the quest menu of a society's NPC (/ruri p asmenu tribeId).</summary>
    public async Task<string> TestAlliedMenuAsync(uint tribeId, CancellationToken cancellationToken)
    {
        var society = (await AlliedSocietiesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(s => s.TribeId == tribeId)
                      ?? throw new ProgressionException($"没有部族 {tribeId}。");
        var issuer = society.Dailies.Select(static q => q.Issuer).FirstOrDefault(static i => i is { HasPosition: true })
                     ?? throw new ProgressionException($"{society.Name} 的日常 NPC 没有位置。");
        var menu = await OpenQuestMenuAsync(issuer, cancellationToken).ConfigureAwait(false);
        var choice = QuestMenuText.ChooseOffered(menu.Entries, society.Dailies, CanRunAlliedQuest);
        await CloseQuestMenuAsync(cancellationToken).ConfigureAwait(false);
        return $"{issuer.Name}：[{string.Join(" | ", menu.Entries)}] 可做：{choice?.Quest.Name ?? "无"}";
    }
}
