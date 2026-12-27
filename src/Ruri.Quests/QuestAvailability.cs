using System;
using Ruri.Quests.Model;

namespace Ruri.Quests;

/// <summary>Whether a quest path can be used on this client.</summary>
/// <param name="Reason">Why not, for the user; null when available.</param>
public sealed record QuestAvailability(bool Available, string? Reason)
{
    private static readonly QuestAvailability Yes = new(true, null);

    public static QuestAvailability No(string reason) => new(false, reason);

    /// <summary>
    /// Checks that the client has the quest. Elements that are not Quest rows cannot be checked
    /// here and are reported as unavailable.
    /// </summary>
    /// <param name="questRowExists">Takes a Quest sheet row id (65536 + short id).</param>
    public static QuestAvailability Check(QuestElementId id, Func<uint, bool> questRowExists)
    {
        if (id.QuestRowId is not { } row)
            return No($"{id} 不是任务表里的任务，没法核对国服有没有");
        return questRowExists(row) ? Yes : No("当前客户端没有这个任务");
    }

    /// <summary>Also rejects paths the data marks as disabled.</summary>
    public static QuestAvailability Check(QuestPath path, Func<uint, bool> questRowExists) =>
        path.Disabled ? No("路径数据标记为停用") : Check(path.Id, questRowExists);
}
