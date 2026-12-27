using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

/// <summary>Player choices for the crafter / gatherer leveling mode.</summary>
public sealed record DohDolLevelingSettings
{
    /// <summary>Jobs to level, in order (8–15 crafters, 16 MIN, 17 BTN).</summary>
    public IReadOnlyList<uint> Jobs { get; init; } = [];

    public int TargetLevel { get; init; } = 100;

    /// <summary>Below this level the job crafts / gathers freely; from it on it goes to cosmic exploration.</summary>
    public int CosmicFromLevel { get; init; } = 15;

    /// <summary>Off: never go to cosmic exploration; free crafting / gathering all the way.</summary>
    public bool UseCosmic { get; init; } = true;

    /// <summary>Do class quests that unlock actions or features as soon as the level allows.</summary>
    public bool EarlyRequiredQuests { get; init; } = true;

    /// <summary>Do every remaining class quest once the target level is reached.</summary>
    public bool ClassQuestsAtTarget { get; init; } = true;

    /// <summary>
    /// Do the 70–100 trade quests (水晶都 / 萨雷安魔法大学 / 图莱尤拉) as soon as the level allows: they
    /// give a lot of experience. Off: they only count as remaining quests at the target level.
    /// </summary>
    public bool TradeQuests { get; init; } = true;

    /// <summary>Look for better NPC gear every this many levels (0 = never).</summary>
    public int GearCheckEveryLevels { get; init; } = 10;

    /// <summary>Crafts per free-crafting batch (re-planned after each batch).</summary>
    public int CraftBatch { get; init; } = 10;

    /// <summary>Items per free-gathering batch.</summary>
    public int GatherBatch { get; init; } = 30;
}

/// <summary>What the runner knows about one job right now.</summary>
public sealed record DohDolJobState
{
    public required uint ClassJobId { get; init; }

    /// <summary>0 when the job is not unlocked.</summary>
    public required int Level { get; init; }

    public IReadOnlySet<uint> CompletedQuests { get; init; } = new HashSet<uint>();

    /// <summary>Class quests that unlock an action, recipe book, gear set or other feature.</summary>
    public IReadOnlySet<uint> EarlyRequiredQuests { get; init; } = new HashSet<uint>();

    /// <summary>Quests the runner already tried and gave up on this run (missing quest path, failed turn-in).</summary>
    public IReadOnlySet<uint> SkippedQuests { get; init; } = new HashSet<uint>();

    /// <summary>Level at which gear was last checked this run (0 = never).</summary>
    public int LastGearCheckLevel { get; init; }

    /// <summary>False when cosmic exploration cannot be used (module off, job unsupported).</summary>
    public bool CosmicAvailable { get; init; } = true;
}

public enum DohDolStepKind
{
    Done,
    UnlockJob,
    ClassQuest,
    GearCheck,
    FreeCraft,
    FreeGather,
    Cosmic,
}

public sealed record DohDolStep(DohDolStepKind Kind, string Reason, ClassQuest? Quest = null)
{
    public static DohDolStep Done(string reason) => new(DohDolStepKind.Done, reason);
}

/// <summary>
/// Decides the next thing to do for one job: unlock it, do a class quest that is due, check
/// gear, then free crafting/gathering (below <see cref="DohDolLevelingSettings.CosmicFromLevel"/>)
/// or cosmic exploration up to the target, and finally the remaining class quests.
/// Pure: the runner re-plans after every step from fresh game state.
/// </summary>
public static class DohDolLevelingPlanner
{
    public const int MaxLevel = 100;

    public static DohDolStep Next(ClassQuestBook book, DohDolLevelingSettings settings, DohDolJobState job)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(job);
        var name = JobNames.Name(job.ClassJobId);
        if (!JobNames.IsCrafter(job.ClassJobId) && job.ClassJobId is not (16 or 17))
            return DohDolStep.Done($"{name}不支持生产/采集练级（捕鱼人请用钓鱼模式）。");

        var quests = book.ForJob(job.ClassJobId);
        if (job.Level <= 0)
        {
            var first = quests.FirstOrDefault(quest => !job.CompletedQuests.Contains(quest.QuestId)
                && !job.SkippedQuests.Contains(quest.QuestId));
            return first is null
                ? DohDolStep.Done($"{name}还没有解锁，也没有能自动接的入门任务：请先到{quests.FirstOrDefault()?.IssuerZone ?? "职业行会"}解锁。")
                : new DohDolStep(DohDolStepKind.UnlockJob, $"{name}还没有解锁：先做入门任务「{first.Name}」。", first);
        }

