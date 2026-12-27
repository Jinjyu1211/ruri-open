using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Quests;

/// <summary>Crafting / gathering allied society (BeastTribe row) with its daily quests.</summary>
public sealed record AlliedSociety(
    uint TribeId,
    string Name,
    AlliedSocietyType Type,
    uint CurrencyItemId,
    string CurrencyName,
    int MaxRank,
    uint UnlockQuestId,
    IReadOnlyList<RepeatableQuest> Dailies,
    IReadOnlyList<uint> RankUpQuestIds,
    int DisplayOrder);

public enum AlliedSocietyType
{
    Crafting,
    Gathering,
    Mixed,
}

/// <summary>A tribe's state on the character (QuestManager.BeastReputation + today's accepted dailies).</summary>
public sealed record AlliedSocietyState(
    uint TribeId,
    bool Unlocked,
    int Rank,
    int Reputation,
    int ReputationToNextRank,
    int AcceptedToday,
    IReadOnlyList<uint> OpenQuestIds);

/// <summary>How many of today's dailies to spend on a tribe.</summary>
public sealed record AlliedSocietyVisit(AlliedSociety Society, int Quests, IReadOnlyList<uint> OpenQuestIds);

/// <summary>
/// Rules for the crafting / gathering allied societies:
/// 12 dailies a day shared by every society, at most 3 per society, reset 15:00 UTC.
/// </summary>
public static class AlliedSocietyRules
{
    public const int DailyAllowance = 12;
    public const int PerSociety = 3;

    private const uint Fisher = 18;

    /// <summary>The nine DoH/DoL societies (BeastTribe rows); battle societies are not run.</summary>
    public static readonly IReadOnlyList<uint> SupportedTribes = [5, 8, 11, 13, 14, 16, 17, 19, 20];

    /// <summary>Rank ids: 1 中立 … 8 血誓 (BeastReputationRank).</summary>
    public static string RankName(int rank) => rank switch
    {
        1 => "中立",
        2 => "承认",
        3 => "友好",
        4 => "信赖",
        5 => "尊敬",
        6 => "名誉",
        7 => "誓约",
        8 => "血誓",
        _ => "未解锁",
    };

    /// <summary>The next daily reset (15:00 UTC) after <paramref name="now"/>.</summary>
    public static DateTimeOffset NextReset(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        var today = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 15, 0, 0, TimeSpan.Zero);
        return utc < today ? today : today.AddDays(1);
    }

    /// <summary>True when the reputation is capped until the rank-up story quest is done.</summary>
    public static bool IsCapped(AlliedSocietyState state, int maxRank)
        => state.Rank < maxRank && state.ReputationToNextRank > 0 && state.Reputation >= state.ReputationToNextRank;

    /// <summary>
    /// Who gets today's dailies. Open (accepted, unfinished) quests come first and do not cost
    /// allowance again. Then: the owner's priority list, societies still gaining reputation, the
    /// lowest rank first; maxed / capped societies last (they only give currency).
    /// </summary>
    /// <param name="offered">
    /// Dailies ruri can do that each society offers now. A society can have new ones after its three (it went up a rank,
    /// or has several NPCs): they get what the others leave of the allowance. Null = three a day each.
    /// </param>
    public static IReadOnlyList<AlliedSocietyVisit> Plan(
        int allowanceLeft,
        IReadOnlyList<AlliedSociety> societies,
        IReadOnlyDictionary<uint, AlliedSocietyState> states,
        IReadOnlyList<uint>? priority = null,
        ISet<uint>? excluded = null,
        Func<AlliedSociety, bool>? runnable = null,
        IReadOnlyDictionary<uint, int>? offered = null)
    {
        ArgumentNullException.ThrowIfNull(societies);
        ArgumentNullException.ThrowIfNull(states);
        var left = Math.Clamp(allowanceLeft, 0, DailyAllowance);
        priority ??= [];
        var visits = new List<AlliedSocietyVisit>();
        var ordered = societies
            .Where(s => states.TryGetValue(s.TribeId, out var st) && st.Unlocked)
            .Where(s => excluded is null || !excluded.Contains(s.TribeId))
            .Where(s => runnable is null || runnable(s))
            .OrderBy(s => priority.Contains(s.TribeId) ? priority.ToList().IndexOf(s.TribeId) : int.MaxValue)
            .ThenBy(s => Gaining(s, states[s.TribeId]) ? 0 : 1)
            .ThenBy(s => states[s.TribeId].Rank)
            .ThenBy(s => s.DisplayOrder)
            .ToList();
        foreach (var society in ordered)
        {
            var state = states[society.TribeId];
            var open = state.OpenQuestIds;
            var fresh = Math.Min(
                offered is null ? Math.Max(0, PerSociety - state.AcceptedToday) : Math.Min(PerSociety, offered.GetValueOrDefault(society.TribeId)), left);
            if (open.Count == 0 && fresh <= 0)
                continue;
            visits.Add(new AlliedSocietyVisit(society, open.Count + fresh, open));
            left -= fresh;
        }

        for (var i = 0; i < visits.Count && offered is not null; i++)
        {
            var visit = visits[i];
            var more = Math.Min(left, offered.GetValueOrDefault(visit.Society.TribeId) - (visit.Quests - visit.OpenQuestIds.Count));
            visits[i] = visit with { Quests = visit.Quests + Math.Max(0, more) };
            left -= Math.Max(0, more);
        }

        return visits;
    }

    private static bool Gaining(AlliedSociety society, AlliedSocietyState state)
        => state.Rank < society.MaxRank && !IsCapped(state, society.MaxRank);

    /// <summary>
    /// True when ruri can run the quest by itself: crafting quests (also the crafter variant of
    /// Namazu quests) and mining / botany quests with quest-only nodes; steps with NPCs or objects
    /// follow the quest's ToDo targets. Quests with enemies are skipped, fishing variants are only run when the quest
    /// engine knows where to fish.
    /// </summary>
    /// <param name="engineFishes">The quest engine has a path with fishing for the quest.</param>
    public static bool CanRun(RepeatableQuest quest, bool engineFishes = false)
        => !quest.HasCombat && quest.Issuer is { HasPosition: true } && JobsFor(quest, engineFishes).Count > 0;

    /// <summary>
    /// Jobs ruri would do the quest as: crafters with a recipe, miner / botanist with quest nodes, or last the fisher
    /// where the quest engine fishes (fishing is the slowest of the three).
    /// </summary>
    public static IReadOnlyList<uint> JobsFor(RepeatableQuest quest, bool engineFishes = false)
    {
        ArgumentNullException.ThrowIfNull(quest);
        if (quest.Kind is QuestWorkKind.Craft or QuestWorkKind.Mixed && quest.CraftJobs() is { Count: > 0 } crafters)
            return crafters;
        var jobs = new List<uint>();
        if (quest.Kind is QuestWorkKind.Gather or QuestWorkKind.Mixed)
        {
            jobs.AddRange(new uint[] { 16, 17 }
                .Where(job => quest.AllowsJob(job) && quest.GatherItemByJob.ContainsKey(job)
                              && quest.GatherPointsByJob.TryGetValue(job, out var points) && points.Count > 0));
        }

        if (engineFishes && quest.Kind is QuestWorkKind.Gather or QuestWorkKind.Mixed or QuestWorkKind.Fish && quest.AllowsJob(Fisher))
            jobs.Add(Fisher);
        return jobs;
    }
}
