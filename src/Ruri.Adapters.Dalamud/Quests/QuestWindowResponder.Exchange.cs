using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Dialogue;
using Ruri.Quests.Model;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Exchanges, deliveries and the chocobo's name. Whatever does not match the step is left to the player, with the reason.</summary>
public sealed partial class QuestWindowResponder
{
    private static readonly TimeSpan OrderTime = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan TabTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NamingTime = TimeSpan.FromSeconds(10);
    private static readonly string[] Exchanges = [QuestWindowDriver.ItemExchangeAddon, QuestWindowDriver.CurrencyExchangeAddon];

    private const int CraftworksAttempts = 2;

    private (int Owned, DateTimeOffset At, QuestExchangeOrder Order)? _order;
    private int _orderFailures;
    private (long Opening, DateTimeOffset At)? _sealTab;
    private (string Name, DateTimeOffset At)? _typed;
    private int _craftworksFailures;

    private void ForgetExchanges()
    {
        _order = null;
        _orderFailures = 0;
        _sealTab = null;
        _typed = null;
        _craftworksFailures = 0;
    }

    private QuestExchangeOrder? OpenOrder(DateTimeOffset now) => _order is { } order && now - order.At < OrderTime ? order.Order : null;

    private string? TypedName(DateTimeOffset now) => _typed is { } typed && now - typed.At < NamingTime ? typed.Name : null;

    /// <summary>One of the exchange windows; true when it is open.</summary>
    private bool Exchange(QuestDialogueContext context, DateTimeOffset now, ref string refusal)
    {
        if (IsOpen(QuestWindowDriver.ExchangeDialogAddon))
        {
            if (OpenOrder(now) is not { } order)
                refusal = "兑换的确认窗口不是任务步骤打开的";
            else
                Press(QuestWindowDriver.ExchangeDialogAddon, string.Empty, $"确认兑换{order.ItemName}", now, _windows.ConfirmExchange, ref refusal, presses: 1);
            return true;
        }

        if (IsOpen(QuestWindowDriver.AmountDialogAddon))
        {
            refusal = "兑换商店在问数量，请自己确认";
            return true;
        }

        if (IsOpen(QuestWindowDriver.SealShopAddon))
        {
            SealShop(context, now, ref refusal);
            return true;
        }

        foreach (var name in Exchanges)
        {
            if (!IsOpen(name))
                continue;
            ItemExchange(name, context, now, ref refusal);
            return true;
        }

        return false;
    }

    private void SealShop(QuestDialogueContext context, DateTimeOffset now, ref string refusal)
    {
        if (!PurchaseOf(context, "军票商店", ref refusal, out var itemId, out var wanted) || !OrderIsOver(itemId, now, ref refusal))
            return;
        var purse = _windows.SealPurse;
        var entry = _windows.FindInSealShop(itemId, purse.Company);
        if (QuestSealShop.WhyNot(entry, purse.Company, purse.Rank) is { } why)
        {
            refusal = $"买不了「{_windows.ItemName(itemId)}」：{why}";
            return;
        }

        var known = entry.GetValueOrDefault();
        var owned = _windows.Owned(itemId);
        var (count, problem) = QuestExchangePlan.Next(
            new QuestExchangeState(wanted, owned, _windows.RoomFor(itemId), [new QuestExchangeCost("军票", known.Cost, purse.Seals)]));
        if (problem is not null)
        {
            refusal = problem;
            return;
        }

        if (count == 0)
        {
            Press(QuestWindowDriver.SealShopAddon, "close", "已买够，关闭军票商店", now, () => _windows.CloseExchange(QuestWindowDriver.SealShopAddon), ref refusal);
            return;
        }

        // The list that is shown first is not known.
        var opening = Opening(QuestWindowDriver.SealShopAddon);
        if (_sealTab is not { } tab || tab.Opening != opening)
        {
            if (_windows.ShowSealShopMateriel())
                _sealTab = (opening, now);
            return;
        }

        if (now - tab.At < TabTime)
            return;
        if (_windows.BuyWithSeals(known, count))
            Ordered(context, owned, itemId, count, known.Cost * (long)count, now);
    }

    private void ItemExchange(string addon, QuestDialogueContext context, DateTimeOffset now, ref string refusal)
    {
        if (!PurchaseOf(context, "兑换商店", ref refusal, out var itemId, out var wanted) || !OrderIsOver(itemId, now, ref refusal))
            return;
        var owned = _windows.Owned(itemId);
        if (owned >= Math.Max(1, wanted))
        {
            Press(addon, "close", "已换够，关闭兑换商店", now, () => _windows.CloseExchange(addon), ref refusal);
            return;
        }

        if (_windows.FindInExchange(addon, itemId) is not { } found)
        {
            refusal = $"兑换商店里认不出「{_windows.ItemName(itemId)}」和它的价格，请自己换好";
            return;
        }

        var (count, problem) = QuestExchangePlan.Next(new QuestExchangeState(wanted, owned, _windows.RoomFor(itemId), found.Costs));
        if (problem is not null)
            refusal = problem;
        else if (count > 0 && _windows.Exchange(addon, found.Row, count))
            Ordered(context, owned, itemId, count, found.Costs.Sum(static cost => cost.PerCopy) * count, now);
    }

