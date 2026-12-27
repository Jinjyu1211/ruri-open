using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 传承录 (folklore tomes): legendary fish and nodes need their tome read first. Before fishing or
/// gathering such an item the tome is bought with scrips (when not in the bag) and read
/// (the fishing requirements showed the tome as unmet). Only for items no ordinary
/// node gives (<see cref="FolkloreRules"/>), and never down to fewer scrips than the tome costs.
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Set by the plugin: whether a missing tome may be bought with scrips (setting 自动买传承录, on by default).</summary>
    public Func<bool> AutoBuyFolklore { get; set; } = static () => true;

    /// <summary>The tome an item needs (book item id, tome id, name), or null when it needs none.</summary>
    internal (uint BookItemId, uint TomeId, string Name)? FolkloreFor(uint itemId)
    {
        var fishCategory = 0u;
        foreach (var fish in _data.GetExcelSheet<Lumina.Excel.Sheets.FishParameter>())
        {
            if (fish.Item.RowId == itemId && fish.GatheringSubCategory.RowId != 0)
            {
                fishCategory = fish.GatheringSubCategory.RowId;
                break;
            }
        }

        var nodeCategories = new List<uint>();
        if (fishCategory == 0)
        {
            var gatheringItems = _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringItem>()
                .Where(row => row.Item.RowId == itemId).Select(static row => row.RowId).ToHashSet();
            if (gatheringItems.Count > 0)
            {
                foreach (var point in _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringPoint>())
                {
                    if (point.GatheringPointBase.ValueNullable is { } pointBase
                        && pointBase.Item.Any(reference => gatheringItems.Contains(reference.RowId)))
                        nodeCategories.Add(point.GatheringSubCategory.ValueNullable is { } pointCategory && pointCategory.Item.RowId != 0 ? pointCategory.RowId : 0u);
                }
            }
        }

        var required = FolkloreRules.RequiredCategory(fishCategory, nodeCategories);
        var category = required == 0 ? null : _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringSubCategory>().GetRowOrDefault(required);
        if (category is not { } sub || sub.Item.RowId == 0)
            return null;
        // The unlock is kept under the number the book itself carries (the game's own "already
        // learned" answer, 2026-11-23). GatheringSubCategory.Division groups the three jobs' books
        // of one region and is 0 for older fishing books, so it always read as "not read".
        var tomeId = sub.Item.ValueNullable?.ItemAction.ValueNullable?.Data[0] ?? 0;
        return tomeId == 0 ? null : (sub.Item.RowId, tomeId, ItemName(sub.Item.RowId));
    }

    /// <summary>
    /// Null when the item needs no tome or the tome is read (after buying and reading it if
    /// needed); otherwise why it could not be done.
    /// </summary>
    public async Task<string?> EnsureFolkloreAsync(uint itemId, CancellationToken cancellationToken)
    {
        if (FolkloreFor(itemId) is not { } tome)
            return null;
        if (await _game.IsFolkloreUnlockedAsync(tome.TomeId, cancellationToken).ConfigureAwait(false))
            return null;
        Report($"{ItemName(itemId)} 需要 {tome.Name}：还没读过，先准备");
        if (await _game.ReadItemCountAsync(tome.BookItemId, false, cancellationToken).ConfigureAwait(false) <= 0)
        {
            var catalogs = await _catalogTask.ConfigureAwait(false);
            var offer = catalogs.Exchanges.Offers.Where(o => o.ItemId == tome.BookItemId)
                .OrderBy(static o => o.UnitCost).FirstOrDefault();
            if (offer is null)
                return $"{tome.Name} 不在工票兑换里，请先手动获得。";
            await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
            var balance = Balance(offer.CostItemId);
            if (FolkloreRules.BuyProblem(AutoBuyFolklore(), balance, offer.UnitCost, tome.Name, offer.CostName) is { } problem)
            {
                Report(problem);
                return problem;
            }

            var note = FolkloreRules.PurchaseNote(ItemName(itemId), tome.Name, offer.UnitCost, offer.CostName, balance);
            _log.Information($"[Folklore] {note}");
            Report(note);
            try
            {
                await ExchangeAsync(offer, 1, cancellationToken).ConfigureAwait(false);
            }
            catch (ProgressionException ex)
            {
                return $"兑换 {tome.Name} 失败：{ex.Message}";
            }
        }

        if (!await _game.UseItemAsync(tome.BookItemId, cancellationToken).ConfigureAwait(false))
            return $"读 {tome.Name} 失败。";
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (await _game.IsFolkloreUnlockedAsync(tome.TomeId, cancellationToken).ConfigureAwait(false))
            {
                Report($"已读 {tome.Name}");
                return null;
            }
        }

        return $"用了 {tome.Name} 但没有记为已读。";
    }
}
