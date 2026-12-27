using System.Numerics;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const string SelectString = "SelectString";
    private const string SelectIconString = "SelectIconString";
    private const string SelectYesnoAddon = "SelectYesno";
    private const string RepairAddon = "Repair";
    private const string ShopCurrency = "ShopExchangeCurrency";
    private const string ShopItemAddon = "ShopExchangeItem";
    private const string ShopItemDialog = "ShopExchangeItemDialog";
    private Vector3? _craftPointBeforeHub;
    private int _menuMisses;

    private void PlanHub()
    {
        var needs = _hubNeeds ?? new HubNeeds(false, false, false, false, false, false, false);
        _hubNeeds = null;
        var moon = Moon;
        if (moon == null)
        {
            StopWithNotice("当前领地不是已登记的宇宙探索星球，无法执行 Hub 活动。");
            return;
        }

        _hubDidLotteryOrDrones = needs.Lottery || needs.BuyDrones;
        _queue.Enqueue("记录制作点", () =>
        {
            _craftPointBeforeHub = CosmicJobs.IsCrafter(_game.JobId) ? _game.Position : null;
            return StepStatus.Done;
        });
        _queue.Enqueue("回到 Hub", () => ReturnToHub(moon), TimeSpan.FromMinutes(5));
        if (needs.NpcRepair)
            EnqueueNpcRepair(moon);
        if (needs.Research)
            EnqueueResearchTurnIn(moon);
        if (needs.Shop)
            EnqueueShopping(moon);
        if (needs.Lottery)
            EnqueueHubLottery(moon);
        if (needs.BuyDrones)
            EnqueueDroneBoxPurchase(moon);
        _queue.Enqueue("Hub 活动结束", () =>
        {
            if (_hubDidLotteryOrDrones)
                _hubReentryUntil = _clock.UtcNow + TimeSpan.FromSeconds(8);
            RefreshCompletion();
            return StepStatus.Done;
        });
        _queue.Enqueue("返回制作点", ReturnToCraftPoint, TimeSpan.FromMinutes(5));
        _queue.Enqueue("回到起始检查", () =>
        {
            SetState(CosmicState.StartCheck);
            return StepStatus.Done;
        });
    }

    private StepStatus ReturnToHub(MoonInfo moon)
    {
        var mv = Config.Movement;
        if (Vector3.Distance(_game.Position, moon.HubCenter) < mv.HubReturnDistance && _game.ScreenReady)
            return StepStatus.Done;
        if (!HubPlanner.HubReturnAllowed(mv))
            return StepStatus.Done; // walk to each NPC instead
        return StellarReturn(moon) ? StepStatus.Done : StepStatus.Pending;
    }

    private StepStatus ReturnToCraftPoint()
    {
        if (_craftPointBeforeHub is not { } p || !CosmicJobs.IsCrafter(_game.JobId))
            return StepStatus.Done;
        if (Vector3.Distance(_game.Position, p) <= 1)
        {
            _craftPointBeforeHub = null;
            return StepStatus.Done;
        }

        return TravelTo(p, 1, inMission: false);
    }

    /// <summary>NPC talk: walk, interact (~1/s), advance Talk, done when one of <paramref name="targets"/> is ready.</summary>
    private StepStatus TalkTo(HubNpc npc, float reach, params string[] targets)
    {
        foreach (var t in targets)
            if (_game.AddonReady(t))
                return StepStatus.Done;
        if (_game.AddonReady(ShopCurrency) && targets.Contains(SelectIconString))
        {
            if (_throttle.Ready("close-shop", 500) && Live("关闭残留商店"))
                _game.Callback(ShopCurrency, true, -1);
            return StepStatus.Pending;
        }

        if (Vector3.Distance(_game.Position, npc.Position) > reach)
            return WalkToNpc(npc, reach);
        if (_game.AddonReady("Talk"))
        {
            if (_throttle.Ready("talk", 200) && Live("推进对话"))
                _game.AdvanceTalk();
            return StepStatus.Pending;
        }

        if (!_game.IsBusy && _game.FindNearest([npc.DataId], ObjectKindFilter.EventNpc) is { } o && _throttle.Ready("npc-interact", 1000) && Live("交谈"))
            _game.Interact(o.ObjectId);
        return StepStatus.Pending;
    }

    /// <summary>Select a menu entry by text (fallback to the index after a few misses).</summary>
    private StepStatus PickMenu(string addon, string[] keywords, int fallbackIndex, params string[] until)
    {
        foreach (var t in until)
            if (_game.AddonReady(t))
            {
                _menuMisses = 0;
                return StepStatus.Done;
            }

        if (!_game.AddonReady(addon))
            return StepStatus.Pending;
        if (!_throttle.Ready("menu-" + addon, 500) || !Live("选择菜单"))
            return StepStatus.Pending;
        if (keywords.Length > 0 && _game.SelectMenuEntryByText(addon, text => keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase))))
            return StepStatus.Pending;
        if (++_menuMisses >= 3)
            _game.SelectMenuEntry(addon, fallbackIndex);
        return StepStatus.Pending;
    }

    private StepStatus CloseAddon(string addon)
    {
        if (!_game.AddonReady(addon))
            return StepStatus.Done;
        if (_throttle.Ready("close-" + addon, 500) && Live("关闭" + addon))
            _game.Callback(addon, true, -1);
        return StepStatus.Pending;
    }

    private HubNpc NpcOrStop(MoonInfo moon, HubNpcKind kind)
    {
        var npc = moon.Npc(kind);
        if (npc == null)
            StopWithNotice($"{moon.ChineseName} 没有登记 {kind} NPC，已停止。");
        return npc ?? new HubNpc(kind, 0, Vector3.Zero, Vector3.Zero);
    }

    // ---------------------------------------------------------------- NPC repair

    private void EnqueueNpcRepair(MoonInfo moon)
    {
        var npc = NpcOrStop(moon, HubNpcKind.Repair);
        if (npc.DataId == 0)
            return;
        _queue.Enqueue("NPC 修理：交谈", () => TalkTo(npc, 5, SelectIconString, RepairAddon), TimeSpan.FromMinutes(5));
        _queue.Enqueue("NPC 修理：选择", () => PickMenu(SelectIconString, ["修理"], 6, RepairAddon));
        _queue.Enqueue("NPC 修理：修理", () =>
        {
            if (_game.LowestGearCondition(Effective.RepairAllGear) >= 99)
                return StepStatus.Done;
            if (_game.AddonReady(SelectYesnoAddon))
            {
                if (_throttle.Ready("repair-yes", 500) && Live("确认修理"))
                    _game.SelectYesno(true);
                return StepStatus.Pending;
            }

            if (_game.AddonReady(RepairAddon) && _throttle.Ready("repair-all", 2000) && Live("全部修理"))
                _game.Callback(RepairAddon, true, Effective.RepairAllGear ? 1 : 0);
            return StepStatus.Pending;
        });
        _queue.Enqueue("NPC 修理：关闭", () =>
        {
            if (_game.AddonReady(SelectYesnoAddon))
            {
                if (_throttle.Ready("repair-yes-close", 500) && LiveEnabled)
                    _game.Callback(SelectYesnoAddon, true, -1);
                return StepStatus.Pending;
            }

            return CloseAddon(RepairAddon);
        });
    }

    // ---------------------------------------------------------------- self repair / extraction

    private void PlanSelfRepair()
    {
        EnqueueSelfRepairSteps();
        _queue.Enqueue("自修完成", () =>
        {
            SetState(CosmicState.PickMission);
            return StepStatus.Done;
        });
    }

    private void EnqueueSelfRepairSteps()
    {
        _queue.Enqueue("自修：暗物质检查", () =>
        {
            var e = Effective;
            if (e.StopOnLowDarkMatter && Held(MoonRegistry.DarkMatterItemId) < e.MinDarkMatter)
            {
                StopWithNotice($"8级暗物质不足 {e.MinDarkMatter} 个，已停止。");
                return StepStatus.Pending;
            }

            return StepStatus.Done;
        });
        _queue.Enqueue("自修：打开修理窗", () =>
        {
            if (_game.AddonReady(RepairAddon))
                return StepStatus.Done;
            if (DismountStep() != StepStatus.Done)
                return StepStatus.Pending;
            if (_throttle.Ready("open-repair", 1000) && Live("打开修理窗"))
                _game.UseGeneralAction(6);
            return StepStatus.Pending;
        });
        _queue.Enqueue("自修：修理", () =>
        {
            var all = Effective.RepairAllGear;
            if (_game.LowestGearCondition(all) > Effective.RepairThreshold && !_game.Condition(CosmicCondition.Occupied39))
                return StepStatus.Done;
            if (_game.AddonReady(SelectYesnoAddon))
            {
                if (_throttle.Ready("self-repair-yes", 300) && Live("确认修理"))
                    _game.SelectYesno(true);
                return StepStatus.Pending;
            }

            if (_game.AddonReady(RepairAddon) && !_game.Condition(CosmicCondition.Occupied39) && _throttle.Ready("self-repair", 300) && Live("自修"))
                _game.Callback(RepairAddon, true, all ? 1 : 0);
            return StepStatus.Pending;
        });
        _queue.Enqueue("自修：关闭", () => CloseAddon(RepairAddon));
    }

    private void PlanExtract()
    {
        _queue.Enqueue("精炼魔晶石", ExtractOnce, TimeSpan.FromMinutes(3));
        _queue.Enqueue("精炼完成", () =>
        {
            SetState(CosmicState.StartCheck);
            return StepStatus.Done;
        });
    }

    private StepStatus ExtractOnce()
    {
        if (_game.FreeBagSlots < 1 || !_game.SpiritbondReady)
            return CloseAddon("Materialize");
        if (DismountStep() != StepStatus.Done || _game.IsBusy)
            return StepStatus.Pending;
        if (_game.AddonReady("MaterializeDialog"))
        {
            if (_throttle.Ready("materia-confirm", 500) && Live("确认精炼"))
                _game.Callback("MaterializeDialog", true, 0);
            return StepStatus.Pending;
        }

        if (!_game.AddonReady("Materialize"))
        {
            if (_throttle.Ready("open-materia", 1000) && Live("打开精炼窗"))
                _game.UseGeneralAction(14);
            return StepStatus.Pending;
        }

        if (_throttle.Ready("materia-extract", 1000) && Live("精炼第一件"))
            _game.Callback("Materialize", true, 2, 0);
        return StepStatus.Pending;
    }

    // ---------------------------------------------------------------- research turn-in

    private byte _researchJob;
    private bool _researchSwitched;
    private DateTime _researchWaitUntil;

    private void EnqueueResearchTurnIn(MoonInfo moon)
    {
        var npc = NpcOrStop(moon, HubNpcKind.Research);
        if (npc.DataId == 0)
            return;
        _queue.Enqueue("研究：记录职业", () =>
        {
            _researchJob = _game.JobId;
            _researchSwitched = false;
            return StepStatus.Done;
        });
        _queue.Enqueue("研究：切换职业", () =>
        {
            var e = Effective;
            if (e.SwitchJobForResearch && e.ResearchCombatJob != 0)
            {
                _researchSwitched |= _game.JobId != e.ResearchCombatJob;
                return SwitchJobStep(e.ResearchCombatJob, 1000);
            }

            return SwitchJobStep(SelectedJob, 1000);
        });
        _queue.Enqueue("研究：交谈", () => TalkTo(npc, 5, SelectString), TimeSpan.FromMinutes(5));
        _queue.Enqueue("研究：汇报", () => PickMenu(SelectString, ["研究", "汇报"], 0, SelectIconString));
        _queue.Enqueue("研究：选职业", () =>
        {
            if (!_game.AddonReady(SelectIconString))
                return _game.AddonReady(SelectYesnoAddon) || _game.AddonReady("Talk") ? StepStatus.Done : StepStatus.Pending;
            if (_throttle.Ready("research-pick", 1000) && Live("选择职业"))
            {
                var job = _researchJob;
                if (!_game.SelectMenuEntryByText(SelectIconString, t => t.Contains(CosmicJobs.Name(job))))
                    _game.SelectMenuEntry(SelectIconString, HubPlanner.ResearchMenuIndex(job, _game.JobLevel));
            }

            return StepStatus.Pending;
        });
        _queue.Enqueue("研究：确认", () =>
        {
            if (_game.AddonReady(SelectYesnoAddon))
            {
                if (_throttle.Ready("research-yes", 500) && Live("确认交付研究"))
                    _game.SelectYesno(true);
                return StepStatus.Pending;
            }

            if (_game.AddonReady("Talk"))
            {
                if (_throttle.Ready("talk", 250) && Live("推进对话"))
                    _game.AdvanceTalk();
                return StepStatus.Pending;
            }

            return _game.IsBusy ? StepStatus.Pending : StepStatus.Done;
        }, TimeSpan.FromMinutes(2));
        _queue.Enqueue("研究：换回工具", () =>
        {
            if (!_researchSwitched)
                return StepStatus.Done;
            if (Effective.StylistAfterResearch && _effects.StylistAvailable && _throttle.Ready("research-stylist", 5000) && Live("Stylist"))
            {
                _game.ExecuteCommand(CosmicJobs.IsCrafter(_researchJob) ? "/stylist crafter" : "/stylist gatherer");
                _researchWaitUntil = _clock.UtcNow + TimeSpan.FromMilliseconds(1000);
            }

            if (_clock.UtcNow < _researchWaitUntil)
                return StepStatus.Pending;
            if (_game.JobId != _researchJob)
                return SwitchJobStep(_researchJob, 1000);
            _researchWaitUntil = _clock.UtcNow + TimeSpan.FromMilliseconds(2 * Math.Max(25, Config.Safety.ResearchTurnInDelayMs));
            _researchSwitched = false;
            return StepStatus.Pending;
        });
        _queue.Enqueue("研究：延迟", () => _clock.UtcNow >= _researchWaitUntil ? StepStatus.Done : StepStatus.Pending);
    }
}
