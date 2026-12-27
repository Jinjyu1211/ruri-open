using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Progression;
using Ruri.Fishing;
using Ruri.Quests.Model;

namespace Ruri.ProgressionRuns;

/// <summary>Ruri's fisher for the quest engine: at the place the step leads to. Pending Manual Validation.</summary>
internal sealed partial class ProgressionHub
{
    private const uint FirstKeyItem = 2_000_000;

    /// <summary>The step's own limit is shorter; this only ends a run nobody watches.</summary>
    private static readonly TimeSpan QuestFishingLimit = TimeSpan.FromMinutes(60);

    /// <summary>Null when the item is owned in full, otherwise why not.</summary>
    internal async Task<string?> FishForQuestAsync(QuestGatherItem item, CancellationToken cancellationToken)
    {
        if (Fishing is not { } fishing)
            return "钓鱼不可用";
        if (item.ItemId != 0 && await QuestFishCountAsync(item, cancellationToken).ConfigureAwait(false) >= item.ItemCount)
            return null;
        var place = await QuestPlaceAsync(fishing, cancellationToken).ConfigureAwait(false);
        var result = await fishing.FishInPlaceAsync(
            new InPlaceFishingRequest(ToFish(item), Math.Max(1, item.ItemCount))
            {
                IsEnough = item.ItemId == 0 || item.ItemCount <= 0
                    ? null
                    : async ct => await QuestFishCountAsync(item, ct).ConfigureAwait(false) >= item.ItemCount,
                GoBack = place is { } at ? ct => GoBackAsync(fishing, at.Territory, at.Position, ct) : null,
                Timeout = QuestFishingLimit,
            },
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result.Disposition == ExternalRunDisposition.Completed ? null : result.Detail ?? "钓鱼没有完成";
    }

    private InPlaceFish ToFish(QuestGatherItem item) => new(item.ItemId, item.ItemId switch
    {
        0 => "任务要的鱼",
        >= FirstKeyItem => _data.GetExcelSheet<Lumina.Excel.Sheets.EventItem>().GetRowOrDefault(item.ItemId)?.Name.ExtractText() is { Length: > 0 } name
            ? name
            : "任务道具",
        _ => ItemName(item.ItemId),
    })
    {
        BaitId = item.FishingOptions?.BaitId ?? 0,
        Bites = Bites(item.FishingOptions?.NormalHooks),
        MinimumCollectability = item.Collectability ?? 0,
    };

    private static IReadOnlyList<FishTug> Bites(QuestHookTypes? hooks)
    {
        if (hooks is null)
            return [];
        var bites = new List<FishTug>();
        if (hooks.Weak)
            bites.Add(FishTug.Weak);
        if (hooks.Strong)
            bites.Add(FishTug.Strong);
        if (hooks.Legendary)
            bites.Add(FishTug.Legendary);
        return bites;
    }

    private async Task<int> QuestFishCountAsync(QuestGatherItem item, CancellationToken cancellationToken)
    {
        if (item.Collectability is not { } collectability || collectability <= 0)
            return await _game.ReadItemCountAsync(item.ItemId, false, cancellationToken).ConfigureAwait(false);
        var low = await _game.ReadLowCollectablesAsync(item.ItemId, collectability, cancellationToken).ConfigureAwait(false);
        return await CollectableCountAsync(item.ItemId, cancellationToken).ConfigureAwait(false) - low.Sum(static stack => stack.Quantity);
    }

    private async Task<(uint Territory, Vector3 Position)?> QuestPlaceAsync(FishingAutomationService fishing, CancellationToken cancellationToken)
    {
        var (position, _) = await _game.ReadStandingAsync(cancellationToken).ConfigureAwait(false);
        return position is { } at && fishing.CurrentTerritory is > 0 and var territory ? (territory, at) : null;
    }

    /// <summary>Back to the water after buying bait.</summary>
    private async Task<string?> GoBackAsync(FishingAutomationService fishing, uint territory, Vector3 position, CancellationToken cancellationToken)
    {
        if (fishing.CurrentTerritory != territory)
        {
            Report("回钓点");
            // Standing in the shop's window or menu refuses the teleport for a moment.
            await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            var aetheryte = _data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
                .FirstOrDefault(row => row.IsAetheryte && row.Territory.RowId == territory);
            var there = aetheryte.RowId != 0 && _navigator() is { } navigator
                ? await navigator.TeleportToAetheryte(
                    aetheryte.RowId, aetheryte.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty, territory, cancellationToken).ConfigureAwait(false) == true
                : EnterTerritory is { } enter && await enter(territory, cancellationToken).ConfigureAwait(false);
            if (!there)
                return "没能传送回去";
            await _game.WaitIdleAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }

        return await fishing.GoToAsync(position, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Debug: fishes at the present place (/ruri p qfish item count [bait] [collectability]).</summary>
    public async Task<string> TestQuestFishingAsync(uint itemId, int count, uint bait, int collectability, CancellationToken cancellationToken)
    {
        await SwitchJobAsync(JobNames.Fisher, cancellationToken).ConfigureAwait(false);
        var why = await FishForQuestAsync(
            new QuestGatherItem
            {
                ItemId = itemId,
                ItemCount = count,
                Collectability = collectability > 0 ? collectability : null,
                FishingOptions = bait == 0 ? null : new QuestFishingOptions(bait, null, null),
            },
            cancellationToken).ConfigureAwait(false);
        return why ?? "钓够了";
    }
}
