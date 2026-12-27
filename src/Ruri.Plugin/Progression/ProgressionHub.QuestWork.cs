using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud.Quests;
using Ruri.Core.Models;
using Ruri.Quests.Model;

namespace Ruri.ProgressionRuns;

/// <summary>Ruri's crafting and gathering for the quest engine.</summary>
internal sealed partial class ProgressionHub
{
    public QuestWorkEngines QuestWork() => new()
    {
        Craft = (itemId, count, hq, ct) => ReasonAsync(() => CraftForQuestAsync(itemId, count, hq, ct)),
        GatherItem = (item, job, ct) => ReasonAsync(() => GatherForQuestAsync(item, job, ct)),
        Fish = FishForQuestAsync,
        OpenShop = (npc, ct) => ReasonAsync(() => OpenShopForQuestAsync(npc, ct)),
    };

    private static async Task<string?> ReasonAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
            return null;
        }
        catch (ProgressionException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>The planner takes what the bag holds first (quest materials are often given by the NPC and not for sale).</summary>
    private async Task CraftForQuestAsync(uint itemId, int count, bool hq, CancellationToken cancellationToken)
    {
        using var asIs = Ruri.Core.Execution.CraftInPlace.BeginAsIs();
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var job = await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false);
        var recipe = RecipesByProduct(catalogs)[itemId].OrderByDescending(entry => entry.ClassJobId == job).FirstOrDefault();
        await CraftAsync(itemId, recipe?.RecipeId ?? 0, recipe?.ClassJobId ?? 0, count, hq, collectable: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task GatherForQuestAsync(QuestGatherItem missing, uint job, CancellationToken cancellationToken)
    {
        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        await GatherAsync(missing.ItemId, missing.ItemCount, missing.Collectability is > 0, missing.Collectability ?? 0, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task OpenShopForQuestAsync(uint npc, CancellationToken cancellationToken)
    {
        if (!await _game.InteractByNpcIdAsync(npc, cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("没能和商店 NPC 交谈。");
    }
}
