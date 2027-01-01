using System.Numerics;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

/// <summary>Scheduler states (ruri's own set; there are no unscheduled states).</summary>
public enum CosmicState : byte
{
    Idle,
    StartCheck,
    PickMission,
    Execute,
    Abandon,
    ScoreCheck,
    Manual,
    WaitSpecial,
    Hub,
    SelfRepair,
    Lottery,
    Extract,
    DroneSearch,
    CraftLoop,
    GatherLoop,
    FishLoop,
    DualLoop,
    TurnIn,
}

public interface ICosmicLog
{
    void Debug(string message) { }
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>Optional effects around stopping (sound, NotificationMaster, plugin pauses).</summary>
public interface ICosmicSideEffects
{
    void PlayStopSound(float volume);
    void NotifyStopped(string message, bool focus, bool toast, bool flash);
    bool NotificationMasterAvailable { get; }
    void SetTextAdvancePaused(bool paused);
    void SetYesAlreadyPaused(bool paused);
    void SuspendPandora(bool includeCordial);
    void RestorePandora();
    bool StylistAvailable { get; }
}

public sealed class NullSideEffects : ICosmicSideEffects
{
    public void PlayStopSound(float volume) { }
    public void NotifyStopped(string message, bool focus, bool toast, bool flash) { }
    public bool NotificationMasterAvailable => false;
    public void SetTextAdvancePaused(bool paused) { }
    public void SetYesAlreadyPaused(bool paused) { }
    public void SuspendPandora(bool includeCordial) { }
    public void RestorePandora() { }
    public bool StylistAvailable => false;
}

/// <summary>
/// Cosmic exploration scheduler. One <see cref="Tick"/> per framework update: gates on the player
/// being on a cosmic planet, runs background helpers, and when the step queue is empty enqueues
/// the steps for the current state. State changes are "set state + clear queue".
/// Live behaviour stays off until the owner enables it (<see cref="LiveEnabled"/>).
/// </summary>
public sealed partial class CosmicEngine
{
    private readonly ICosmicGame _game;
    private readonly ICosmicNavigation _nav;
    private readonly ICosmicCrafter _crafter;
    private readonly ICosmicFisher _fisher;
    private readonly CosmicConfigStore _store;
    private readonly ICosmicClock _clock;
    private readonly ICosmicLog _log;
    private readonly ICosmicSideEffects _effects;
    private readonly StepQueue _queue;
    private readonly Throttles _throttle;
    private readonly Random _rng = new();
    private readonly Dictionary<ushort, CompletionState> _completion = [];

    public CosmicEngine(
        ICosmicGame game,
        ICosmicNavigation nav,
        ICosmicCrafter crafter,
        ICosmicFisher fisher,
        CosmicConfigStore store,
        MissionCatalog catalog,
        MissionScoreTable scores,
        RouteStore routes,
        FishingSpotStore fishingSpots,
        ICosmicClock clock,
        ICosmicLog log,
        ICosmicSideEffects? effects = null)
    {
        _game = game;
        _nav = nav;
        _crafter = crafter;
        _fisher = fisher;
        _store = store;
        Catalog = catalog;
        Scores = scores;
        Routes = routes;
        FishingSpots = fishingSpots;
        _clock = clock;
        _log = log;
        _effects = effects ?? new NullSideEffects();
        _queue = new StepQueue(clock, log.Warn);
        _throttle = new Throttles(clock);
    }

    public CosmicConfiguration Config => _store.Config;
    public CosmicConfigStore Store => _store;
    public MissionCatalog Catalog { get; set; }
    public MissionScoreTable Scores { get; }
    public RouteStore Routes { get; }
    public FishingSpotStore FishingSpots { get; }
    public UnsupportedMissionSet Unsupported { get; } = new();

    /// <summary>Recorded red alert spots by map marker (position + red alert NPC menu index).</summary>
    public IReadOnlyDictionary<uint, CriticalSpot> CriticalSpots { get; set; } = new Dictionary<uint, CriticalSpot>();

    public CriticalSpot? CriticalSpotOf(MissionInfo m)
        => CriticalSpots.TryGetValue(m.CriticalMarkerId, out var a) ? a
            : CriticalSpots.TryGetValue(m.GatherMarkerId, out var b) ? b : null;
    public WeatherForecaster Forecast { get; } = new();
    public ICosmicGame Game => _game;
    public ICosmicNavigation Navigation => _nav;
    public ICosmicFisher Fisher => _fisher;
    public ICosmicCrafter Crafter => _crafter;

    /// <summary>Hard gate for every game input; off until the owner validates in game.</summary>
    public bool LiveEnabled { get; set; }