    private static bool PurchaseOf(QuestDialogueContext context, string shop, ref string refusal, out uint itemId, out int wanted)
    {
        (itemId, wanted) = (0, 0);
        if (context.Step is not { Type: QuestStepType.PurchaseItem, ItemId: { } item } step)
        {
            refusal = $"{shop}打开着，但当前步骤不买东西";
            return false;
        }

        (itemId, wanted) = (item, step.ItemCount ?? 1);
        return true;
    }

    private void Ordered(QuestDialogueContext context, int owned, uint itemId, int count, long cost, DateTimeOffset now)
    {
        _order = (owned, now, new QuestExchangeOrder(_windows.ItemName(itemId), count, cost));
        _log.Information($"[QuestWindows] Exchanging for {itemId} x{count}, {cost} in all ({context.Key}).");
    }

    /// <summary>Nothing is ordered twice: the last order has come, or its time is up.</summary>
    private bool OrderIsOver(uint itemId, DateTimeOffset now, ref string refusal)
    {
        if (_order is { } order)
        {
            if (_windows.Owned(itemId) != order.Owned)
            {
                _order = null;
                _orderFailures = 0;
            }
            else if (now - order.At < OrderTime)
            {
                return false;
            }
            else
            {
                _order = null;
                _orderFailures++;
            }
        }

        if (_orderFailures < PurchaseAttempts)
            return true;
        refusal = $"下单后没有换到「{_windows.ItemName(itemId)}」，请自己换";
        return false;
    }

    // ---------------- deliveries ----------------

    private bool Craftworks(QuestDialogueContext context, DateTimeOffset now, ref string refusal, ref Work work)
    {
        if ((!IsOpen(QuestWindowDriver.CraftworksAddon) && !IsOpen(QuestWindowDriver.StudiumCraftworksAddon)) || _windows.ReadCraftworks() is not { } window)
            return false;
        var next = QuestCraftworksPlan.Next(window, context.SequenceSteps);
        if (next.Action == QuestCraftworksAction.Refuse)
            refusal = next.Why;
        else if (_craftworksFailures >= CraftworksAttempts)
            refusal = "物品放不进交纳窗口（收藏价值不够？），请自己交";
        else if (next.Action == QuestCraftworksAction.Fill)
            work = Work.FillCraftworks;
        else if (next.Action == QuestCraftworksAction.Deliver)
            Press(QuestWindowDriver.CraftworksAddon, "deliver", "交纳物品", now, _windows.PressDeliver, ref refusal);
        else
            refusal = "格子都放好了，但交纳按钮是灰的，请自己看一下";
        return true;
    }

    private async Task FillCraftworksAsync(QuestDialogueContext context, CancellationToken ct)
    {
        // Every slot is looked at again after it was filled.
        for (var fills = 0; fills < 12; fills++)
        {
            var window = await ReadCraftworksAsync(context, ct).ConfigureAwait(false);
            if (window is null || QuestCraftworksPlan.Next(window, context.SequenceSteps) is not { Action: QuestCraftworksAction.Fill } next)
                return;
            var filled = false;
            for (var attempt = 0; attempt < 2 && !filled; attempt++)
                filled = await FillCraftworksSlotAsync(context, next.Slot, attempt > 0, ct).ConfigureAwait(false);
            if (filled)
                continue;
            _craftworksFailures++;
            _log.Warning($"[QuestWindows] Delivery slot {next.Slot} could not be filled ({context.Key}).");
            return;
        }
    }

    private Task<QuestCraftworksWindow?> ReadCraftworksAsync(QuestDialogueContext context, CancellationToken ct)
        => _framework.Run(() => ReferenceEquals(context, _context) ? _windows.ReadCraftworks() : null, ct);

    private async Task<bool> FillCraftworksSlotAsync(QuestDialogueContext context, int slot, bool byCallback, CancellationToken ct)
    {
        if (!await _framework.Run(() => ReferenceEquals(context, _context) && _windows.OpenCraftworksSlot(slot), ct).ConfigureAwait(false))
            return false;
        var picked = false;
        for (var i = 0; i < 15; i++)
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            if (!picked)
                picked = await _framework.Run(() => ReferenceEquals(context, _context) && _windows.PickCraftworksItem(byCallback), ct).ConfigureAwait(false);
            if (await ReadCraftworksAsync(context, ct).ConfigureAwait(false) is not { } window)
                return false;
            if (picked && slot < window.Filled.Count && window.Filled[slot])
                return true;
        }

        return false;
    }

    // ---------------- text ----------------

    private bool ChocoboName(QuestDialogueContext context, DateTimeOffset now, ref string refusal)
    {
        if (!IsOpen(QuestWindowDriver.InputAddon))
            return false;
        if (!QuestChocoboName.IsNamedBy(context.Quest) || context.Sequence == 0)
            refusal = "需要输入文字，请自己完成";
        else if (QuestChocoboName.Clean(context.Options.ChocoboName) is not { } name)
            refusal = "要给陆行鸟取名，请自己输入（设置里也没有填可用的名字）";
        else if (Press(QuestWindowDriver.InputAddon, name, $"陆行鸟取名“{name}”", now, () => _windows.EnterText(name), ref refusal, presses: 1))
            _typed = (name, now);
        return true;
    }
}
