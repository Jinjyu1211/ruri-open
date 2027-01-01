using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const string Hud = "WKSHud";
    private const string MissionInfoAddon = "WKSMissionInfomation";
    private const string MissionBoardAddon = "WKSMission";
    private const string LotteryAddon = "WKSLottery";
    private const uint HudMissionButton = 7;

    private void PlanStartCheck()
    {
        _queue.Enqueue("起始检查", StartCheck);
    }

    /// <summary>Open the mission info window through the HUD button (throttled), true when ready.</summary>
    private bool EnsureMissionInfo(int throttleMs = 500)
    {
        if (_game.AddonReady(MissionInfoAddon))
            return true;
        if (_game.AddonReady(Hud) && _throttle.Ready("hud-info", throttleMs) && Live("打开任务信息窗"))
            _game.ClickButton(Hud, HudMissionButton);
        return false;
    }

    private StepStatus StartCheck()
    {
        RefreshCompletion();
        if (_game.AddonReady(LotteryAddon))
        {
            SetState(CosmicState.Lottery);
            return StepStatus.Done;
        }

        var id = _game.CurrentMissionId;
        if (id != 0)
            return ReenterMission(id);

        if (StopAfterCurrent)
        {
            StopAfterCurrent = false;
            StopWithNotice("已完成当前任务，按设置停止。", sound: true);
            return StepStatus.Done;
        }

        if (_loop is { Finished: true })
        {
            StopWithNotice($"自定义任务循环已结束，交付 {_loop.Deliveries} 次，跳过 {_loop.Skipped} 项。");
            return StepStatus.Done;
        }
        if ((_loop != null) != (EffectiveMode == RunMode.MissionLoop))
        {
            StopWithNotice("循环模式已改变，请重新开始。");
            return StepStatus.Done;
        }
        if (_loop != null)
            SelectedJob = _loop.Current.Job;
        var facts = Facts();
        if (EffectiveMode == RunMode.Agenda)
            return AgendaStartCheck(facts);

        ActiveMode = EffectiveMode;
        var stop = StopConditions.Check(Config, SelectedJob, facts, Catalog, EffectiveAutoResearchTurnIn);
        switch (stop.Check)
        {
            case StopCheck.Stop:
                StopWithNotice(stop.Message!);
                return StepStatus.Done;
            case StopCheck.Retry:
                if (_throttle.Ready("stop-retry", 3000))
                    _log.Warn(stop.Message!);
                return StepStatus.Pending;
        }

        if (!DarkMatterOk())
            return StepStatus.Done;
        return HubCheck();
    }

    private StepStatus ReenterMission(ushort id)
    {
        var mission = Catalog.Get(id);
        if (!EnsureMissionInfo())
            return StepStatus.Pending;
        if (_game.MissionTimedOut)
        {
            SetState(CosmicState.Abandon);
            return StepStatus.Done;
        }

        if (mission == null)
        {
            if (_throttle.Ready("unknown-mission", 2000))
                _log.Warn($"当前任务 {id} 不在任务字典中，转为手动模式。");
            SetState(CosmicState.Manual);
            return StepStatus.Done;
        }

        if (Config.AcceptOnly || Unsupported.Contains(id))
        {
            SetState(CosmicState.Manual);
            return StepStatus.Done;
        }

        _missionStart ??= _clock.UtcNow;
        if (mission.IsDualClass)
        {
            _nodes.Visited = 0;
            SetState(CosmicState.DualLoop);
        }
        else if (_game.Condition(CosmicCondition.Crafting) || _crafter.IsBusy)
        {
            SetState(CosmicState.CraftLoop);
        }
        else if (_game.Condition(CosmicCondition.Gathering) && mission.HasLandGatherJob)
        {
            _nodes.Visited = 0;
            SetState(CosmicState.GatherLoop);
        }
        else if (mission.HasFisherJob)
        {
            // Re-entry keeps a running fisher as is (no strategy reset mid-run).
            if (!Config.Missions.TryGetValue(id, out _))
            {
                _log.Error($"任务 {id} 缺少配置，转为手动模式。");
                SetState(CosmicState.Manual);
                return StepStatus.Done;
            }

            SetState(CosmicState.ScoreCheck);
        }
        else
        {
            SetState(CosmicState.ScoreCheck);
        }

        return StepStatus.Done;
    }

    private StepStatus AgendaStartCheck(PlayerFacts facts)
    {
        ActiveMode = RunMode.Agenda;
        var stop = StopConditions.CheckAgenda(Config, SelectedJob, facts, Catalog);
        if (stop.Check == StopCheck.Stop)
        {
            StopWithNotice(stop.Message!);
            return StepStatus.Done;
        }

        if (stop.Check == StopCheck.Retry)
            return StepStatus.Pending;

        if (Config.Agenda.Count == 0)
        {
            StopWithNotice("议程为空。");
            return StepStatus.Done;
        }

        var open = AgendaRules.FirstOpen(Config.Agenda, facts, Catalog);
        if (open is not { } index)
        {
            StopWithNotice("议程中的目标已全部达成。");
            return StepStatus.Done;
        }

        _agendaIndex = index;
        var entry = Config.Agenda[index];
        SelectedJob = entry.Job;
        // Agenda entries run one of the fixed modes; Agenda itself and AllGold are not allowed as entry modes.
        ActiveModeForAgenda = entry.Mode is RunMode.Agenda ? RunMode.Standard : entry.Mode;
        if (!DarkMatterOk())
            return StepStatus.Done;
        return HubCheck();
    }

    /// <summary>The fixed mode the current agenda entry runs.</summary>
    public RunMode ActiveModeForAgenda { get; private set; } = RunMode.Standard;

    /// <summary>The mode selection uses this round (agenda resolves to the entry's mode).</summary>
    public RunMode SelectionMode => _loop != null ? RunMode.Standard : ActiveMode == RunMode.Agenda ? ActiveModeForAgenda : ActiveMode;

    private bool DarkMatterOk()
    {
        var e = Effective;
        var repairNeeded = HubPlanner.NeedsRepair(_game.LowestGearCondition(e.RepairAllGear), e.RepairThreshold);
        if (!repairNeeded || e.NpcRepair || !e.StopOnLowDarkMatter)
            return true;
        var selfRepair = CosmicJobs.IsCrafter(_game.JobId) ? e.SelfRepairCrafter : e.SelfRepairGatherer;
        if (!selfRepair)
            return true;
        if (Held(MoonRegistry.DarkMatterItemId) >= e.MinDarkMatter)
            return true;
        StopWithNotice($"8级暗物质不足 {e.MinDarkMatter} 个，无法自修，已停止。");
        return false;
    }

    private StepStatus HubCheck()
    {
        var moon = Moon;
        var research = _game.Research(_game.JobId);
        if (EffectiveAutoResearchTurnIn && !research.IsKnown)
        {
            if (_throttle.Ready("research-retry", 3000))
                _log.Warn("研究进度暂不可读，稍后重试 Hub 检查。");
            return StepStatus.Pending;
        }

        var suppress = _clock.UtcNow < _hubReentryUntil;
        var facts = new HubFacts
        {
            CurrentJob = _game.JobId,
            Moon = moon,
            Effective = Effective,
            RedAlertActive = _game.AnnounceState == 2,
            LowestEquippedCondition = _game.LowestGearCondition(false),
            LowestAnyCondition = _game.LowestGearCondition(true),
            SpiritbondReady = _game.SpiritbondReady,
            MateriaUnlocked = _game.IsUnlocked(UnlockKind.MateriaExtraction),
            Dronebits = moon is { HasCosmodrome: true } ? Held(moon.DronebitItemId) : 0,
            DroneBoxes = moon is { HasCosmodrome: true } ? Held(moon.DroneBoxItemId) : 0,
            PlanetCredits = moon == null ? 0 : Held(moon.PlanetCreditItemId),
            Cosmocredits = Held(MoonRegistry.CosmocreditItemId),
            ShopHasWork = ShopListsHaveWork(),
            BookletExchangeReady = moon != null && ShopPlanner.CanExchangeBooklet(Config.Shop, moon, Held(moon.TokenItemId)),
            MountExchangeReady = moon != null && moon.MountItemId != 0
                && ShopPlanner.CanExchangeMount(Config.Shop, moon, Held(moon.BookletItemId), false, Held(moon.MountItemId)),
            Research = research,
            AutoResearchTurnIn = EffectiveAutoResearchTurnIn,
        };
        var needs = HubPlanner.Evaluate(Config, facts, suppress);
        if (suppress)
            _hubReentryUntil = DateTime.MinValue;

        if (needs.Shop && _clock.UtcNow < _shopRetryAt)
            needs = needs with { Shop = false };
        if (_game.FreeBagSlots == 0 && (needs.Shop || needs.Lottery || needs.BuyDrones))
        {
            needs = needs with { Shop = false, Lottery = false, BuyDrones = false };
            if (_throttle.Ready("bag-full", 600_000))
                _game.Print("背包已满，暂时跳过购物、抽奖和能源包，任务继续。");
        }

        if (needs.SelfRepair)
        {
            SetState(CosmicState.SelfRepair);
            return StepStatus.Done;
        }

        if (needs.Extract && _game.FreeBagSlots > 0)
        {
            SetState(CosmicState.Extract);
            return StepStatus.Done;
        }

        if (needs.AnyHubTrip)
        {
            if (++_hubTrips > MaxHubTripsInARow)
            {
                StopWithNotice(WatchReason($"连续 {MaxHubTripsInARow} 次回基地都没有办成事（{needs.Describe()}），已停止"));
                return StepStatus.Done;
            }

            _hubNeeds = needs;
            SetState(CosmicState.Hub);
            return StepStatus.Done;
        }

        SetState(CosmicState.PickMission);
        return StepStatus.Done;
    }

    private HubNeeds? _hubNeeds;

    private bool ShopListsHaveWork()
    {
        if (!Config.Shop.BuyItems)
            return false;
        var balance = Held(MoonRegistry.CosmocreditItemId);
        return ShopPlanner.HasWork(Config.Shop.GearList, ShopCatalog.Price, Held, balance, Config.Shop.Reserve)
            || ShopPlanner.HasWork(Config.Shop.MaterialList, ShopCatalog.Price, Held, balance, Config.Shop.Reserve);
    }

    // ---------------------------------------------------------------- manual mode

    private void PlanManual()
    {
        _queue.EnqueueLong("手动模式：等待任务结束", () =>
        {
            if (_game.CurrentMissionId != 0)
                return StepStatus.Pending;
            AfterMissionEnded();
            return StepStatus.Done;
        });
    }

    /// <summary>Common exit after a mission ends: honour "stop after this", else start over.</summary>
    private void AfterMissionEnded()
    {
        _missionStart = null;
        if (StopAfterCurrent)
        {
            StopAfterCurrent = false;
            if (Config.Stop.PlaySound)
                _effects.PlayStopSound(Config.Stop.Volume);
            Stop("已完成当前任务，按设置停止。");
            _game.Print("已完成当前任务，按设置停止。");
            return;
        }

        SetState(CosmicState.StartCheck);
    }
}