    public CosmicState State { get; private set; } = CosmicState.Idle;
    public bool IsRunning => State != CosmicState.Idle;
    public string? CurrentStep => _queue.Current;
    public string StatusText { get; private set; } = "空闲";
    public string? LastStopReason { get; private set; }
    public string? DisplayStopReason => LastStopReason is { } reason && reason.Contains("MF")
        && _fisher is MissFisherRouter mf ? $"{reason}  当前：{mf.Status}" : LastStopReason;

    // Runtime (non-persisted) state
    public byte SelectedJob { get; set; }
    public RunMode ActiveMode { get; private set; }
    public bool StopAfterCurrent { get; set; }

    /// <summary>Settings of a run another module started; applied on top of <see cref="Config"/> and never saved.</summary>
    public CosmicRunOverrides? RunOverrides { get; set; }

    /// <summary>The mode a run uses (the override of the current run, else the configured one).</summary>
    public RunMode EffectiveMode => RunOverrides?.Mode ?? Config.Mode;

    /// <summary>Whether research is handed in automatically (the override of the current run, else the configured value).</summary>
    public bool EffectiveAutoResearchTurnIn => RunOverrides?.AutoResearchTurnIn ?? Config.AutoResearchTurnIn;

    /// <summary>Settings the run uses: configuration, then the character's overrides, then those of the run.</summary>
    public EffectiveSettings Effective
    {
        get
        {
            var e = Config.Effective(_game.ContentId);
            return RunOverrides is not { } o
                ? e
                : e with
                {
                    StylistAfterResearch = o.StylistAfterResearch ?? e.StylistAfterResearch,
                    SwitchJobForResearch = o.SwitchJobForResearch ?? e.SwitchJobForResearch,
                    ResearchCombatJob = o.ResearchCombatJob ?? e.ResearchCombatJob,
                };
        }
    }

    private string? _lastTracedStep;
    public bool DroneSearchOnly { get; private set; }
    private byte _lastAbandonedRank;
    private readonly SightingCounter _sightings = new();
    private TurnInTier _pendingTier;
    private readonly NodeCursor _nodes = new();
    private readonly SkillUseCounter _skillUses = new();
    private bool _forcedAbandon;
    private ushort _previousMissionId;
    private long _scoreBeforeTurnIn = -1;
    private DateTime? _missionStart;
    private DateTime _hubReentryUntil = DateTime.MinValue;
    private bool _hubDidLotteryOrDrones;
    private bool _firstEnterHandled;
    private DateTime? _enteredAt;
    private DateTime _lastCompletionRefresh = DateTime.MinValue;
    private bool _pluginPausesActive;
    private int? _agendaIndex;
    private ushort _rerollTarget;
    private ushort _acceptTarget;
    private int _acceptMisses;
    private CandidatePool? _pool;
    private SelectionInput? _selection;

    public CompletionState CompletionOf(ushort id) => _completion.TryGetValue(id, out var c) ? c : CompletionState.None;

    public MissionInfo? CurrentMission => _game.CurrentMissionId is var id and > 0 ? Catalog.Get(id) : null;

    public int? CurrentAgendaIndex => _agendaIndex;

    // ---------------------------------------------------------------- lifecycle

    public bool CanStart(out string reason) => CanStart(EffectiveMode, out reason);

