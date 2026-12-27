using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud.Quests;
using Ruri.Quests.Dialogue;

namespace Ruri.Adapters.Dalamud;

/// <summary>The exchange windows of NPC shops (ShopExchangeItem / ShopExchangeCurrency), for exchanges outside quests.</summary>
public sealed class SpecialShopDriver(IFramework framework, IGameGui gameGui, ICondition condition, IDataManager data)
{
    private static readonly string[] Addons = [QuestWindowDriver.ItemExchangeAddon, QuestWindowDriver.CurrencyExchangeAddon];

    private readonly QuestWindowDriver _windows = new(gameGui, condition, data);

    /// <summary>The open exchange window, or null.</summary>
    public Task<string?> OpenWindowAsync(CancellationToken cancellationToken)
        => framework.Run(() => Addons.FirstOrDefault(name => _windows.IsReady(name)), cancellationToken);

    /// <summary>Row and unit costs of an item in the open window; null when it is not sold there.</summary>
    public Task<(QuestExchangeRow Row, IReadOnlyList<QuestExchangeCost> Costs)?> FindAsync(string addon, uint itemId, CancellationToken cancellationToken)
        => framework.Run(() => _windows.FindInExchange(addon, itemId), cancellationToken);

    /// <summary>Where the window holds the item, for the log.</summary>
    public Task<string> DescribeAsync(string addon, uint itemId, CancellationToken cancellationToken)
        => framework.Run(() => _windows.DescribeExchange(addon, itemId), cancellationToken);

    public Task<bool> OrderAsync(string addon, QuestExchangeRow row, int count, CancellationToken cancellationToken)
        => framework.Run(() => _windows.Exchange(addon, row, count), cancellationToken);

    public Task<bool> ConfirmAsync(CancellationToken cancellationToken)
        => framework.Run(() => _windows.IsReady(QuestWindowDriver.ExchangeDialogAddon) && _windows.ConfirmExchange(), cancellationToken);

    public Task<bool> IsAskingForAmountAsync(CancellationToken cancellationToken)
        => framework.Run(() => _windows.IsReady(QuestWindowDriver.AmountDialogAddon), cancellationToken);

    public Task<bool> CloseAsync(string addon, CancellationToken cancellationToken)
        => framework.Run(() => _windows.CloseExchange(addon), cancellationToken);

    public Task<int> RoomForAsync(uint itemId, CancellationToken cancellationToken)
        => framework.Run(() => _windows.RoomFor(itemId), cancellationToken);
}
