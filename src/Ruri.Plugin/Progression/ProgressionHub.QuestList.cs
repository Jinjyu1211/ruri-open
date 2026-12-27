using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;
using Ruri.Core.Progression;
using Ruri.Quests.Engine;

namespace Ruri.ProgressionRuns;

// What the quest engine needs from the hub when it runs on its own (任务 page, run list).
internal sealed partial class ProgressionHub
{
    /// <summary>The player's quest settings; jobs left open are the highest ones with a gear set.</summary>
    internal async Task<QuestEngineOptions> QuestOptionsAsync(PluginConfiguration settings, CancellationToken cancellationToken) => new()
    {
        CombatJob = settings.QuestCombatJob != 0
            ? settings.QuestCombatJob
            : await BestBattleJobAsync(cancellationToken).ConfigureAwait(false),
        CraftingJob = settings.QuestCraftingJob != 0
            ? settings.QuestCraftingJob
            : await BestJobAsync(JobNames.Crafters, cancellationToken).ConfigureAwait(false),
        GatheringJob = settings.QuestGatheringJob != 0
            ? settings.QuestGatheringJob
            : await BestJobAsync(JobNames.LandGatherers, cancellationToken).ConfigureAwait(false),
        NeverFly = settings.QuestNeverFly,
        SkipCutscenes = settings.QuestSkipCutscenes,
        GrandCompany = settings.QuestGrandCompany,
        SoloDutyPlugin = settings.QuestSoloDutyPlugin,
    };

    /// <summary>Leaves the crafting log, so that the engine can move.</summary>
    internal Task PrepareForQuestAsync(CancellationToken cancellationToken) => LeaveCraftingStanceAsync(cancellationToken);
}
