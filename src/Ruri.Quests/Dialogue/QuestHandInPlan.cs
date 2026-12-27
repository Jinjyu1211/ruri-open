using System.Collections.Generic;
using Ruri.Core.Dailies;

namespace Ruri.Quests.Dialogue;

/// <summary>
/// How the slots of the hand-in window are filled. The game only offers what fits a slot, so the
/// plan is about quality: normal quality first, high quality only when needed or when nothing
/// else is offered and it is allowed; melded pieces never.
/// </summary>
public static class QuestHandInPlan
{
    /// <summary>Choices to try for a slot, in order.</summary>
    public static IReadOnlyList<HandInChoice> Attempts(bool needsHighQuality, bool allowHighQuality)
    {
        if (needsHighQuality)
            return [new HandInChoice(HandInQuality.PreferHq)];
        return allowHighQuality
            ? [new HandInChoice(HandInQuality.Nq), new HandInChoice(HandInQuality.PreferHq)]
            : [new HandInChoice(HandInQuality.Nq)];
    }

    /// <summary>Whether taking <paramref name="choice"/> may have put a high quality item into the window.</summary>
    public static bool MayBeHighQuality(HandInChoice choice) => choice.Quality != HandInQuality.Nq;
}
