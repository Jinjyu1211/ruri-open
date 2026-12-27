using System;
using System.Linq;

namespace Ruri.Core.Quests;

/// <summary>Yes/no questions that may come up in the middle of a quest talk but are not the quest's.</summary>
public static class QuestYesNo
{
    /// <summary>
    /// What another player asks (party, duel, trade, teleport), what costs something that does not come back
    /// (throwing away, giving up, handing over melded items), and leaving or returning.
    /// </summary>
    private static readonly string[] Refused =
        ["魔晶石", "的小队", "加入小队", "小队邀请", "决斗", "交易申请", "放弃", "舍弃", "丢弃", "退出", "返回点", "分解"];

    /// <summary>True when "yes" may be pressed; an empty question is never confirmed.</summary>
    public static bool MayConfirm(string? question)
        => !string.IsNullOrWhiteSpace(question)
           && !Refused.Any(word => question.Contains(word, StringComparison.Ordinal));
}
