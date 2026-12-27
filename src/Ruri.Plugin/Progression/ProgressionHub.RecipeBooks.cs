using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 秘籍 (master recipe books): recipes of a book the player has not read are not in the crafting log. Bought with
/// scrips and read only when the setting 自动换秘籍 is on (off by default); without it the reason is told before
/// anything is bought for the craft.
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Set by the plugin: whether a missing book may be bought with scrips.</summary>
    public Func<bool> AutoBuyRecipeBooks { get; set; } = static () => false;

    /// <summary>A master book: its row, its item (0 = unknown) and its name.</summary>
    internal sealed record RecipeBook(uint BookId, uint ItemId, string Name);

    /// <summary>The master book a recipe needs and the player has not read; null otherwise.</summary>
    private async Task<RecipeBook?> MissingRecipeBookAsync(uint recipeId, CancellationToken cancellationToken)
    {
        if (_data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>().GetRowOrDefault(recipeId) is not { SecretRecipeBook.RowId: not 0 } recipe
            || (await _game.ReadUnlockedSecretBooksAsync([recipe.SecretRecipeBook.RowId], cancellationToken).ConfigureAwait(false)).Count > 0)
            return null;
        var book = recipe.SecretRecipeBook.ValueNullable;
        return new RecipeBook(
            recipe.SecretRecipeBook.RowId, book?.Item.RowId ?? 0,
            book?.Name.ExtractText() is { Length: > 0 } name ? name : $"秘籍 {recipe.SecretRecipeBook.RowId}");
    }

    /// <summary>Where the book comes from, for previews.</summary>
    private async Task<string> DescribeRecipeBookAsync(RecipeBook book, CancellationToken cancellationToken)
    {
        if (book.ItemId != 0 && await _game.ReadItemCountAsync(book.ItemId, false, cancellationToken).ConfigureAwait(false) > 0)
            return $"配方在「{book.Name}」里，书在背包里，还没读{(AutoBuyRecipeBooks() ? "，会自动读" : string.Empty)}";
        return await RecipeBookOfferAsync(book).ConfigureAwait(false) is { } offer
            ? $"配方在「{book.Name}」里，还没读；要 {offer.UnitCost} {offer.CostName}（{(AutoBuyRecipeBooks() ? "会自动换、自动读" : "打开「自动换秘籍」才会换")}）"
            : $"配方在「{book.Name}」里，还没读；工票兑换里没有，要自己获得";
    }

    private async Task<ExchangeOffer?> RecipeBookOfferAsync(RecipeBook book)
        => book.ItemId == 0
            ? null
            : (await _catalogTask.ConfigureAwait(false)).Exchanges.Offers.Where(o => o.ItemId == book.ItemId).OrderBy(static o => o.UnitCost).FirstOrDefault();

    /// <summary>Null when the recipe can be crafted (after buying and reading its book if needed and allowed); otherwise why not.</summary>
    public async Task<string?> EnsureRecipeBookAsync(uint recipeId, CancellationToken cancellationToken)
    {
        if (await MissingRecipeBookAsync(recipeId, cancellationToken).ConfigureAwait(false) is not { } book)
            return null;
        if (!AutoBuyRecipeBooks() || book.ItemId == 0)
            return await DescribeRecipeBookAsync(book, cancellationToken).ConfigureAwait(false);
        if (await _game.ReadItemCountAsync(book.ItemId, false, cancellationToken).ConfigureAwait(false) <= 0)
        {
            if (await RecipeBookOfferAsync(book).ConfigureAwait(false) is not { } offer)
                return $"「{book.Name}」不在工票兑换里，要自己获得";
            await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
            var balance = Balance(offer.CostItemId);
            if (offer.UnitCost <= 0)
                return $"读不到「{book.Name}」的价格，没有换";
            if (balance < offer.UnitCost)
                return $"「{book.Name}」要 {offer.UnitCost} {offer.CostName}，现在只有 {balance}，没有换";
            Report($"换「{book.Name}」：花 {offer.UnitCost} {offer.CostName}（现有 {balance}）");
            await ExchangeAsync(offer, 1, cancellationToken).ConfigureAwait(false);
        }

        await _game.WaitFreeAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (!await _game.UseItemAsync(book.ItemId, cancellationToken).ConfigureAwait(false))
            return $"读「{book.Name}」失败";
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if ((await _game.ReadUnlockedSecretBooksAsync([book.BookId], cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                Report($"已读「{book.Name}」");
                return null;
            }
        }

        return $"用了「{book.Name}」但没有记为已读";
    }
}
