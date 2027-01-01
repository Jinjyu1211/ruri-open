using System.Numerics;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const uint BoardBasicTabButton = 17;

    /// <summary>Tab buttons are 17 basic, 18 provisional, 19 critical (seen 2026-11-23 during a red alert).</summary>
    private const int BoardTabTries = 12;
    private const int BoardTabTryMs = 150;
    private const long BoardTabMaxAgeMs = 15_000;
    private readonly int[] _boardTabTries = new int[4];

    /// <summary>The tool-mastery tab never came up (only 奥克塞西亚 has it): not clicked again in this run.</summary>
    private bool _masterTabMissing;
    private bool _tabVisit;
    private bool _dualBoardSet;
    private DateTime _waitSpecialSince;

    private SelectionInput BuildSelectionInput()
        => new()
        {
            Mode = SelectionMode,
            SelectedJob = SelectedJob,
            Config = Config,
            Catalog = Catalog,
            TerritoryId = _game.TerritoryId,
            JobLevel = _game.JobLevel,
            Completion = CompletionOf,
            IsUnsupported = Unsupported.Contains,
            CollectablesUnlocked = _game.IsUnlocked(UnlockKind.Collectables),
            Research = _game.Research(SelectedJob),
            HasCosmodrome = Moon?.HasCosmodrome == true,
            ProvenQuality = _crafter.ProvenQuality,
        };

    private void PlanPickMission()
    {
        if (_loop != null)
        {
            PlanLoopPick();
            return;
        }
        _queue.Enqueue("刷新候选库", RefreshPool);
    }

    private StepStatus RefreshPool()
    {
        _selection = BuildSelectionInput();
        _pool = MissionSelector.BuildPool(_selection);
        Array.Clear(_boardTabTries);
        _tabVisit = false;
        if (_pool.IsEmpty)
        {
            const string msg = "没有符合当前模式和职业的任务。";
            if (SelectionMode == RunMode.Research && Config.ResearchOnlyEnabled)
            {
                StopWithNotice("研究模式“仅限已勾选”：没有匹配当前职业的已勾选任务。");
            }
            else
            {
                StopWithNotice(msg);
            }

            return StepStatus.Done;
        }

        _queue.Enqueue("打开任务板", OpenBoard);
        foreach (var kind in MissionSelector.CheckOrder(_selection, _pool))
        {
            var k = kind;
            if (k == MissionTypeKind.DroneSearch)
                _queue.Enqueue("无人机搜索", DroneSearchFromPicker);
            else
                _queue.Enqueue($"检查{KindName(k)}任务", () => CheckType(k));
        }

        _queue.Enqueue("寻找重抽目标", Reroll);
        return StepStatus.Done;
    }

    public static string KindName(MissionTypeKind k) => k switch
    {
        MissionTypeKind.Critical => "紧急",
        MissionTypeKind.Provisional => "临时",
        MissionTypeKind.Standard => "标准",
        MissionTypeKind.Master => "工具精通",
        _ => "无人机搜索",
    };

    private StepStatus OpenBoard()
    {
        if (_game.AddonReady("Talk"))
        {
            if (_throttle.Ready("talk", 500) && Live("推进对话"))
                _game.AdvanceTalk();
            return StepStatus.Pending;
        }

        if (_game.MissionAgentActive)
        {
            EnsureBasicPage();
            if (_selection != null && _pool != null && MissionSelector.ShouldWaitForSpecial(_selection, _pool))
                return StepStatus.Done;
        }

        if (_game.AddonReady(MissionBoardAddon))
            return StepStatus.Done;
        _game.ClearBoards();
        if (_game.AddonReady(Hud) && _throttle.Ready("hud-board", 500) && Live("打开任务板"))
            _game.ClickButton(Hud, HudMissionButton);
        return StepStatus.Pending;
    }

    /// <summary>Weather/critical boards refresh only on the basic tab: select the job and tab 0, and click the basic tab.</summary>
    private void EnsureBasicPage()
    {
        if (!LiveEnabled)
            return;
        if (_game.MissionAgentActive)
            _game.SetBoardJob(SelectedJob, 0);
        if (_game.AddonReady(MissionBoardAddon) && _game.MissionBoardTab() != 0 && _throttle.EveryFrames("basic-tab", 8))
            _game.ClickButton(MissionBoardAddon, BoardBasicTabButton);
    }

    private StepStatus CheckType(MissionTypeKind kind)
    {
        if (_pool == null || _selection == null)
            return StepStatus.Done;
        if (!_game.MissionAgentActive && !_game.AddonReady(MissionBoardAddon))
        {
            _tabVisit = false;
            _queue.Insert("打开任务板", OpenBoard);
            return StepStatus.Pending;
        }

        // Setting the job also sets tab 0, so it must not run against the tab clicks of a visit.
        var starting = !_tabVisit;
        if (!LiveEnabled || ((starting || _game.BoardJob != SelectedJob) && !_game.SetBoardJob(SelectedJob, 0)))
        {
            if (_throttle.Ready("board-job", 2000))
                _log.Warn("切换任务板职业页失败，下一帧重试。");
            return StepStatus.Pending;
        }

        _tabVisit = true;
        if (starting)
            return StepStatus.Pending;

        // Every list is read off the board window (the agent list calls crash the CN client), so
        // the tabs this check needs are shown once each: research mode picks from every board in
        // its first check. A tab that does not come up (no red alert: no critical tab) is given
        // up after a few clicks and counts as empty.
        if (!VisitBoardTabs(kind))
            return StepStatus.Pending;
        _tabVisit = false;
        var boards = FittingBoards(includeMaster: kind == MissionTypeKind.Master, out var dropped);
        if (SelectionMode == RunMode.Research || kind is MissionTypeKind.Provisional or MissionTypeKind.Critical)
            _log.Info($"任务板：基础 {boards.Basic.Count}，临时 {boards.Provisional.Count}，紧急 {boards.Critical.Count}（从任务板界面读取{(dropped > 0 ? $"，剔除分页不符 {dropped}" : string.Empty)}）。");

        if (SelectionMode == RunMode.Research)
            RequestCraftProofs(_pool, _selection, boards);
        var result = MissionSelector.Select(kind, _pool, _selection, boards);
        switch (result.Kind)
        {
            case SelectionKind.Accept:
                if (result.Message is { Length: > 0 } ranking)
                    _log.Info(ranking);
                BeginAccept(result.MissionId, reroll: false);
                return StepStatus.Done;
            case SelectionKind.Stop:
                StopWithNotice(result.Message!);
                return StepStatus.Done;
            default:
                return StepStatus.Done;
        }
    }

    /// <summary>Has the crafter prove, between crafts, which quality the missions on the board allow.</summary>
    private void RequestCraftProofs(CandidatePool pool, SelectionInput input, MissionBoards boards)
    {
        if (!CosmicJobs.IsCrafter(_game.JobId) || _game.JobId != SelectedJob)
            return;
        var requests = new List<CraftProofRequest>();
        foreach (var m in MissionSelector.ResearchProofCandidates(pool, input, boards))
        {
            foreach (var recipe in m.Products.Concat(m.PreCrafts))
                requests.Add(new(recipe.RecipeId, recipe.ItemId, QualityTargets(m, recipe)));
        }

        _crafter.RequestProofs(requests);
    }

    private const int MasterTab = 3;

    private static int BoardTabOf(MissionInfo m) => m.IsMaster ? MasterTab : m.IsCritical ? 2 : m.IsProvisional ? 1 : 0;

    /// <summary>Whether a mission can be on that tab; ids the catalog does not know fit none.</summary>
    private bool FitsTab(ushort id, int tab)
        => Catalog.Get(id) is { } m && tab switch
        {
            1 => m.IsProvisional,
            2 => m.IsCritical,
            3 => m.IsMaster,
            _ => !m.IsProvisional && !m.IsCritical && !m.IsMaster,
        };

    private static HashSet<ushort> TabList(MissionBoards boards, int tab) => tab switch
    {
        1 => boards.Provisional,
        2 => boards.Critical,
        3 => boards.Master,
        _ => boards.Basic,
    };

    /// <summary>The recent lists without ids that do not belong on their tab (a stale list under a new tab index).</summary>
    private MissionBoards FittingBoards(bool includeMaster, out int dropped)
    {
        var raw = _game.ReadBoards(includeMaster);
        var misfits = 0;
        IEnumerable<ushort> Fit(int tab)
        {
            if (_game.BoardTabAgeMs(tab) > BoardTabMaxAgeMs)
                return [];
            var list = TabList(raw, tab);
            var fit = list.Where(id => FitsTab(id, tab)).ToList();
            misfits += list.Count - fit.Count;
            return fit;
        }

        var boards = new MissionBoards(Fit(0), Fit(1), Fit(2), Fit(3));
        dropped = misfits;
        return boards;
    }

    /// <summary>A recent list is recorded for the tab; one made only of misfits is another tab's.</summary>
    private bool BoardTabListed(int tab)
    {
        if (_game.BoardTabAgeMs(tab) > BoardTabMaxAgeMs)
            return false;
        var list = TabList(_game.ReadBoards(includeMaster: tab == 3), tab);
        return list.Count == 0 || list.Any(id => FitsTab(id, tab));
    }

    /// <summary>
    /// True when the tab's list is recorded (or the tab was given up); otherwise clicks the tab. Once
    /// the window shows the tab it only waits: more clicks could reload the list it waits for.
    /// </summary>
    private bool BoardTabReady(int tab, bool mustShow)
    {
        if (BoardTabListed(tab) && (!mustShow || _game.MissionBoardTab() == tab))
            return true;
        if (tab == MasterTab && _masterTabMissing)
            return true;
        if (_boardTabTries[tab] >= BoardTabTries)
        {
            if (tab == MasterTab && _game.MissionBoardTab() != tab)
            {
                _masterTabMissing = true;
                _log.Info("任务板没有工具精通分页，本次运行不再查看。");
            }

            return true;
        }

        if (_throttle.Ready("board-tab", BoardTabTryMs) && Live("切换任务板分页"))
        {
            _boardTabTries[tab]++;
            if (_game.MissionBoardTab() != tab)
                _game.ClickButton(MissionBoardAddon, BoardBasicTabButton + (uint)tab);
        }

        return false;
    }

    /// <summary>True when every tab <paramref name="kind"/> needs was seen recently; otherwise clicks the next one.</summary>
    private bool VisitBoardTabs(MissionTypeKind kind)
    {
        if (!_game.AddonReady(MissionBoardAddon))
            return true;
        ReadOnlySpan<int> tabs = SelectionMode == RunMode.Research
            ? [1, 2, 0]
            : kind switch
            {
                MissionTypeKind.Provisional => [1, 0],
                MissionTypeKind.Critical => [2, 0],
                MissionTypeKind.Master => [MasterTab, 0],
                _ => [0],
            };
        foreach (var tab in tabs)
        {
            if (!BoardTabReady(tab, mustShow: tab == 0))
                return false;
        }

        return true;
    }

    private StepStatus Reroll()
    {
        if (_pool == null || _selection == null)
            return StepStatus.Done;

        if (MissionSelector.ShouldWaitForSpecial(_selection, _pool))
        {
            EnsureBasicPage();
            _waitSpecialSince = _clock.UtcNow;
            SetState(CosmicState.WaitSpecial);
            return StepStatus.Done;
        }

        if (!_game.AddonReady(MissionBoardAddon))
        {
            _queue.Insert("打开任务板", OpenBoard);
            return StepStatus.Pending;
        }

        var visible = _game.VisibleMissions();
        if (visible.Count > 0 && Catalog.Get(visible[0].Id) is { } first && (first.IsProvisional || first.IsCritical))
        {
            if (_throttle.EveryFrames("reroll-basic", 8) && Live("切回基础页"))
                _game.ClickButton(MissionBoardAddon, BoardBasicTabButton);
            return StepStatus.Pending;
        }

        var now = _clock.UtcNow;
        var seen = new List<MissionInfo>();
        foreach (var v in visible)
        {
            if (Catalog.Get(v.Id) is not { } m)
                continue;
            _sightings.Seen(m.Id, now);
            seen.Add(m);
        }

        if (_pool.StandardCount == 0)
        {
            // Nothing standard to reroll for: poll the special boards again after a short pause.
            _queue.Clear();
            _queue.EnqueueDelay("等待特殊任务刷新", TimeSpan.FromSeconds(3));
            return StepStatus.Done;
        }

        var pick = RerollPlanner.Choose(seen, _pool, SelectionMode, _lastAbandonedRank, id => _sightings.Get(id, now), _game.JobLevel, _rng);
        if (pick is not { } p)
        {
            // Nothing to reroll: retry the whole selection after a pause instead of every frame.
            _queue.Clear();
            _queue.EnqueueDelay("等待任务板刷新", TimeSpan.FromSeconds(2));
            return StepStatus.Done;
        }

        _lastAbandonedRank = p.AbandonedRank;
        BeginAccept(p.MissionId, reroll: true);
        return StepStatus.Done;
    }

    private void PlanWaitSpecial()
    {
        _queue.Enqueue("等待特殊任务", () =>
        {
            if (_clock.UtcNow - _waitSpecialSince < TimeSpan.FromSeconds(15))
                return StepStatus.Pending;
            EnsureBasicPage();
            SetState(_loop == null ? CosmicState.PickMission : CosmicState.StartCheck);
            return StepStatus.Done;
        });
    }

    // ---------------------------------------------------------------- accept

    private void BeginAccept(ushort missionId, bool reroll)
    {
        _queue.Clear();
        _acceptTarget = missionId;
        _rerollTarget = reroll ? missionId : (ushort)0;
        _acceptMisses = 0;
        Array.Clear(_boardTabTries);
        _tabVisit = false;
        _dualBoardSet = false;
        _fishArrival = null;
        _loopInitiatedAt = null;
        _approachTarget = null;
        var mission = Catalog.Get(missionId);
        if (mission == null)
            return;

        if (!reroll && Effective.AutoExtractMateria && !CosmicJobs.IsCrafter(_game.JobId) && _game.SpiritbondReady
            && _game.IsUnlocked(UnlockKind.MateriaExtraction) && mission.Rank < 6)
            _queue.Enqueue("接取前精炼", ExtractOnce);

        // Fisher missions must be reached before accepting: the mission timer starts on
        // accept, and the fish loop has to cast at the mission water (user report
        // 2026-12-31: a reroll accepted a fishing mission far from the spot, then the
        // pre-accept travel timed out on the re-pick). Other kinds travel in their loop.
        if (!reroll || (mission.HasFisherJob && !mission.HasCrafterJob))
            _queue.Enqueue("前往任务地点", () =>
            {
                var result = MoveForMission(mission);
                if (result == StepStatus.Done && (mission.HasLandGatherJob || mission.HasFisherJob))
                    EndGatherTravel();
                return result;
            }, TimeSpan.FromMinutes(10));
        _queue.Enqueue("切换职业", () => SwitchJobStep(mission.FirstJob, 500));
        if (!reroll && mission.HasFisherJob && !mission.HasCrafterJob)
            _queue.Enqueue("钓位站稳与朝向", () => PrepareFishingArrival(mission));
        if (Config.Safety.AcceptDelay && Config.Safety.AcceptDelayMs > 0)
            _queue.EnqueueDelay("接任务延迟", TimeSpan.FromMilliseconds(Config.Safety.AcceptDelayMs));
        _queue.Enqueue("接取任务", () => Accept(mission, reroll));
    }

    /// <summary>Longest wait for a job switch, and for a prompt in its way that is not its to answer.</summary>
    internal static readonly TimeSpan JobSwitchLimit = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan ForeignPromptLimit = TimeSpan.FromSeconds(30);

    private (byte Job, DateTime Since, DateTime Seen) _jobSwitch;
    private DateTime? _foreignPromptSince;
    private string? _jobSwitchDetail;

    private void ResetJobSwitch()
    {
        _jobSwitch = default;
        _foreignPromptSince = null;
        _jobSwitchDetail = null;
    }

    private StepStatus SwitchJobStep(byte job, int throttleMs)
    {
        if (_game.JobId == job)
        {
            ResetJobSwitch();
            return StepStatus.Done;
        }

        var now = _clock.UtcNow;
        if (_jobSwitch.Job != job || now - _jobSwitch.Seen > TimeSpan.FromSeconds(10))
        {
            ResetJobSwitch();
            _jobSwitch = (job, now, now);
        }

        _jobSwitch.Seen = now;

        // A gearset with a missing main hand asks for confirmation first. Any other prompt is not
        // this step's to answer: wait until it is gone, then give up.
        if (_game.AddonReady(SelectYesnoAddon))
        {
            var text = _game.ReadAddonString(SelectYesnoAddon, 0);
            if (!Ruri.Core.Automation.GearsetReplacePrompt.Matches(text))
            {
                _foreignPromptSince ??= now;
                if (now - _foreignPromptSince > ForeignPromptLimit)
                    StopWithNotice($"切换职业时有一个与换装无关的确认框一直没有关闭，已停止：{text}");
                else if (_throttle.Ready("gearset-foreign", 5000))
                    _log.Warn($"切换职业时出现了与换装无关的确认框，未作回答，等待它关闭：{text}");
                return StepStatus.Pending;
            }

            // For a while after a gear set change the plugin-wide handler answers this one;
            // a second answer could land on whatever opens next.
            if (!_game.GearsetPromptHandled && _throttle.Ready("gearset-yes", 2000) && Live("确认换装"))
                _game.SelectYesno(true);
        }
        else
        {
            _foreignPromptSince = null;
            if (!_game.IsBusy && _throttle.Ready("switch-job", throttleMs) && Live("切换职业") && !_game.EquipJob(job, out var detail))
            {
                _jobSwitchDetail = detail;
                if (_throttle.Ready("gearset-log", 3000))
                    _log.Warn(detail);
            }
        }

        if (now - _jobSwitch.Since > JobSwitchLimit)
            StopWithNotice($"{JobSwitchLimit.TotalSeconds:0} 秒没能切换到{CosmicJobs.Name(job)}，已停止{(_jobSwitchDetail is { Length: > 0 } why ? $"：{why}" : "。")}");
        return StepStatus.Pending;
    }

    private DateTime? _fishArrival;

    private StepStatus PrepareFishingArrival(MissionInfo m)
    {
        if (_game.CurrentMissionId != 0) return StepStatus.Done;
        if (_game.Condition(CosmicCondition.Mounted))
        {
            if (_throttle.Ready("dismount", 1000) && Live("下坐骑"))
                _game.UseGeneralAction(DismountGeneralAction);
            return StepStatus.Pending;
        }
        if (_game.IsMoving || _game.IsBusy || _game.Condition(CosmicCondition.Jumping))
        {
            _fishArrival = null;
            return StepStatus.Pending;
        }
        _fishArrival ??= _clock.UtcNow;
        var elapsed = _clock.UtcNow - _fishArrival.Value;
        if (elapsed < TimeSpan.FromMilliseconds(600)) return StepStatus.Pending;
        // The mission supplies its bait on acceptance, so check geometry before the action status.
        if (_game.CanCast() || elapsed >= TimeSpan.FromSeconds(3))
            return StepStatus.Done;
        if (!_throttle.Ready("fish-arrival-face", 400)) return StepStatus.Pending;
        if (_game.FindCastableHeading(out var heading))
        {
            if (Live("接取前面向水面")) _game.FaceHeading(heading);
        }
        else if (FishingSpots.Get(m.GatherMarkerId) is { } area && area.Territory == m.TerritoryId
            && area.Spots.FirstOrDefault(s => Vector3.Distance(s.Stand.V, _game.Position) <= 3) is { } spot
            && Live("接取前转向钓位"))
            _game.FaceHeading(spot.Heading);
        return StepStatus.Pending;
    }

    private DateTime? _loopInitiatedAt;

    private StepStatus Accept(MissionInfo mission, bool reroll)
    {
        if (_game.CurrentMissionId != 0)
        {
            _acceptMisses = 0;
            _game.ClearBoards();
            _nodes.Reset();
            _skillUses.Reset();
            _gatherProfileWaitDone = false;
            _confirmedProducts.Clear();
            _pendingProductCount = 0;
            _collectableItem = 0;
            _craftAimed = false;
            _craftTopTarget = true;
            _outOfMaterialsSince = null;
            if (reroll)
            {
                _forcedAbandon = true;
                SetState(CosmicState.Abandon);
            }
            else
            {
                _missionStart = _clock.UtcNow;
                SetState(CosmicState.Execute);
            }

            return StepStatus.Done;
        }

        if (!_game.AddonReady(MissionBoardAddon))
        {
            _dualBoardSet = false;
            OpenBoard();
            return StepStatus.Pending;
        }

        if (_loop != null && mission.RequiresLoopCheck)
        {
            if (_loopInitiatedAt is { } sent)
                return _clock.UtcNow - sent < TimeSpan.FromSeconds(6) ? StepStatus.Pending : LoopUnavailable(mission);
            if (OutsideLoopWindow(mission))
                return LoopUnavailable(mission);
        }

        // Only a mission that a currently fresh list shows is initiated; travel and the job switch
        // drop the lists the selection used, so its tab is read again.
        if (FittingBoards(includeMaster: mission.IsMaster, out _).Any(mission.Id))
        {
            if (_throttle.Ready("initiate", 1000) && Live("接取任务"))
            {
                if (!reroll && mission.HasFisherJob && !mission.HasCrafterJob
                    && _fisher is MissFisherRouter router && !router.BeforeAccept(mission))
                {
                    StopWithNotice("接取前 MF 已运行，保留现有会话。");
                    return StepStatus.Done;
                }
                if (_loop != null && mission.RequiresLoopCheck)
                    _loopInitiatedAt = _clock.UtcNow;
                _game.InitiateMission(mission.Id);
            }
            return StepStatus.Pending;
        }

        if (!BoardTabReady(BoardTabOf(mission), mustShow: false))
            return StepStatus.Pending;
        if (mission.IsDualClass && !_dualBoardSet && _game.BoardJob != mission.FirstJob && LiveEnabled)
        {
            _dualBoardSet = true;
            _game.SetBoardJob(mission.FirstJob, 0);
            Array.Clear(_boardTabTries);
            return StepStatus.Pending;
        }

        if (_throttle.EveryFrames("accept-miss", 8) && ++_acceptMisses >= 4)
        {
            _acceptMisses = 0;
            if (_loop != null)
                return LoopUnavailable(mission);
            _log.Warn($"任务板上没有找到 {mission}，重新选择。");
            SetState(CosmicState.PickMission);
            return StepStatus.Done;
        }

        return StepStatus.Pending;
    }

    // ---------------------------------------------------------------- pre-accept travel

    private Vector3? _approachTarget;

    private StepStatus MoveForMission(MissionInfo m)
    {
        if (_loop != null && OutsideLoopWindow(m))
        {
            EndGatherTravel();
            return LoopUnavailable(m);
        }
        if (m.HasFisherJob && _fisher is MissFisherRouter router && router.BlockReason(m) is { } reason)
        {
            StopWithNotice(reason);
            return StepStatus.Done;
        }
        if (!_nav.IsAvailable)
            return StepStatus.Done;
        var pos = _game.Position;
        if (m.IsCritical && !InCriticalZone(m, pos) && (m.HasLandGatherJob || m.HasFisherJob)
            && RedAlertNpcTravel(m, CriticalTarget(m)) is { } viaNpc)
            return viaNpc;

        if (m.HasLandGatherJob && !m.HasCrafterJob)
        {
            if (m.GatherMarkerId == 0 && !m.IsCritical)
            {
                // Same fail-closed contract as the fisher branch below: without route
                // data the mission would be accepted and only then handed to manual.
                Unsupported.Add(m.Id);
                _log.Info($"任务 {m} 没有采集区域数据，不再接取，重新选择。");
                _queue.Clear();
                SetState(CosmicState.PickMission);
                return StepStatus.Done;
            }

            if (InMissionCircle(m, pos) || InCriticalZone(m, pos))
                return StepStatus.Done;
            var route = Routes.Get(m.GatherMarkerId);
            if (route is { HasNodes: true })
            {
                if (route.Nodes!.Any(n => Vector3.Distance(n.Position.V, pos) <= 5))
                    return StepStatus.Done;
                _approachTarget ??= SectorGeometry.Stance(route.Nodes![0], pos, Config.Gathering.SectorRange, _rng);
                return TravelTo(_approachTarget.Value, 3.5f, inMission: false, reference: route.Nodes![0].Position.V);
            }

            // No route yet: walk into the marker circle; nodes are learned on arrival.
            return TravelTo(MarkerPoint(m), Math.Max(5, m.MarkerRadius * 0.5f), inMission: false);
        }

        if (m.HasFisherJob && !m.HasCrafterJob)
        {
            if (m.GatherMarkerId == 0 && !m.IsCritical)
            {
                // Fail closed: do not walk on into the job switch and the accept — an
                // accepted mission without spot data would only be handed to manual mode
                // after its timer already started (user report 2026-12-31).
                Unsupported.Add(m.Id);
                _log.Info($"任务 {m} 没有钓鱼区域数据，不再接取，重新选择。");
                _queue.Clear();
                SetState(CosmicState.PickMission);
                return StepStatus.Done;
            }

            if (FishingSpotStore.Personal(Config, m) is { } personal)
                return Vector3.Distance(personal.Position, pos) <= 1 ? StepStatus.Done : TravelTo(personal.Position, 1, inMission: false);
            if (InCriticalZone(m, pos))
                return StepStatus.Done;
            var area = FishingSpots.Get(m.GatherMarkerId);
            if (area is { Spots.Count: > 0 } && area.Territory == m.TerritoryId)
            {
                if (area.Spots.Any(s => Vector3.Distance(s.Stand.V, pos) <= 1))
                    return StepStatus.Done;
                _approachTarget ??= area.Spots.MinBy(s => Vector3.DistanceSquared(s.Stand.V, pos))!.Stand.V;
                return TravelTo(_approachTarget.Value, 1, inMission: false);
            }

            return InMissionCircle(m, pos) ? StepStatus.Done : TravelTo(MarkerPoint(m), Math.Max(5, m.MarkerRadius * 0.6f), inMission: false);
        }

        if (m.HasCrafterJob && !m.IsDualClass && Config.Movement.PersonalReturnPoint && !m.IsCritical
            && Config.Movement.CraftPoints.TryGetValue((ushort)_game.TerritoryId, out var point))
            return Vector3.Distance(point.Position, pos) <= 1 ? StepStatus.Done : TravelTo(point.Position, 1, inMission: false);

        return StepStatus.Done;
    }

    private Vector3 MarkerPoint(MissionInfo m)
    {
        var y = _game.Position.Y;
        var guess = new Vector3(m.MarkerX, y, m.MarkerZ);
        return _nav.NearestPoint(guess, Math.Max(5, m.MarkerRadius), 50) ?? guess;
    }

    private static bool InMissionCircle(MissionInfo m, Vector3 pos)
        => m.MarkerRadius > 0 && Dist2D(pos, m.MarkerX, m.MarkerZ) <= m.MarkerRadius;

    /// <summary>Inside the marker circle + 25, or within max(radius + 25, 75) of the recorded red alert spot.</summary>
    private bool InCriticalZone(MissionInfo m, Vector3 pos)
    {
        if (!m.IsCritical)
            return false;
        if (m.MarkerRadius > 0 && Dist2D(pos, m.MarkerX, m.MarkerZ) <= m.MarkerRadius + 25)
            return true;
        return CriticalSpotOf(m) is { } spot && Dist2D(pos, spot.Position.X, spot.Position.Z) <= Math.Max(m.MarkerRadius + 25, 75);
    }

    /// <summary>Where to go for a critical mission: the recorded spot when known, else the marker centre.</summary>
    private Vector3 CriticalTarget(MissionInfo m) => CriticalSpotOf(m)?.Position ?? MarkerPoint(m);
}
