using System.Collections.Generic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Dialogue;

/// <summary>Takes the point menu choices of a step one after the other; each opening of the menu uses one.</summary>
public sealed class PointMenuProgress
{
    private (QuestElementId Quest, int Sequence, int StepIndex)? _step;
    private int _next;
    private long? _usedBy;

    /// <summary>Choice for this opening of the menu, or null when the step has none left.</summary>
    public int? Choice(QuestDialogueContext context, long opening)
    {
        if (_step != context.Key)
        {
            _step = context.Key;
            _next = 0;
            _usedBy = null;
        }

        IReadOnlyList<int> choices = context.Step?.PointMenuChoices ?? [];
        // A new opening means the last choice was taken.
        if (_usedBy is { } used && used != opening)
        {
            _next++;
            _usedBy = null;
        }

        return _next < choices.Count ? choices[_next] : null;
    }

    /// <summary>The choice was sent to this opening.</summary>
    public void Sent(long opening) => _usedBy = opening;
}
