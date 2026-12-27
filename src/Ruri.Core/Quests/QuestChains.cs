using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Quests;

/// <summary>A quest's requirements from the Quest sheet (PreviousQuest / PreviousQuestJoin).</summary>
public sealed record QuestRequirement(uint QuestId, string Name, IReadOnlyList<uint> Previous, bool AnyOf, int Level, bool Repeatable)
{
    /// <summary>DoH/DoL jobs the quest must be accepted with (empty = any job, or battle jobs only).</summary>
    public IReadOnlyList<uint> Jobs { get; init; } = [];

    /// <summary>Only battle jobs may accept it (no DoH/DoL job in its ClassJobCategory).</summary>
    public bool BattleOnly { get; init; }
}

/// <summary>The quests to run, oldest first, or why the chain cannot be run automatically.</summary>
public sealed record QuestChainPlan(IReadOnlyList<QuestRequirement> Quests, string? Blocker)
{
    public bool Ready => Blocker is null;
}

/// <summary>
/// Works out the unlock chain of a quest: every previous quest that is not done yet, depth first,
/// oldest first. PreviousQuestJoin 1 = all previous quests, 2 = any one of them (CN client 2026.11:
/// 503 quests with two or more previous quests use 1, 99 use 2). Repeatable quests are never run
/// as part of a chain (they belong to ruri's own flows, e.g. relic upgrade quests): an unfinished
/// one blocks the chain.
/// </summary>
public static class QuestChainPlanner
{
    public const int MaxChain = 80;

    public static QuestChainPlan Plan(
        uint target,
        Func<uint, QuestRequirement?> requirement,
        Func<uint, bool> completed,
        bool includeTarget = true,
        int maxChain = MaxChain)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        ArgumentNullException.ThrowIfNull(completed);
        var order = new List<QuestRequirement>();
        var visiting = new HashSet<uint>();
        var added = new HashSet<uint>();
        string? blocker = null;

        // Quests a branch would add (for choosing the shortest "any" branch).
        int Cost(uint id, HashSet<uint> seen)
        {
            if (completed(id) || !seen.Add(id) || requirement(id) is not { } q)
                return 0;
            if (q.Repeatable)
                return 1000;
            var prev = q.Previous.Where(static p => p != 0).ToList();
            if (prev.Count == 0)
                return 1;
            return 1 + (q.AnyOf
                ? prev.Min(p => Cost(p, new HashSet<uint>(seen)))
                : prev.Sum(p => Cost(p, seen)));
        }

        void Visit(uint id, bool isTarget)
        {
            if (blocker is not null || completed(id) || added.Contains(id))
                return;
            if (!visiting.Add(id))
            {
                blocker = $"任务 {id} 的前置任务成环";
                return;
            }

            var quest = requirement(id);
            if (quest is null)
            {
                blocker = $"客户端里没有任务 {id}";
                return;
            }

            if (quest.Repeatable && !isTarget)
            {
                blocker = $"要先完成一次「{quest.Name}」（可重复任务，由对应功能自己做）";
                return;
            }

            var previous = quest.Previous.Where(static p => p != 0).ToList();
            if (quest.AnyOf && previous.Count > 0)
            {
                if (!previous.Any(completed))
                    Visit(previous.OrderBy(p => Cost(p, [])).First(), false);
            }
            else
            {
                foreach (var p in previous)
                    Visit(p, false);
            }

            visiting.Remove(id);
            if (blocker is not null)
                return;
            if (isTarget && !includeTarget)
                return;
            order.Add(quest);
            added.Add(id);
            if (order.Count > maxChain)
                blocker = $"前置任务超过 {maxChain} 个（可能是主线还没做到），请先推进主线";
        }

        Visit(target, true);
        return new QuestChainPlan(order, blocker);
    }

    /// <summary>The next rank-up story quest of a society that is due at <paramref name="rank"/> (not done, rank reached).</summary>
    public static uint NextRankUp(IReadOnlyList<(uint QuestId, int RequiredRank)> rankUps, int rank, Func<uint, bool> completed)
        => rankUps.Where(r => !completed(r.QuestId) && r.RequiredRank <= rank)
            .OrderBy(static r => r.RequiredRank).ThenBy(static r => r.QuestId)
            .Select(static r => r.QuestId)
            .FirstOrDefault();
}
