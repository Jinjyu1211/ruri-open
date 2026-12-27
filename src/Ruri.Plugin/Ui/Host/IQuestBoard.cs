using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Quests;

namespace Ruri.Ui.Host;

/// <summary>Where the quest being run is.</summary>
/// <param name="Step">1-based.</param>
/// <param name="Work">What the step does, plain Chinese.</param>
internal sealed record QuestProgressView(string Name, int Sequence, int Step, int StepCount, string Work);

/// <summary>The quest engine for pages and other modules: search, state, run list. Nothing here blocks.</summary>
internal interface IQuestBoard
{
    /// <summary>Quests ruri has a path for; null while they are read (the first call starts that).</summary>
    QuestSearchIndex? Index { get; }

    /// <summary>Why <see cref="Index"/> stays null.</summary>
    string? IndexError { get; }

    QuestRunList RunList { get; }

    /// <summary>Null while no quest is run by the engine, also one started by another module.</summary>
    QuestProgressView? Progress { get; }

    /// <summary>Last message of the run; empty before the first one.</summary>
    string LastMessage { get; }

    Task<IReadOnlyDictionary<uint, QuestCondition>> ReadConditionsAsync(IReadOnlyList<uint> quests, CancellationToken cancellationToken);

    /// <summary>Accepted quests that ruri has a path for, with the sequence they are at.</summary>
    Task<IReadOnlyList<(QuestListing Quest, byte Sequence)>> ReadJournalAsync(CancellationToken cancellationToken);

    /// <summary>The quest with everything that has to be done before it, oldest first.</summary>
    Task<QuestChainPlan> PlanChainAsync(uint quest, CancellationToken cancellationToken);

    /// <summary>Runs the list, or one quest of it. Belongs inside a plugin operation.</summary>
    Task<string> RunAsync(CancellationToken cancellationToken, uint? only = null);
}
