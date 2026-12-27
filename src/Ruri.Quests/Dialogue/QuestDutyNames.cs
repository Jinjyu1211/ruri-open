namespace Ruri.Quests.Dialogue;

/// <summary>What a duty is called in messages. Most solo duties of quests have no name in the client.</summary>
public static class QuestDutyNames
{
    /// <summary>The duty's own name, else the quest's, else the place's.</summary>
    public static string Of(string? own, string? quest, string? place)
    {
        foreach (var name in new[] { own, quest, place })
        {
            if (!string.IsNullOrWhiteSpace(name))
                return name.Trim();
        }

        return "单人任务";
    }
}
