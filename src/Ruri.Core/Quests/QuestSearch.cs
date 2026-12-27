using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Ruri.Core.Quests;

public enum QuestPlayState
{
    /// <summary>Not read (not logged in, or the read failed).</summary>
    Unknown,
    Completed,
    Accepted,
    Available,
    Blocked,
}

/// <summary>Where a quest is for this character.</summary>
/// <param name="Reason">Why it cannot be accepted, or why it could not be read.</param>
/// <param name="Sequence">Only for accepted quests.</param>
public sealed record QuestCondition(QuestPlayState State, string? Reason = null, byte Sequence = 0)
{
    /// <param name="whyNot">Null when the game would give the quest now.</param>
    public static QuestCondition Of(bool accepted, byte sequence, bool completed, string? whyNot)
    {
        if (accepted)
            return new(QuestPlayState.Accepted, null, sequence);
        // A repeatable quest counts as completed while it can be taken again.
        if (whyNot is null)
            return new(QuestPlayState.Available);
        return completed ? new(QuestPlayState.Completed, whyNot) : new(QuestPlayState.Blocked, whyNot);
    }

    public string Label => State switch
    {
        QuestPlayState.Completed => "已完成",
        QuestPlayState.Accepted => "已接",
        QuestPlayState.Available => "可接",
        QuestPlayState.Blocked => "现在不能接",
        _ => "没读到",
    };
}

/// <summary>A quest ruri has a path for.</summary>
/// <param name="QuestId">Quest sheet row.</param>
/// <param name="Jobs">Who can accept it, as the client names it.</param>
/// <param name="Genre">Journal genre; empty when the client has none.</param>
public sealed record QuestListing(uint QuestId, string Name, int Level, string Jobs, string Genre)
{
    public const uint RowOffset = 65536;

    /// <summary>The id quest sites and plugins show.</summary>
    public uint ShortId => QuestId >= RowOffset ? QuestId - RowOffset : QuestId;
}

/// <summary>Finds quests by Chinese name or id. Immutable, so it may be used from any thread.</summary>
public sealed class QuestSearchIndex
{
    private readonly Dictionary<uint, QuestListing> _byId;
    private readonly (QuestListing Quest, string Name, string Text)[] _entries;

    public QuestSearchIndex(IEnumerable<QuestListing> quests)
    {
        ArgumentNullException.ThrowIfNull(quests);
        _byId = [];
        foreach (var quest in quests)
            _byId.TryAdd(quest.QuestId, quest);
        _entries = _byId.Values
            .OrderBy(static quest => quest.Level)
            .ThenBy(static quest => quest.QuestId)
            .Select(static quest => (quest, Fold(quest.Name), Fold($"{quest.Name}{quest.Genre}{quest.Jobs}")))
            .ToArray();
    }

    public int Count => _entries.Length;

    /// <param name="questId">Sheet row or short id.</param>
    public QuestListing? Get(uint questId)
        => _byId.GetValueOrDefault(questId < QuestListing.RowOffset ? questId + QuestListing.RowOffset : questId);

    /// <summary>
    /// Best match first: the id, the whole name, the start of the name, part of the name, then genre and
    /// class. Words split by spaces must all match.
    /// </summary>
    public IReadOnlyList<QuestListing> Search(string? query, int limit)
    {
        var words = (query ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Fold)
            .Where(static word => word.Length > 0)
            .ToArray();
        if (words.Length == 0 || limit <= 0)
            return [];
        var whole = string.Concat(words);
        var byId = uint.TryParse(whole, out var id) ? Get(id) : null;
        return _entries
            .Select(entry => (entry.Quest, Rank: ReferenceEquals(entry.Quest, byId) ? 0 : Rank(entry.Name, entry.Text, words, whole)))
            .Where(static entry => entry.Rank >= 0)
            .OrderBy(static entry => entry.Rank) // stable: level and id stay the order inside a rank
            .Take(limit)
            .Select(static entry => entry.Quest)
            .ToArray();
    }

    private static int Rank(string name, string text, string[] words, string whole)
    {
        if (name == whole)
            return 1;
        if (name.StartsWith(whole, StringComparison.Ordinal))
            return 2;
        if (words.All(word => name.Contains(word, StringComparison.Ordinal)))
            return 3;
        return words.All(word => text.Contains(word, StringComparison.Ordinal)) ? 4 : -1;
    }

    /// <summary>Full-width forms, case and spaces do not matter.</summary>
    private static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
        {
            if (!char.IsWhiteSpace(c))
                builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }
}
