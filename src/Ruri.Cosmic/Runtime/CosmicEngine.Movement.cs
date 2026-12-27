using System.Numerics;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const uint JumpGeneralAction = 2;
    private const uint MountRouletteGeneralAction = 9;
    private const uint DismountGeneralAction = 23;
    private const string TelepotAddon = "TelepotTown";

    private Vector3 _stuckSample;
    private DateTime _stuckSince = DateTime.MinValue;
    private DateTime _navStartedAt = DateTime.MinValue;
    private Vector3? _navTarget;

    /// <summary>Debug drawing: last navigation target and the cached node stance (if any).</summary>
    public Vector3? DebugNavTarget => _nav.IsRunning ? _navTarget : null;

    public Vector3? DebugStance => _stance;
    private bool _jumpedForStuck;
    private TravelPlan? _plan;

    /// <summary>Log of navigation requests for the log page (time, from, to, distance).</summary>
    public List<(DateTime At, Vector3 From, Vector3 To, float Distance)> NavigationLog { get; } = [];

    private sealed class TravelPlan
    {
        public Vector3 Target;
        public PathKind Kind = PathKind.Direct;
        public Aethernet? From;
        public Aethernet? To;
        public int Phase;
        public bool Decided;
        public readonly Dictionary<string, float?> Lengths = [];
        public DateTime? DelayUntil;
        public int DelaysDone;
    }

    /// <summary>
    /// Travel towards <paramref name="target"/>; Done when within <paramref name="arrive"/> of the target
    /// (or of <paramref name="reference"/> when given). Fails closed when vnavmesh is missing.
    /// Long trips (pre-accept) consider aethernet shards and Stellar Return.
    /// </summary>
    private StepStatus TravelTo(Vector3 target, float arrive, bool inMission, Vector3? reference = null, bool keepMounted = false, bool allowShortcuts = true)
    {
        if (!_nav.IsAvailable)
        {
            StopWithNotice("没有安装或启用寻路插件（Navex 或 vnavmesh），无法寻路，已停止。");
            return StepStatus.Pending;
        }

        if (!_nav.IsReady)
        {
            if (_throttle.Ready("nav-build", 3000))
                _log.Info($"导航网格构建中：{_nav.BuildProgress:P0}");
            return StepStatus.Pending;
        }

        if (_game.AddonReady("ShopExchangeCurrency") && _throttle.Ready("close-shop", 500) && LiveEnabled)
            _game.Callback("ShopExchangeCurrency", true, -1);

        if (_game.Condition(CosmicCondition.Cosmoliner))
        {
            if (_nav.IsRunning)
                _nav.Stop();
            return StepStatus.Pending;
        }

        var pos = _game.Position;
        var refPoint = reference ?? target;
        var dist = Vector3.Distance(pos, refPoint);

        if (allowShortcuts && !inMission && dist > 150 && Moon is { } moon)
        {
            var planned = RunTravelPlan(moon, target, arrive, reference);
            if (planned != null)
                return planned.Value;
        }

        return WalkTo(target, arrive, inMission, reference, keepMounted);
    }

    private StepStatus WalkTo(Vector3 target, float arrive, bool inMission, Vector3? reference = null, bool keepMounted = false)
    {
        var pos = _game.Position;
        var dist = Vector3.Distance(pos, reference ?? target);
        var mounted = _game.Condition(CosmicCondition.Mounted);

        if (_nav.IsRunning)
        {
            if (_jumpedForStuck && !_game.Condition(CosmicCondition.Jumping))
            {
                _jumpedForStuck = false;
                _nav.Stop();
                return StepStatus.Pending;
            }

            if (StuckCheck(pos))
                return StepStatus.Pending;

            var canMount = inMission ? Config.Movement.MountInMission : Config.Movement.MountOutsideMission;
            if (!mounted && canMount && dist > Config.Movement.MountDistance && !_game.IsBusy && _throttle.Ready("mount", 1500) && Live("上坐骑"))
                Mount();
            if (mounted && !keepMounted && dist <= Config.Movement.DismountDistance && _throttle.Ready("dismount", 1000) && Live("下坐骑"))
                _game.UseGeneralAction(DismountGeneralAction);
            if (dist <= arrive)
            {
                _nav.Stop();
                return mounted && !keepMounted ? StepStatus.Pending : StepStatus.Done;
            }

            return StepStatus.Pending;
        }

        if (_game.Condition(CosmicCondition.Jumping))
            return StepStatus.Pending;

        if (dist <= arrive)
        {
            if (mounted && !keepMounted)
            {
                if (_throttle.Ready("dismount", 1000) && Live("下坐骑"))
                    _game.UseGeneralAction(DismountGeneralAction);
                return StepStatus.Pending;
            }

            return StepStatus.Done;
        }

        if (_throttle.Ready("nav-start", 1000) && Live("寻路"))
        {
            _nav.SetTolerance(0.25f);
            if (reference != null ? _nav.MoveTo(target) : _nav.MoveCloseTo(target, Math.Max(0.5f, arrive * 0.8f)))
            {
                _navStartedAt = _clock.UtcNow;
                _navTarget = target;
                _stuckSample = pos;
                _stuckSince = _clock.UtcNow;
                NavigationLog.Add((_clock.UtcNow, pos, target, Vector3.Distance(pos, target)));
                if (NavigationLog.Count > 200)
                    NavigationLog.RemoveAt(0);
            }
        }

        return StepStatus.Pending;
    }

    private void Mount()
    {
        var mountId = Effective.MountId;
        if (mountId != 0 && _game.UseMount(mountId))
            return;
        _game.UseGeneralAction(MountRouletteGeneralAction);
    }

    /// <summary>Stuck: moved ≤ 1 y for the configured time while navigating long enough → jump or re-path.</summary>
    private bool StuckCheck(Vector3 pos)
    {
        var mv = Config.Movement;
        if (!mv.StuckDetection || !_throttle.Ready("stuck-sample", 500))
            return false;
        if (Vector3.Distance(pos, _stuckSample) > 1.0f)
        {
            _stuckSample = pos;
            _stuckSince = _clock.UtcNow;
            return false;
        }

        var limit = TimeSpan.FromMilliseconds(Math.Clamp(mv.StuckMs, 500, 3000));
        if (_clock.UtcNow - _stuckSince < limit || _clock.UtcNow - _navStartedAt < limit)
            return false;
        _stuckSince = _clock.UtcNow;
        if (!mv.StuckJump)
        {
            _log.Info("卡住了，重新寻路。");
            _nav.Stop();
            _stance = null;
            return true;
        }

        if (Live("跳跃脱困"))
        {
            _log.Info("卡住了，跳跃。");
            _game.UseGeneralAction(JumpGeneralAction);
            _jumpedForStuck = true;
        }

        return true;
    }

    // ---------------------------------------------------------------- shortcuts (aethernet / stellar return)

    private Aethernet? NearestUnlocked(MoonInfo moon, Vector3 p)
        => moon.Aethernets.Where(a => _game.IsAethernetUnlocked(a.WksAetheryteRow))
            .OrderBy(a => Vector3.Distance(a.Position, p)).FirstOrDefault();

    private float? Len(TravelPlan plan, string key, Vector3 a, Vector3 b)
    {
        if (plan.Lengths.TryGetValue(key, out var v) && v != null)
            return v;
        var l = _nav.PathLength(a, b);
        plan.Lengths[key] = l;
        return l;
    }

    private StepStatus? RunTravelPlan(MoonInfo moon, Vector3 target, float arrive, Vector3? reference)
    {
        if (_plan == null || Vector3.Distance(_plan.Target, target) > 5)
            _plan = new TravelPlan { Target = target };
        var plan = _plan;
        var pos = _game.Position;
        var mv = Config.Movement;

        if (!plan.Decided)
        {
            var options = new List<PathOption>();
            var direct = Len(plan, "direct", pos, target);
            if (direct == null)
                return StepStatus.Pending;
            options.Add(new PathOption(PathKind.Direct, direct.Value > 0 ? direct.Value : Vector3.Distance(pos, target) * 1.3f));

            var from = NearestUnlocked(moon, pos);
            var to = NearestUnlocked(moon, target);
            if (mv.UseAethernet && from != null && to != null && from.Index != to.Index)
            {
                var a = Len(plan, "a1", pos, from.StandPoint);
                var b = Len(plan, "a2", to.StandPoint, target);
                if (a == null || b == null)
                    return StepStatus.Pending;
                if (a > 0 && b > 0)
                    options.Add(new PathOption(PathKind.Aethernet, a.Value + b.Value, from, to));
            }

            if (mv.UseHubReturn && !mv.AvoidHubReturn && Vector3.Distance(pos, moon.HubCenter) > mv.HubReturnDistance)
            {
                var h = Len(plan, "h1", moon.HubCenter, target);
                if (h == null)
                    return StepStatus.Pending;
                if (h > 0)
                    options.Add(new PathOption(PathKind.HubThenDirect, h.Value * 1.2f));
                var hubAeth = NearestUnlocked(moon, moon.HubCenter);
                if (mv.UseAethernet && hubAeth != null && to != null && hubAeth.Index != to.Index)
                {
                    var h1 = Len(plan, "h2", moon.HubCenter, hubAeth.StandPoint);
                    var h2 = Len(plan, "a2", to.StandPoint, target);
                    if (h1 == null || h2 == null)
                        return StepStatus.Pending;
                    if (h1 > 0 && h2 > 0)
                        options.Add(new PathOption(PathKind.HubThenAethernet, h1.Value + h2.Value, hubAeth, to));
                }
            }

            var best = PathPlanner.Best(options, mv) ?? options[0];
            plan.Kind = best.Kind;
            plan.From = best.From;
            plan.To = best.To;
            plan.Decided = true;
            if (best.Kind != PathKind.Direct)
                _log.Info($"路线：{best.Kind}（估算 {best.Length:0} y）");
        }

        switch (plan.Kind)
        {
            case PathKind.Direct:
                return null;
            case PathKind.Aethernet:
                return AethernetPhases(plan, target, arrive, reference, startPhase: 0);
            case PathKind.HubThenDirect:
                if (plan.Phase == 0)
                {
                    if (!StellarReturn(moon))
                        return StepStatus.Pending;
                    plan.Phase = 10;
                }

                return null;
            case PathKind.HubThenAethernet:
                if (plan.Phase == 0)
                {
                    if (!StellarReturn(moon))
                        return StepStatus.Pending;
                    plan.Phase = 1;
                }

                return AethernetPhases(plan, target, arrive, reference, startPhase: 1);
            default:
                return null;
        }
    }

    /// <summary>Stellar Return (duty action 1 / GeneralAction 26); true once near the hub with the screen ready.</summary>
    private bool StellarReturn(MoonInfo moon)
    {
        if (Vector3.Distance(_game.Position, moon.HubCenter) < Config.Movement.HubReturnDistance && _game.ScreenReady && !_game.IsBusy)
            return true;
        if (!_game.IsBusy && _game.ScreenReady && _throttle.Ready("stellar-return", 3000) && Live("星际返回"))
            _game.UseGeneralAction(CosmicGatherActions.DutyActionSlot1);
        return false;
    }

    private StepStatus? AethernetPhases(TravelPlan plan, Vector3 target, float arrive, Vector3? reference, int startPhase)
    {
        if (plan.From == null || plan.To == null)
            return null;
        var pos = _game.Position;
        if (plan.Phase <= startPhase)
            plan.Phase = startPhase == 0 ? 1 : startPhase;

        switch (plan.Phase)
        {
            case 1:
                if (Vector3.Distance(pos, plan.From.Position) >= 5)
                    return WalkTo(plan.From.StandPoint, 2, inMission: false);
                plan.Phase = 2;
                return StepStatus.Pending;
            case 2:
                if (Config.Movement.RandomTravelDelay && plan.DelaysDone < 2)
                {
                    plan.DelayUntil ??= _clock.UtcNow + TimeSpan.FromSeconds(2 + _rng.NextDouble() * 4);
                    if (_clock.UtcNow < plan.DelayUntil)
                        return StepStatus.Pending;
                    plan.DelayUntil = null;
                    plan.DelaysDone++;
                    return StepStatus.Pending;
                }

                if (Vector3.Distance(pos, plan.To.Position) < 10 && _game.ScreenReady)
                {
                    plan.Phase = 3;
                    return StepStatus.Pending;
                }

                if (_game.AddonReady(TelepotAddon))
                {
                    if (_throttle.Ready("telepot", 100) && Live("星内传送"))
                        _game.Callback(TelepotAddon, true, 11, plan.To.Index);
                    return StepStatus.Pending;
                }

                if (_game.Condition(CosmicCondition.Mounted))
                {
                    if (_throttle.Ready("dismount", 1000) && Live("下坐骑"))
                        _game.UseGeneralAction(DismountGeneralAction);
                    return StepStatus.Pending;
                }

                if (!_game.IsBusy && _game.FindNearest([plan.From.BaseId], ObjectKindFilter.EventObject) is { } shard
                    && _throttle.Ready("shard-interact", 1000) && Live("交互以太之光"))
                    _game.Interact(shard.ObjectId);
                return StepStatus.Pending;
            case 3:
                if (!_game.Condition(CosmicCondition.Mounted) && Config.Movement.MountOutsideMission && !_game.IsBusy
                    && Vector3.Distance(pos, reference ?? target) > Config.Movement.MountDistance)
                {
                    if (_throttle.Ready("mount", 1500) && Live("上坐骑"))
                        Mount();
                    if (!_throttle.Ready("mount-wait", 3000))
                        return StepStatus.Pending;
                }

                plan.Phase = 10;
                return null;
            default:
                return null;
        }
    }

    // ---------------------------------------------------------------- red alert NPC teleport (optional)

    private sealed class RedAlertTrip
    {
        public ushort MissionId;
        public bool Decided;
        public bool UseHub;
        public bool UseNpc;
        public int Phase;
        public int MenuMisses;
        public DateTime PhaseSince;
        public readonly Dictionary<string, float?> Lengths = [];
    }

    private RedAlertTrip? _redTrip;

    /// <summary>
    /// Critical missions: optionally take Lefleda's teleport. The menu entry is chosen by the job
    /// names in its text (the client's emergency teleport texts name the jobs). Returns null when the
    /// caller should simply walk.
    /// </summary>
    private StepStatus? RedAlertNpcTravel(MissionInfo m, Vector3 zone)
    {
        var mv = Config.Movement;
        if (!m.IsCritical || !mv.UseRedAlertNpc || Moon is not { } moon || moon.Npc(HubNpcKind.RedAlert) is not { } npc)
            return null;
        if (_redTrip == null || _redTrip.MissionId != m.Id)
            _redTrip = new RedAlertTrip { MissionId = m.Id, PhaseSince = _clock.UtcNow };
        var trip = _redTrip;
        var pos = _game.Position;

        if (!trip.Decided)
        {
            float? L(string key, Vector3 a, Vector3 b)
            {
                if (trip.Lengths.TryGetValue(key, out var v) && v != null)
                    return v;
                return trip.Lengths[key] = _nav.PathLength(a, b);
            }

            var direct = L("direct", pos, zone);
            var viaNpc = L("npc", pos, npc.StandPoint);
            if (direct == null || viaNpc == null)
                return StepStatus.Pending;
            var directLen = direct > 0 ? direct.Value : Vector3.Distance(pos, zone) * 1.3f;
            var best = directLen;
            if (viaNpc > 0 && viaNpc.Value + 30 < best)
            {
                best = viaNpc.Value + 30;
                trip.UseNpc = true;
            }

            if (HubPlanner.HubReturnAllowed(mv) && Vector3.Distance(pos, moon.HubCenter) > mv.HubReturnDistance)
            {
                var hub = L("hub", moon.HubCenter, npc.StandPoint);
                if (hub == null)
                    return StepStatus.Pending;
                if (hub > 0 && hub.Value * 1.2f + 30 < best)
                {
                    trip.UseNpc = true;
                    trip.UseHub = true;
                }
            }

            trip.Decided = true;
            trip.Phase = trip.UseHub ? 0 : 1;
            if (trip.UseNpc)
                _log.Info($"红警任务 {m.Id}：通过红警 NPC 传送{(trip.UseHub ? "（先星际返回）" : string.Empty)}。");
        }

        if (!trip.UseNpc)
            return null;

        switch (trip.Phase)
        {
            case 0:
                if (StellarReturn(moon))
                    trip.Phase = 1;
                return StepStatus.Pending;
            case 1:
                if (TalkTo(npc, 5, SelectString) != StepStatus.Done)
                    return StepStatus.Pending;
                trip.Phase = 2;
                return StepStatus.Pending;
            case 2:
            {
                if (_game.AddonReady(SelectYesnoAddon) || _game.AddonReady("Talk"))
                {
                    trip.Phase = 3;
                    trip.PhaseSince = _clock.UtcNow;
                    return StepStatus.Pending;
                }

                if (!_game.AddonReady(SelectString) || !_throttle.Ready("redalert-menu", 600) || !Live("选择红警传送"))
                    return StepStatus.Pending;
                var names = m.Jobs.Select(CosmicJobs.Name).ToArray();
                if (_game.SelectMenuEntryByText(SelectString, t => t.Contains("任务地点") && names.Any(t.Contains)))
                    return StepStatus.Pending;
                if (++trip.MenuMisses >= 3 && CriticalSpotOf(m) is { } spot)
                {
                    // Recorded menu index as the fallback when the entry text does not name the job.
                    _game.SelectMenuEntry(SelectString, spot.NpcOptionIndex);
                    return StepStatus.Pending;
                }

                if (trip.MenuMisses >= 3)
                {
                    _log.Warn("红警 NPC 菜单里没有该任务职业的传送项，改为步行。");
                    _game.Callback(SelectString, true, -1);
                    trip.UseNpc = false;
                }

                return StepStatus.Pending;
            }

            default:
                if (_game.AddonReady(SelectYesnoAddon))
                {
                    if (_throttle.Ready("redalert-yes", 500) && Live("确认传送"))
                        _game.SelectYesno(true);
                    return StepStatus.Pending;
                }

                if (_game.AddonReady("Talk"))
                {
                    if (_throttle.Ready("talk", 250) && Live("推进对话"))
                        _game.AdvanceTalk();
                    return StepStatus.Pending;
                }

                var arrived = _game.ScreenReady && Dist2D(_game.Position, zone.X, zone.Z) <= Math.Max(75, m.MarkerRadius + 25);
                if (arrived || _clock.UtcNow - trip.PhaseSince > TimeSpan.FromSeconds(30))
                {
                    trip.UseNpc = false; // from here on just walk
                    return null;
                }

                return StepStatus.Pending;
        }
    }

    /// <summary>Walk to a hub NPC's stand point (random within 0.5 y); Done within <paramref name="reach"/> of the NPC.</summary>
    private StepStatus WalkToNpc(HubNpc npc, float reach)
    {
        if (Vector3.Distance(_game.Position, npc.Position) <= reach)
        {
            if (_nav.IsRunning)
                _nav.Stop();
            _npcStand = null;
            return _game.Condition(CosmicCondition.Mounted) ? DismountStep() : StepStatus.Done;
        }

        _npcStand ??= npc.StandPoint + RandomOffset(0.5f);
        TravelTo(_npcStand.Value, 0.5f, inMission: false, reference: npc.Position, allowShortcuts: false);
        return StepStatus.Pending;
    }

    private Vector3? _npcStand;

    private StepStatus DismountStep()
    {
        if (!_game.Condition(CosmicCondition.Mounted))
            return StepStatus.Done;
        if (_throttle.Ready("dismount", 1000) && Live("下坐骑"))
            _game.UseGeneralAction(DismountGeneralAction);
        return StepStatus.Pending;
    }
}
