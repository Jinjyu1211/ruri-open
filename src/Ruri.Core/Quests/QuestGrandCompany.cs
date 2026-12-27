using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Quests;

/// <summary>
/// The main scenario lets the player join one of three grand companies by one of three quests; which
/// one a prerequisite chain takes is the player's setting (GrandCompany sheet rows).
/// </summary>
public static class QuestGrandCompany
{
    /// <summary>By GrandCompany row; 0 = not chosen.</summary>
    public static readonly IReadOnlyList<string> Names = ["没选（遇到时停下）", "黑涡团", "双蛇党", "恒辉队"];

    private static readonly uint[] JoinQuests = [0, 65536 + 681, 65536 + 680, 65536 + 682];

    public static bool IsJoinQuest(uint questId) => Array.IndexOf(JoinQuests, questId) > 0;

    /// <summary>The plan with the join quest of the chosen company, or with the reason why there is none.</summary>
    /// <param name="target">A join quest the player asked for by itself is taken as it is.</param>
    public static QuestChainPlan Choose(QuestChainPlan plan, byte company, uint target, Func<uint, QuestRequirement?> requirement)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(requirement);
        if (!plan.Quests.Any(quest => IsReplaced(quest, target)))
            return plan;
        if (company == 0 || company >= JoinQuests.Length)
            return plan with { Blocker = "前置里要加入大国防联军，先在下面的设置里选好加入哪一个" };
        if (requirement(JoinQuests[company]) is not { } chosen)
            return plan with { Blocker = "客户端里没有所选大国防联军的任务" };
        return plan with
        {
            Quests = plan.Quests
                .Select(quest => IsReplaced(quest, target) ? chosen : quest)
                .DistinctBy(static quest => quest.QuestId)
                .ToArray(),
        };
    }

    private static bool IsReplaced(QuestRequirement quest, uint target) => quest.QuestId != target && IsJoinQuest(quest.QuestId);
}