        var target = Math.Clamp(settings.TargetLevel, 1, MaxLevel);
        var reached = job.Level >= target;

        // Class quests that are due now: early-required ones (and the chain before them) once
        // the level allows, everything at the target level.
        var due = DueQuest(book, settings, job, quests, reached);
        if (due is not null)
        {
            var early = !reached && job.EarlyRequiredQuests.Contains(due.QuestId);
            return new DohDolStep(DohDolStepKind.ClassQuest,
                reached
                    ? $"{name}已到 {job.Level} 级：做职业任务「{due.Name}」（{due.Level} 级）。"
                    : due.IsTrade
                        ? $"{name} {job.Level} 级：做交易职业任务「{due.Name}」（{due.Level} 级，经验多）。"
                    : early
                        ? $"「{due.Name}」会解锁技能或功能，{due.Level} 级就先做。"
                        : $"「{due.Name}」是后面必做任务的前置，先做。",
                due);
        }

        if (reached)
            return DohDolStep.Done(ReachedText(name, target, settings, job, quests));

        if (settings.GearCheckEveryLevels > 0
            && (job.LastGearCheckLevel == 0 || job.Level - job.LastGearCheckLevel >= settings.GearCheckEveryLevels))
        {
            return new DohDolStep(DohDolStepKind.GearCheck, $"{name} {job.Level} 级：检查能从 NPC 买到的更好装备。");
        }

        var cosmic = settings.UseCosmic && job.CosmicAvailable && job.Level >= Math.Max(10, settings.CosmicFromLevel);
        if (cosmic)
            return new DohDolStep(DohDolStepKind.Cosmic, $"{name} {job.Level} 级：去宇宙探索接任务升到 {target} 级。");