    /// <summary>Whether a run in <paramref name="mode"/> could start now.</summary>
    public bool CanStart(RunMode mode, out string reason)
    {
        if (IsRunning)
        {
            reason = "已在运行。";
            return false;
        }

        if (_fisher is MissFisherRouter { Stopping: true })
        {
            reason = "正在等待 MF 停止。";
            return false;
        }
        if (!_game.LoggedIn)
        {
            reason = NotLoggedIn;
            return false;
        }

        if (!_game.PlayerAvailable || !MoonRegistry.IsCosmicTerritory(_game.TerritoryId))
        {
            reason = "请先进入宇宙探索星球。";
            return false;
        }

        if (!CosmicJobs.IsCosmicJob(_game.JobId))
        {
            reason = "当前职业不是生产或采集职业。";
            return false;
        }

        if (mode == RunMode.MissionLoop && LoopSetupError() is { } error)
        {
            reason = error;
            return false;
        }

        if (mode == RunMode.Leveling && !ManualTables.HasLevelingMissions(Catalog, _game.TerritoryId, _game.JobId))
        {
            reason = "当前星球没有该职业的练级任务。";
            return false;
        }

        if (!LiveEnabled)
        {
            reason = "宇宙探索自动化尚未通过国服实测，Live 默认关闭（在设置里开启）。";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    public bool Start(bool droneSearchOnly = false)
    {
        if (!CanStart(out var reason))
        {
            _game.PrintError(reason);
            return false;
        }

        SelectedJob = _game.JobId;
        ActiveMode = EffectiveMode;
        _loop = ActiveMode == RunMode.MissionLoop ? new MissionLoopRun(Config.SelectedLoop!, Catalog) : null;
        _loopReported = 0;
        if (_loop != null)
            SelectedJob = _loop.Current.Job;
        DroneSearchOnly = droneSearchOnly;
        LastStopReason = null;
        _queue.Clear();
        _throttle.Clear();
        _forcedAbandon = false;
        _masterTabMissing = false;
        _craftFailures = 0;
        _confirmedProducts.Clear();
        _pendingProductCount = 0;
        _craftResultPending = false;
        _collectableItem = 0;
        _collectableMission = 0;
        _shopRetryAt = DateTime.MinValue;
        ResetJobSwitch();
        ResetLeftover();
        _leftoverCraft = false;
        ResetWatch();
        _effects.SuspendPandora(Config.Gathering.AutoCordial);
        SetState(droneSearchOnly ? CosmicState.DroneSearch : CosmicState.StartCheck);
        _log.Info($"宇宙探索开始：{ModeName(ActiveMode)}，{CosmicJobs.Name(SelectedJob)}。");
        return true;
    }

    public void Stop(string? reason = null)
    {
        var wasRunning = IsRunning;
        _loop = null;
        ResetFishingTravel();
        if (_fisher is MissFisherRouter router) router.ResetAcceptance();
        State = CosmicState.Idle;
        _queue.Clear();
        DroneSearchOnly = false;
        if (_nav.IsRunning)
            _nav.Stop();
        EndGatherTravel();
        if (_fisher.IsRunning)
            _fisher.Stop();
        if (_crafter.IsBusy)
            _crafter.Stop();
        _effects.RestorePandora();
        ReleasePluginPauses();
        StatusText = "空闲";
        if (wasRunning && reason != null)
        {
            LastStopReason = reason;
            _log.Info($"宇宙探索停止：{reason}");
        }
    }

    /// <summary>Stop with chat notification, optional sound and NotificationMaster effects.</summary>
    public void StopWithNotice(string message, bool sound = true)
    {
        Notify(message, sound);
        Stop(message);
    }

    private void Notify(string message, bool sound)
    {
        _game.Print(message);
        if (sound && Config.Stop.PlaySound)
            _effects.PlayStopSound(Config.Stop.Volume);
        _effects.NotifyStopped(message, Config.NotifyFocusWindow, Config.NotifyToast, Config.NotifyFlashTaskbar);
    }

    private void SetState(CosmicState state)
    {
        if (state != State && State is CosmicState.FishLoop or CosmicState.DualLoop)
        {
            if (_fisher is MissFisherRouter { Owned: true } mf)
                mf.Stop();
            if (_fisher is MissFisherRouter router) router.ResetAcceptance();
            ResetFishingTravel();
        }
        if (state != State && State is CosmicState.GatherLoop or CosmicState.DualLoop or CosmicState.FishLoop)
            EndGatherTravel();
        State = state;
        _queue.Clear();
        StatusText = StateName(state);
    }

    // ---------------------------------------------------------------- frame tick

    public void Tick()
    {
        if (_clock is SystemClock sc)
            sc.Frame++;
        _store.Tick(_clock.UtcNow);
        if (IsRunning && _game.PlayerAvailable && _fisher is MissFisherRouter router)
            router.ObserveAcceptance(_game.CurrentMissionId);
        if (_fisher is MissFisherRouter { Owned: true } mf)
        {
            mf.Tick(_game.PlayerAvailable ? _game.CurrentMissionId : (ushort)0);
            if (mf.StopFailed && IsRunning)
            {
                StopWithNotice(mf.Fault!);
                return;
            }
            if (mf.Stopping) return;
        }

        if (!_game.PlayerAvailable)
        {
            // A loading screen takes the player object away for a moment; the title screen does for good.
            if (IsRunning && !PlayerMayReturn(out var why))
                StopWithNotice(why);
            if (IsRunning)
                return;
            _firstEnterHandled = false;
            _enteredAt = null;
            return;
        }

        _playerGoneSince = null;
        if (!MoonRegistry.IsCosmicTerritory(_game.TerritoryId))
        {
            if (IsRunning)
                StopWithNotice("离开了宇宙探索区域。", sound: false);
            if (_firstEnterHandled)
                NotifyLeftPlanet();
            _firstEnterHandled = false;
            _enteredAt = null;
            return;
        }

        if ((_clock.UtcNow - _lastCompletionRefresh).TotalMilliseconds >= 500)
            RefreshCompletion();

        BackgroundTick();

        if (!IsRunning)
            return;

        if (_loop != null && (_game.CurrentMissionId is var current && current != 0 && current != _loop.Current.MissionId
            || Catalog.Get(_loop.Current.MissionId)?.TerritoryId != _game.TerritoryId))
        {
            StopWithNotice("当前任务或星球与自定义循环不符，已停止。");
            return;
        }
        if (!WatchProgress())
            return;
        UpdatePluginPauses();
        if (_queue.IsEmpty)
            PlanState();
        if (_queue.Current is { } step && !ReferenceEquals(step, _lastTracedStep))
        {
            _lastTracedStep = step;
            _log.Debug($"[步骤] {State}: {step}");
        }

        if (!_queue.Tick())
            NoteStepTimeout();
    }

    public void RefreshCompletion()
    {
        _lastCompletionRefresh = _clock.UtcNow;
        if (!_game.WksLoaded)
            return;
        foreach (var m in Catalog.OnTerritory(_game.TerritoryId))
            _completion[m.Id] = _game.Completion(m.Id);
    }

    /// <summary>Refresh completion for every planet (UI exploration log).</summary>
    public void RefreshAllCompletion()
    {
        if (!_game.WksLoaded)
            return;
        foreach (var m in Catalog.All)
            _completion[m.Id] = _game.Completion(m.Id);
    }

    private void PlanState()
    {
        switch (State)
        {
            case CosmicState.StartCheck: PlanStartCheck(); break;
            case CosmicState.PickMission: PlanPickMission(); break;
            case CosmicState.Execute: PlanExecute(); break;
            case CosmicState.ScoreCheck: PlanScoreCheck(); break;
            case CosmicState.Abandon: PlanAbandon(); break;
            case CosmicState.TurnIn: PlanTurnIn(); break;
            case CosmicState.Manual: PlanManual(); break;
            case CosmicState.WaitSpecial: PlanWaitSpecial(); break;
            case CosmicState.Hub: PlanHub(); break;
            case CosmicState.SelfRepair: PlanSelfRepair(); break;
            case CosmicState.Extract: PlanExtract(); break;
            case CosmicState.Lottery: PlanLottery(fromHub: false); break;
            case CosmicState.DroneSearch: PlanDroneSearch(); break;
            case CosmicState.CraftLoop: PlanCraftLoop(); break;
            case CosmicState.GatherLoop: PlanGatherLoop(); break;
            case CosmicState.FishLoop: PlanFishLoop(); break;
            case CosmicState.DualLoop: PlanDualLoop(); break;
        }
    }

    // ---------------------------------------------------------------- helpers shared by partial files

    private MoonInfo? Moon => MoonRegistry.ByTerritory(_game.TerritoryId);

    private int Held(uint itemId) => _game.ItemCount(itemId);

    private PlayerFacts Facts()
    {
        var moon = Moon;
        return new PlayerFacts
        {
            TerritoryId = _game.TerritoryId,
            JobLevel = _game.JobLevel,
            ClassScore = _game.ClassScore,
            Mastery = _game.Mastery,
            Research = _game.Research,
            Cosmocredits = ActiveMode == RunMode.Agenda ? _game.HudCosmocredits ?? Held(MoonRegistry.CosmocreditItemId) : Held(MoonRegistry.CosmocreditItemId),
            PlanetCredits = moon == null ? null : Held(moon.PlanetCreditItemId),
            Dronebits = moon is { HasCosmodrome: true } ? Held(moon.DronebitItemId) : null,
            Completion = CompletionOf,
        };
    }

    private bool Live(string what)
    {
        if (LiveEnabled)
            return true;
        if (_throttle.Ready("live-off", 5000))
            _log.Warn($"Live 未开启，跳过：{what}");
        return false;
    }

    public static string ModeName(RunMode m) => m switch
    {
        RunMode.Standard => "标准模式",
        RunMode.Research => "研究模式",
        RunMode.Leveling => "练级模式",
        RunMode.AllGold => "全金模式",
        RunMode.Agenda => "议程模式",
        RunMode.MissionLoop => "自定义任务循环",
        _ => m.ToString(),
    };

    public static string StateName(CosmicState s) => s switch
    {
        CosmicState.Idle => "空闲",
        CosmicState.StartCheck => "起始检查",
        CosmicState.PickMission => "选取任务",
        CosmicState.Execute => "执行分派",
        CosmicState.Abandon => "放弃流程",
        CosmicState.ScoreCheck => "评分检查",
        CosmicState.Manual => "手动模式",
        CosmicState.WaitSpecial => "等待特殊任务",
        CosmicState.Hub => "回基地活动",
        CosmicState.SelfRepair => "自修",
        CosmicState.Lottery => "抽奖",
        CosmicState.Extract => "精炼",
        CosmicState.DroneSearch => "无人机寻宝",
        CosmicState.CraftLoop => "制作循环",
        CosmicState.GatherLoop => "采集循环",
        CosmicState.FishLoop => "钓鱼循环",
        CosmicState.DualLoop => "双职循环",
        CosmicState.TurnIn => "交付流程",
        _ => s.ToString(),
    };

    private static float Dist2D(Vector3 a, float x, float z)
    {
        var dx = a.X - x;
        var dz = a.Z - z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}
