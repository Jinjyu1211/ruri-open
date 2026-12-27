using System;
using System.Linq;
using System.Text;

namespace Ruri.Quests.Logic;

/// <summary>Texts sent to the chat by quest steps.</summary>
public static class QuestChatText
{
    // Limit of one chat line in the game.
    private const int MaximumBytes = 500;

    /// <summary>One plain line, or null when it must not be sent (empty, too long, or a command).</summary>
    public static string? Clean(string? message)
    {
        if (message is null)
            return null;
        var builder = new StringBuilder(message.Length);
        foreach (var character in message)
        {
            // Private use characters are icons of the client's text.
            if (char.IsWhiteSpace(character))
                builder.Append(' ');
            else if (!char.IsControl(character) && character is < '' or > '')
                builder.Append(character);
        }

        var text = builder.ToString().Trim();
        return text.Length == 0 || text[0] == '/' || Encoding.UTF8.GetByteCount(text) > MaximumBytes ? null : text;
    }
}

/// <summary>Yes/no questions of the game that are answered outside a quest step.</summary>
public static class QuestPrompts
{
    /// <summary>The question shown when dead (Addon 111 of the CN client).</summary>
    public static bool IsReturnToHomePoint(string? prompt)
    {
        if (string.IsNullOrEmpty(prompt))
            return false;
        var text = string.Concat(prompt.Where(static character => !char.IsWhiteSpace(character)));
        return text.Contains("陷入无法战斗状态", StringComparison.Ordinal) && text.Contains("要传送到返回点吗", StringComparison.Ordinal);
    }
}