        return JobNames.IsCrafter(job.ClassJobId)
            ? new DohDolStep(DohDolStepKind.FreeCraft, $"{name} {job.Level} 级：制作本职业当前等级的配方 {settings.CraftBatch} 次。")
            : new DohDolStep(DohDolStepKind.FreeGather, $"{name} {job.Level} 级：采集当前等级的素材 {settings.GatherBatch} 个。");
    }

    /// <summary>What is left at the target level and why, so "done" is never said about quests that were not done.</summary>
    private static string ReachedText(string name, int target, DohDolLevelingSettings settings, DohDolJobState job, IReadOnlyList<ClassQuest> quests)
    {
        var left = quests.Where(quest => !job.CompletedQuests.Contains(quest.QuestId)).ToList();
        if (left.Count == 0)
            return $"{name}已到目标 {target} 级，职业任务和交易职业任务都已经做完了。";
        static string Names(IReadOnlyCollection<ClassQuest> list)
            => string.Join("、", list.Take(3).Select(static quest => $"「{quest.Name}」")) + (list.Count > 3 ? $"等 {list.Count} 个" : string.Empty);
        var parts = new List<string>();
        var skipped = left.Where(quest => job.SkippedQuests.Contains(quest.QuestId)).ToList();
        if (skipped.Count > 0)
            parts.Add($"这次没做成 {Names(skipped)}");
        var later = left.Where(quest => quest.Level > job.Level).ToList();
        if (later.Count > 0)
            parts.Add($"{later.Count} 个要更高等级");
        var rest = left.Except(skipped).Except(later).ToList();
        if (rest.Count > 0)
        {
            parts.Add(settings.ClassQuestsAtTarget
                ? $"{Names(rest)} 的前置任务还没做完"
                : $"还有 {Names(rest)} 没做（设置里没开「到目标后做剩余职业任务」）");
        }

        return $"{name}已到目标 {target} 级；职业任务没有全部做完：{string.Join("；", parts)}。";
    }

    private static ClassQuest? DueQuest(
        ClassQuestBook book,
        DohDolLevelingSettings settings,
        DohDolJobState job,
        IReadOnlyList<ClassQuest> quests,
        bool reached)
    {
        // Previous quests outside the book (main scenario) must be done; the ones inside come in
        // chain order anyway.
        bool Open(ClassQuest quest) => quest.Level <= job.Level
            && !job.CompletedQuests.Contains(quest.QuestId)
            && !job.SkippedQuests.Contains(quest.QuestId)
            && quest.PreviousQuestIds.All(id => book.Contains(id) || job.CompletedQuests.Contains(id));

        // The game offers a quest only when all its previous quests are done (also those of other jobs' lines).
        if (reached && settings.ClassQuestsAtTarget)
        {
            return quests.Where(Open).Where(quest => quest.PreviousQuestIds.All(job.CompletedQuests.Contains))
                .OrderBy(static quest => quest.Level).ThenBy(static quest => quest.QuestId).FirstOrDefault();
        }

        if (settings.TradeQuests)
        {
            // Trade quests: the first open one of each chain whose previous quests are all done.
            var trade = quests.Where(static quest => quest.IsTrade).Where(Open)
                .Where(quest => quest.PreviousQuestIds.All(job.CompletedQuests.Contains))
                .OrderBy(static quest => quest.Level).ThenBy(static quest => quest.QuestId)
                .FirstOrDefault();
            if (trade is not null)
                return trade;
        }

        if (!settings.EarlyRequiredQuests)
            return null;
        foreach (var required in quests.Where(quest => job.EarlyRequiredQuests.Contains(quest.QuestId) && Open(quest))
                     .OrderBy(static quest => quest.Level))
        {
            // The first open quest of its chain; a skipped link blocks the rest of that chain.
            foreach (var link in book.ChainTo(required.QuestId))
            {
                if (job.CompletedQuests.Contains(link.QuestId))
                    continue;
                if (job.SkippedQuests.Contains(link.QuestId) || link.Level > job.Level)
                    break;
                return link;
            }
        }

        return null;
    }

    /// <summary>
    /// The level at which cosmic exploration pauses because a quest of the player's choice opens:
    /// the next early-required class quest or (with trade quests on) the next trade quest whose
    /// previous quests are done. <paramref name="stopAt"/> when none comes earlier.
    /// </summary>
    public static int NextStopLevel(ClassQuestBook book, DohDolLevelingSettings settings, DohDolJobState job, int stopAt)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(job);
        var opening = book.ForJob(job.ClassJobId).Where(quest => quest.Level > job.Level
            && !job.CompletedQuests.Contains(quest.QuestId) && !job.SkippedQuests.Contains(quest.QuestId)
            && (settings.EarlyRequiredQuests && job.EarlyRequiredQuests.Contains(quest.QuestId)
                || settings.TradeQuests && quest.IsTrade && quest.PreviousQuestIds.All(job.CompletedQuests.Contains)));
        return opening.Select(static quest => quest.Level).Append(stopAt).Min();
    }

    /// <summary>
    /// Crafts for the next free batch: the first at a level as configured, then more each time the
    /// level did not change (one purchase trip per batch), at most four times as many.
    /// </summary>
    public static int FreeCraftBatch(int configured, int repeatsAtThisLevel)
        => Math.Max(1, configured) * Math.Clamp(repeatsAtThisLevel + 1, 1, 4);

    /// <summary>
    /// How often a step may repeat at one level before it counts as stuck. A craft / gather batch
    /// that returned made its items, and high levels need many batches; anything else did nothing.
    /// </summary>
    public static int RepeatLimit(DohDolStepKind kind) => kind switch
    {
        DohDolStepKind.FreeCraft => 6,
        DohDolStepKind.FreeGather => 12,
        _ => 3,
    };

    /// <summary>Turn-in items still missing from the bag (HQ counts only HQ).</summary>
    public static IReadOnlyList<ClassQuestTurnIn> MissingTurnIns(ClassQuest quest, Func<uint, bool, int> bagCount)
    {
        ArgumentNullException.ThrowIfNull(quest);
        ArgumentNullException.ThrowIfNull(bagCount);
        return quest.TurnIns
            .Select(item => item with { Count = item.Count - bagCount(item.ItemId, item.Hq) })
            .Where(static item => item.Count > 0)
            .ToArray();
    }
}

/// <summary>Picks what to craft / gather during the free-leveling stage.</summary>
public static class FreeLevelingPicker
{
    public sealed record Candidate(uint ItemId, uint RecipeId, string Name, int Level, int CostScore, bool AllMaterialsBuyable);

    /// <summary>
    /// The best candidate at most <paramref name="jobLevel"/>: highest level first (more exp),
    /// within the top band of 5 levels the cheapest, preferring ones whose materials are all
    /// sold by NPCs (no market or gathering detour).
    /// </summary>
    public static Candidate? Pick(IEnumerable<Candidate> candidates, int jobLevel)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var usable = candidates.Where(candidate => candidate.Level <= jobLevel && candidate.Level > 0).ToArray();
        if (usable.Length == 0)
            return null;
        var top = usable.Max(static candidate => candidate.Level);
        return usable.Where(candidate => candidate.Level >= top - 4)
            .OrderByDescending(static candidate => candidate.AllMaterialsBuyable)
            .ThenByDescending(static candidate => candidate.Level)
            .ThenBy(static candidate => candidate.CostScore)
            .ThenBy(static candidate => candidate.ItemId)
            .First();
    }
}
