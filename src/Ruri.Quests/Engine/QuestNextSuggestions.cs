using System.Collections.Generic;
using System.Threading;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Interactions;

namespace Ruri.Quests.Engine;

/// <summary>Keeps the next quest a hand-in names until the runner puts it into its result.</summary>
public sealed class QuestNextSuggestions : IQuestNextSink
{
    private readonly Lock _sync = new();
    private readonly Dictionary<QuestElementId, QuestElementId> _next = [];

    public void SetNext(QuestElementId current, QuestElementId next)
    {
        lock (_sync)
            _next[current] = next;
    }

    /// <summary>The quest named by <paramref name="current"/>, removed; null = none.</summary>
    public QuestElementId? Take(QuestElementId current)
    {
        lock (_sync)
            return _next.Remove(current, out var next) ? next : null;
    }
}
