using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 传承录 and 秘籍 in one list: reads which ones are not read yet, buys the chosen ones with
/// scrips (earning the scrips by the collectable route first when they are short) and reads them.
/// </summary>
internal sealed partial class ProgressionHub
{
    public sealed record BookRunRequest(IReadOnlyCollection<string> Keys, bool EarnScrips, uint CrafterJob, uint GathererJob, uint AppraiserTerritory);

    private IReadOnlyList<(BookKind Kind, uint UnlockId, uint ItemId, string Name, uint JobId)>? _bookCatalog;

    private IReadOnlyList<(BookKind Kind, uint UnlockId, uint ItemId, string Name, uint JobId)> BookCatalog()
    {
        if (_bookCatalog is not null)
            return _bookCatalog;
        var list = new List<(BookKind, uint, uint, string, uint)>();
        var seen = new HashSet<uint>();
        foreach (var category in _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringSubCategory>())
        {
            var item = category.Item.RowId;
            var tome = category.Item.ValueNullable?.ItemAction.ValueNullable?.Data[0] ?? 0;
            if (item == 0 || tome == 0 || !seen.Add(item))
                continue;
            list.Add((BookKind.Folklore, (uint)tome, item, ItemName(item), category.ClassJob.RowId));
        }

        var bookJobs = new Dictionary<uint, uint>();
        foreach (var recipe in _data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>())
        {
            if (recipe.SecretRecipeBook.RowId != 0)
                bookJobs.TryAdd(recipe.SecretRecipeBook.RowId, recipe.CraftType.RowId + 8);
        }

        foreach (var book in _data.GetExcelSheet<Lumina.Excel.Sheets.SecretRecipeBook>())
        {
            var item = book.Item.RowId;
            if (item == 0 || !bookJobs.TryGetValue(book.RowId, out var job))
                continue;
            var name = book.Name.ExtractText();
            list.Add((BookKind.MasterRecipe, book.RowId, item, name.Length > 0 ? name : ItemName(item), job));
        }

        return _bookCatalog = list;
    }

    /// <summary>Every 传承录 and 秘籍 with what the game says about it now.</summary>
    public async Task<IReadOnlyList<BookEntry>> ReadBooksAsync(CancellationToken cancellationToken)
    {
        var catalog = BookCatalog();
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var unlockedBooks = await _game.ReadUnlockedSecretBooksAsync(
            catalog.Where(static b => b.Kind == BookKind.MasterRecipe).Select(static b => b.UnlockId), cancellationToken).ConfigureAwait(false);
        var result = new List<BookEntry>(catalog.Count);
        foreach (var (kind, unlock, item, name, job) in catalog)
        {
            var read = kind == BookKind.MasterRecipe
                ? unlockedBooks.Contains(unlock)
                : await _game.IsFolkloreUnlockedAsync(unlock, cancellationToken).ConfigureAwait(false);
            var inBag = !read && await BagCountAsync(item, cancellationToken).ConfigureAwait(false) > 0;
            var offer = catalogs.Exchanges.Offers.Where(o => o.ItemId == item).OrderBy(static o => o.UnitCost).FirstOrDefault();
            result.Add(new BookEntry(
                $"{(kind == BookKind.Folklore ? 'F' : 'M')}{item}", kind, unlock, item, name, job, read, inBag,
                offer?.CostItemId ?? 0, offer?.CostName ?? string.Empty, offer?.UnitCost ?? 0));
        }

        return result;
    }

    /// <summary>Earns what is short, buys and reads the chosen books. Returns what was done.</summary>
    public async Task<string> RunBooksAsync(BookRunRequest request, CancellationToken cancellationToken)
    {
        var books = (await ReadBooksAsync(cancellationToken).ConfigureAwait(false)).Where(b => request.Keys.Contains(b.Key)).ToList();
        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        var plan = BookShelf.Plan(books, Balance);
        if (plan.Books.Count == 0)
            return plan.NotSold.Count > 0 ? $"选中的书都不在工票兑换里：{string.Join("、", plan.NotSold.Select(static b => b.Name))}" : "选中的书都读过了。";
        var notes = new List<string>();
        if (plan.NotSold.Count > 0)
            notes.Add($"兑换里没有，跳过：{string.Join("、", plan.NotSold.Select(static b => b.Name))}");

        foreach (var (costItem, costName, needed, have) in plan.Short.ToList())
        {
            var job = BookShelf.EarningJob(costItem, request.CrafterJob, request.GathererJob);
            if (!request.EarnScrips || job == 0)
            {
                notes.Add($"{costName}差 {needed - have}（要 {needed}，有 {have}）{(job == 0 ? "，这种票不会自动刷" : "，没有开自动刷票")}");
                continue;
            }

            Report($"{costName}差 {needed - have}：先用{JobNames.Name(job)}刷收藏品");
            try
            {
                notes.Add(await RunCollectableRouteAsync(
                    new CollectableRouteRequest(job, costItem, BookShelf.ScripTarget(needed, have), request.AppraiserTerritory, 0), cancellationToken).ConfigureAwait(false));
            }
            catch (ProgressionException ex)
            {
                notes.Add($"刷{costName}停下：{ex.Message}");
            }
        }

        var catalogs = await _catalogTask.ConfigureAwait(false);
        var read = new List<string>();
        foreach (var book in plan.Books)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await BagCountAsync(book.ItemId, cancellationToken).ConfigureAwait(false) <= 0)
            {
                await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
                if (Balance(book.CostItemId) < book.Cost)
                {
                    notes.Add($"{book.Name}：{book.CostName}不够（要 {book.Cost}，有 {Balance(book.CostItemId)}）");
                    continue;
                }

                var offer = catalogs.Exchanges.Offers.Where(o => o.ItemId == book.ItemId).OrderBy(static o => o.UnitCost).First();
                Report($"换「{book.Name}」：{book.Cost} {book.CostName}");
                try
                {
                    await ExchangeAsync(offer, 1, cancellationToken).ConfigureAwait(false);
                }
                catch (ProgressionException ex)
                {
                    notes.Add($"{book.Name}：兑换失败，{ex.Message}");
                    continue;
                }
            }

            if (await ReadBookAsync(book, cancellationToken).ConfigureAwait(false) is { } problem)
                notes.Add($"{book.Name}：{problem}");
            else
                read.Add(book.Name);
        }

        var summary = $"读了 {read.Count} 本{(read.Count > 0 ? $"（{string.Join("、", read)}）" : string.Empty)}" + (notes.Count > 0 ? "；" + string.Join("；", notes) : string.Empty);
        Report(summary);
        return summary;
    }

    private async Task<string?> ReadBookAsync(BookEntry book, CancellationToken cancellationToken)
    {
        await _game.WaitFreeAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (!await _game.UseItemAsync(book.ItemId, cancellationToken).ConfigureAwait(false))
            return "读的时候游戏拒绝了";
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            var done = book.Kind == BookKind.MasterRecipe
                ? (await _game.ReadUnlockedSecretBooksAsync([book.UnlockId], cancellationToken).ConfigureAwait(false)).Count > 0
                : await _game.IsFolkloreUnlockedAsync(book.UnlockId, cancellationToken).ConfigureAwait(false);
            if (done)
                return null;
        }

        return "用了但没有记为已读";
    }
}
