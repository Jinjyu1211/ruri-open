using System.Numerics;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const uint LotterySpinButton = 64;
    private const uint LotteryLeftButton = 29;
    private const uint LotteryRightButton = 39;
    private (ShopEntry Entry, int Before, int Quantity)? _pendingPurchase;
    private DateTime _exchangeWaitUntil = DateTime.MinValue;

    // ---------------------------------------------------------------- Cosmocredit shop + token exchange

    private void EnqueueShopping(MoonInfo moon)
    {
        var npc = NpcOrStop(moon, HubNpcKind.CreditExchange);
        if (npc.DataId == 0)
            return;
        var balance = () => Held(MoonRegistry.CosmocreditItemId);

        if (Config.Shop.BuyItems)
        {
            _queue.Enqueue("购物：装备店", () =>
            {
                if (!ShopPlanner.HasWork(Config.Shop.GearList, ShopCatalog.Price, Held, balance(), Config.Shop.Reserve))
                    return StepStatus.Done;
                _queue.InsertRange(
                [
                    new Step("购物：交谈", () => TalkTo(npc, 6, SelectIconString), TimeSpan.FromMinutes(5)),
                    new Step("购物：选择装备店", () => PickMenu(SelectIconString, ["装备", "坐骑"], 0, ShopCurrency)),
                    new Step("购物：购买装备", () => BuyLoop(Config.Shop.GearList, gear: true), StepQueue.LongTimeout, true),
                    new Step("购物：关闭", () => CloseAddon(ShopCurrency)),
                ]);
                return StepStatus.Done;
            });
            _queue.EnqueueDelay("购物：间隔", TimeSpan.FromMilliseconds(400));
            _queue.Enqueue("购物：材料店", () =>
            {
                if (!ShopPlanner.HasWork(Config.Shop.MaterialList, ShopCatalog.Price, Held, balance(), Config.Shop.Reserve))
                    return StepStatus.Done;
                _queue.InsertRange(
                [
                    new Step("购物：交谈", () => TalkTo(npc, 6, SelectIconString), TimeSpan.FromMinutes(5)),
                    new Step("购物：选择材料店", () => PickMenu(SelectIconString, ["材料", "素材", "魔晶石"], 1, ShopCurrency)),
                    new Step("购物：购买材料", () => BuyLoop(Config.Shop.MaterialList, gear: false), StepQueue.LongTimeout, true),
                    new Step("购物：关闭", () => CloseAddon(ShopCurrency)),
                ]);
                return StepStatus.Done;
            });
        }

        if (moon.TokenItemId != 0 && (Config.Shop.TokenToBooklet || Config.Shop.BookletToMount))
        {
            _queue.Enqueue("兑换：代币", () =>
            {
                var bookletReady = ShopPlanner.CanExchangeBooklet(Config.Shop, moon, Held(moon.TokenItemId));
                var mountReady = ShopPlanner.CanExchangeMount(Config.Shop, moon, Held(moon.BookletItemId), false, Held(moon.MountItemId));
                if (!bookletReady && !mountReady)
                    return StepStatus.Done;
                _queue.InsertRange(
                [
                    new Step("兑换：交谈", () => TalkTo(npc, 6, SelectIconString), TimeSpan.FromMinutes(5)),
                    new Step("兑换：选择", () => PickMenu(SelectIconString, ["票据", "证书", "兑换"], 2, ShopItemAddon)),
                    new Step("兑换：进行", () => ExchangeLoop(moon), StepQueue.LongTimeout, true),
                    new Step("兑换：关闭", () => CloseAddon(ShopItemAddon)),
                ]);
                return StepStatus.Done;
            });
        }
    }

    private static readonly TimeSpan ShopRetryAfter = TimeSpan.FromMinutes(30);

    private StepStatus BuyLoop(List<ShopEntry> list, bool gear)
    {
        if (_game.AddonReady(SelectYesnoAddon))
        {
            if (_throttle.Ready("shop-yes", 500) && Live("确认购买"))
                _game.SelectYesno(true);
            return StepStatus.Pending;
        }

        if (!_game.AddonReady(ShopCurrency))
            return StepStatus.Pending;

        // Buy-count is only reduced once the bag count actually went up.
        if (_pendingPurchase is { } pending)
        {
            var now = Held(pending.Entry.ItemId);
            if (now > pending.Before)
            {
                if (pending.Entry.BuyCount > 0)
                    pending.Entry.BuyCount = Math.Max(0, pending.Entry.BuyCount - (now - pending.Before));
                _pendingPurchase = null;
                _store.MarkDirty(_clock.UtcNow);
            }
            else if (!_throttle.Ready("purchase-wait", 5000))
            {
                return StepStatus.Pending;
            }
            else
            {
                _pendingPurchase = null;
                _log.Warn($"购买 {pending.Entry.ItemId} 未到货（背包可能已满），{ShopRetryAfter.TotalMinutes:0} 分钟内不再去购物。");
                _shopRetryAt = _clock.UtcNow + ShopRetryAfter;
                return StepStatus.Done;
            }
        }

        if (!_throttle.Ready("shop-buy", 600))
            return StepStatus.Pending;
        var balance = Held(MoonRegistry.CosmocreditItemId);
        var next = ShopPlanner.Next(list, ShopCatalog.Price, Held, balance, Config.Shop.Reserve, gear ? 1 : 99);
        if (next is not { } p)
            return StepStatus.Done;

        int row;
        if (gear)
        {
            row = ShopCatalog.Find(p.Entry.ItemId)?.Index ?? -1;
        }
        else
        {
            row = _game.ShopCurrencyRow(p.Entry.ItemId)?.Row ?? -1;
        }

        if (row < 0)
        {
            _log.Warn($"商店里找不到物品 {p.Entry.ItemId}，跳过。");
            p.Entry.BuyCount = 0;
            return StepStatus.Pending;
        }

        if (!Live("购买"))
            return StepStatus.Pending;
        _pendingPurchase = (p.Entry, Held(p.Entry.ItemId), p.Quantity);
        if (gear)
            _game.Callback(ShopCurrency, true, 0, row);
        else
            _game.Callback(ShopCurrency, true, 0, row, p.Quantity);
        return StepStatus.Pending;
    }

    private StepStatus ExchangeLoop(MoonInfo moon)
    {
        if (_clock.UtcNow < _exchangeWaitUntil)
            return StepStatus.Pending;
        if (_game.AddonReady(ShopItemDialog))
        {
            if (_throttle.Ready("exchange-dialog", 500) && Live("确认兑换"))
            {
                _game.Callback(ShopItemDialog, true, 0);
                _exchangeWaitUntil = _clock.UtcNow + TimeSpan.FromMilliseconds(2000);
            }

            return StepStatus.Pending;
        }

        if (_game.AddonReady(SelectYesnoAddon))
        {
            if (_throttle.Ready("exchange-yes", 500) && Live("确认兑换"))
                _game.SelectYesno(true);
            return StepStatus.Pending;
        }

        if (_game.AddonReady("Request"))
            return StepStatus.Pending; // the background request filler hands items over
        if (_game.FreeBagSlots == 0)
            return StepStatus.Done;
        if (!_game.AddonReady(ShopItemAddon) || !_throttle.Ready("exchange-order", 1000))
            return StepStatus.Pending;

        var tokens = Held(moon.TokenItemId);
        var entries = _game.ExchangeEntries();
        if (ShopPlanner.CanExchangeBooklet(Config.Shop, moon, tokens))
        {
            if (_game.ConsolidateStacks([moon.TokenItemId]))
                return StepStatus.Pending; // merged this tick; order next tick
            var booklet = entries.FirstOrDefault(e => e.ItemId == moon.BookletItemId);
            var qty = ShopPlanner.BookletQuantity(tokens, booklet.CostAmount);
            if (booklet.ItemId != 0 && qty > 0 && Live("兑换证书"))
            {
                _game.Callback(ShopItemAddon, true, 0, booklet.Row, qty);
                return StepStatus.Pending;
            }
        }

        if (ShopPlanner.CanExchangeMount(Config.Shop, moon, Held(moon.BookletItemId), false, Held(moon.MountItemId)))
        {
            var mount = entries.FirstOrDefault(e => e.ItemId == moon.MountItemId);
            if (mount.ItemId != 0 && Live("兑换坐骑"))
            {
                _game.Callback(ShopItemAddon, true, 0, mount.Row, 1);
                return StepStatus.Pending;
            }
        }

        return StepStatus.Done;
    }

    // ---------------------------------------------------------------- lottery

    private void PlanLottery(bool fromHub)
    {
        _queue.EnqueueLong("抽奖", LotteryLoop);
        _queue.Enqueue("关闭对话", () =>
        {
            if (!_game.AddonReady("Talk"))
                return StepStatus.Done;
            if (_throttle.Ready("talk", 250) && Live("推进对话"))
                _game.AdvanceTalk();
            return StepStatus.Pending;
        });
        if (!fromHub)
            _queue.Enqueue("抽奖结束", () =>
            {
                Stop("抽奖完成。");
                return StepStatus.Done;
            });
    }

    private void EnqueueHubLottery(MoonInfo moon)
    {
        var npc = NpcOrStop(moon, HubNpcKind.Lottery);
        if (npc.DataId == 0)
            return;
        _queue.Enqueue("抽奖：交谈", () => TalkTo(npc, 5, SelectString, SelectIconString, LotteryAddon), TimeSpan.FromMinutes(5));
        _queue.Enqueue("抽奖：选择", () =>
        {
            if (_game.AddonReady(LotteryAddon))
                return StepStatus.Done;
            var addon = _game.AddonReady(SelectIconString) ? SelectIconString : SelectString;
            return PickMenu(addon, [], 0, LotteryAddon);
        });
        _queue.EnqueueLong("抽奖", LotteryLoop);
        _queue.Enqueue("关闭对话", () =>
        {
            if (!_game.AddonReady("Talk"))
                return StepStatus.Done;
            if (_throttle.Ready("talk", 250) && Live("推进对话"))
                _game.AdvanceTalk();
            return StepStatus.Pending;
        });
    }

    private StepStatus LotteryLoop()
    {
        if (!_game.AddonReady(LotteryAddon) && !_game.AddonReady(SelectYesnoAddon))
            return StepStatus.Done;
        var moon = Moon;
        if (_game.AddonReady(SelectYesnoAddon))
        {
            var credits = moon == null ? 0 : Held(moon.PlanetCreditItemId);
            if (_throttle.Ready("lottery-yesno", 500) && Live("抽奖确认"))
                _game.SelectYesno(LotteryPicker.ContinueSpinning(credits, Config.Lottery.ReserveCredits));
            return StepStatus.Pending;
        }

        if (_game.ButtonEnabled(LotteryAddon, LotterySpinButton))
        {
            if (_throttle.Ready("lottery-spin", 500) && Live("旋转"))
                _game.ClickButton(LotteryAddon, LotterySpinButton);
            return StepStatus.Pending;
        }

        if ((_game.ButtonEnabled(LotteryAddon, LotteryLeftButton) || _game.ButtonEnabled(LotteryAddon, LotteryRightButton))
            && _throttle.Ready("lottery-pick", 800))
        {
            var left = LotteryPicker.ValidPrizes(_game.LotteryPrizes(0));
            var right = LotteryPicker.ValidPrizes(_game.LotteryPrizes(1));
            var pick = LotteryPicker.Choose(left, right, Config.Lottery.Weights, Config.Lottery.PreferSmallWheel, _rng);
            if (Live("选择转盘"))
                _game.ClickButton(LotteryAddon, pick == 0 ? LotteryLeftButton : LotteryRightButton);
        }

        return StepStatus.Pending;
    }

    // ---------------------------------------------------------------- drones

    private void EnqueueDroneBoxPurchase(MoonInfo moon)
    {
        var npc = NpcOrStop(moon, HubNpcKind.Drone);
        if (npc.DataId == 0)
            return;
        _queue.Enqueue("无人机：交谈", () => TalkTo(npc, 6, SelectString, ShopCurrency), TimeSpan.FromMinutes(5));
        _queue.Enqueue("无人机：选择", () => PickMenu(SelectString, [], 0, ShopCurrency));
        _queue.EnqueueLong("无人机：购买", () =>
        {
            if (_game.AddonReady(SelectYesnoAddon))
            {
                if (_throttle.Ready("drone-yes", 500) && Live("确认购买"))
                    _game.SelectYesno(true);
                return StepStatus.Pending;
            }

            if (!_game.AddonReady(ShopCurrency) || !_throttle.Ready("drone-buy", 1000))
                return StepStatus.Pending;
            var row = _game.ShopCurrencyRow(moon.DroneBoxItemId);
            var qty = HubPlanner.DroneBoxQuantity(Held(moon.DronebitItemId), row?.Price ?? 0, Config.Drone.BoxCap, Held(moon.DroneBoxItemId));
            if (row == null || qty <= 0 || _game.FreeBagSlots == 0)
                return StepStatus.Done;
            if (Live("购买能源包"))
                _game.Callback(ShopCurrency, true, 0, row.Value.Row, qty);
            return StepStatus.Pending;
        });
        _queue.Enqueue("无人机：关闭", () => CloseAddon(ShopCurrency));
    }

    private Vector3? _droneTarget;
    private DateTime _mapOpenedAt = DateTime.MinValue;
    private int _mapPhase;
    private bool _droneFromPicker;
    private DateTime _lastPickerDroneSearch = DateTime.MinValue;

    private StepStatus DroneSearchFromPicker()
    {
        var moon = Moon;
        if (moon is not { HasCosmodrome: true } || !Config.Drone.AutomateCosmodrome)
            return StepStatus.Done;
        // Between missions at most once a minute (map refresh is not free).
        if (_clock.UtcNow - _lastPickerDroneSearch < TimeSpan.FromSeconds(60))
            return StepStatus.Done;
        _lastPickerDroneSearch = _clock.UtcNow;
        _droneFromPicker = true;
        _queue.Clear();
        PlanDroneSearch();
        return StepStatus.Done;
    }

    private void PlanDroneSearch()
    {
        _droneTarget = null;
        _mapPhase = 0;
        _queue.Enqueue("刷新地图", RefreshMapMarkers);
        _queue.Enqueue("无人机：处理", DroneRound, TimeSpan.FromMinutes(5));
    }

    /// <summary>Close a stale map, open the current one (markers refresh), then close it again.</summary>
    private StepStatus RefreshMapMarkers()
    {
        switch (_mapPhase)
        {
            case 0:
                if (_game.AddonReady("AreaMap"))
                    return CloseAddon("AreaMap");
                _mapPhase = 1;
                return StepStatus.Pending;
            case 1:
                if (_throttle.Ready("open-map", 500) && Live("打开地图"))
                {
                    _game.OpenMap(_game.TerritoryId);
                    _mapOpenedAt = _clock.UtcNow;
                    _mapPhase = 2;
                }

                return StepStatus.Pending;
            case 2:
                if (!_game.AddonReady("AreaMap") && _clock.UtcNow - _mapOpenedAt < TimeSpan.FromSeconds(3))
                    return StepStatus.Pending;
                _mapPhase = 3;
                return StepStatus.Pending;
            default:
                if (CloseAddon("AreaMap") != StepStatus.Done)
                    return StepStatus.Pending;
                _mapPhase = 0;
                return StepStatus.Done;
        }
    }

    private StepStatus DroneRound()
    {
        var moon = Moon;
        if (moon == null)
            return StepStatus.Done;
        var marker = _game.EventMarkers().FirstOrDefault(mk => mk.IconId == MoonRegistry.DroneMarkerIcon);
        if (marker.IconId != 0)
        {
            if (CloseAddon(MissionBoardAddon) != StepStatus.Done)
                return StepStatus.Pending;
            _droneTarget = marker.Position;
            var obj = _game.FindNearest([MoonRegistry.DroneObjectBaseId], ObjectKindFilter.EventObject);
            var dist = Vector3.Distance(_game.Position, marker.Position);
            if (dist >= 8 && (obj == null || Vector3.Distance(_game.Position, obj.Value.Position) >= 4))
            {
                TravelTo(obj?.Position ?? marker.Position, 3.5f, inMission: false);
                return StepStatus.Pending;
            }

            if (obj is not { } o)
            {
                _queue.Clear();
                return StepStatus.Done;
            }

            if (Vector3.Distance(_game.Position, o.Position) >= 4)
            {
                TravelTo(o.Position, 3.5f, inMission: false);
                return StepStatus.Pending;
            }

            if (_nav.IsRunning)
                _nav.Stop();
            if (!_game.Condition(CosmicCondition.OccupiedInQuestEvent) && _throttle.Ready("drone-interact", 1000) && Live("交互遗物"))
                _game.Interact(o.ObjectId);
            return StepStatus.Pending;
        }

        if (Held(moon.DroneBoxItemId) > 0)
        {
            if (_game.AddonReady("AreaMap"))
            {
                // The box took effect (it opens the map): refresh markers and look again.
                _queue.Clear();
                PlanDroneSearch();
                return StepStatus.Done;
            }

            if (_game.AddonReady(SelectYesnoAddon))
            {
                if (_throttle.Ready("drone-box-yes", 500) && Live("确认"))
                    _game.SelectYesno(true);
                return StepStatus.Pending;
            }

            if (_game.Condition(CosmicCondition.Mounted) || _game.Condition(CosmicCondition.Jumping))
            {
                DismountStep();
                return StepStatus.Pending;
            }

            if (_game.IsItemReady(moon.DroneBoxItemId, false) && _throttle.Ready("drone-box", 1000) && Live("使用能源包"))
                _game.UseInventoryItem(moon.DroneBoxItemId);
            return StepStatus.Pending;
        }

        if (State == CosmicState.DroneSearch && !_droneFromPicker)
        {
            Stop("没有无人机标记，也没有能源包了。");
            return StepStatus.Done;
        }

        if (_droneFromPicker)
        {
            _droneFromPicker = false;
            SetState(CosmicState.PickMission);
        }

        return StepStatus.Done;
    }
}
