using System;
using System.Collections.Generic;

namespace Ruri.Fishing;

/// <summary>The game as the automaton sees it. Implemented over client memory in <see cref="FishingGame"/>.</summary>
public interface IFishingGame : IFishingActionProbe
{
    /// <summary>False when the player or the fishing handler is not available this frame.</summary>
    bool TryRead(out FishingSnapshot snapshot);

    bool UseAction(uint actionId);

    bool UseItem(uint itemId);

    bool ChangeBait(uint baitId);

    /// <summary>Collectability of the catch the game asks about, or null when it asks nothing (see <see cref="CollectablePrompt"/>).</summary>
    int? ReadCollectablePrompt() => null;

    bool AnswerCollectablePrompt(bool keep) => false;
}

/// <summary>
/// Frame-driven fishing loop. Call <see cref="Tick"/> once per framework update with a
/// monotonic millisecond clock; feed catches through <see cref="OnCatch"/>. Every step waits
/// for the client to change state before the next one, and unknown situations stop the run.
/// </summary>
public sealed class FishingAutomaton
{
    private const long ActionGapMs = 700;
    private const long RefusedRetryMs = 300;
    private const int MaxRepeats = 8;
    private const long SlowActionGapMs = 1500;
    private const long CastConfirmMs = 3000;
    private const long LureRetryMs = 2500;
    private const long CannotCastFaultMs = 20_000;
    private const long ReadFailureFaultMs = 10_000;
    private const long StopTimeoutMs = 8000;
    private const long MessageFreshMs = 15_000;

    /// <summary>An action the game refused is treated as unavailable for this long, so the next step gets a turn.</summary>
    private const long RefusedSuppressMs = 15_000;

    /// <summary>Rod ready this long without a cast, mooch or bite (and not waiting on purpose): something is stuck.</summary>
    private const long NoProgressFaultMs = 60_000;

    /// <summary>A window ignores an answer in its first moments.</summary>
    private const long PromptSettleMs = 400;
    private const long PromptRetryMs = 1500;
    private const int MaxPromptAnswers = 6;

    private readonly IFishingGame _game;
    private readonly RefusalAwareProbe _probe;
    private long _lastProgressAt;
    private readonly Random _random;
    private readonly BiteTimeBook? _bites;
    private long _waitStartedAt = -1;
    private double _biteWait;
    private bool _sawOcean;

    private FishingPlan? _plan;
    private LineState _lastState = LineState.Off;
    private uint _lineSource;
    private uint _lastCatch;
    private long _nextActAt;
    private long _awaitingSince = -1;
    private long _hookAt = -1;
    private bool _biteHandled;
    private long _lastLureAt = long.MinValue / 2;
    private long _cannotCastSince = -1;
    private long _readFailSince = -1;
    private long _stopSince = -1;
    private string? _lastMessage;
    private long _lastMessageAt;
    private long _promptSince = -1;
    private long _promptAnsweredAt;
    private int _promptAnswers;
    private FishingCommandKind _repeatKind;
    private uint _repeatId;
    private int _repeatCount;

    public FishingAutomaton(IFishingGame game, Random? random = null, BiteTimeBook? bites = null)
    {
        _game = game ?? throw new ArgumentNullException(nameof(game));
        _probe = new RefusalAwareProbe(game);
        _random = random ?? Random.Shared;
        _bites = bites;
    }

    public bool IsRunning { get; private set; }
    public string Status { get; private set; } = "空闲";

    /// <summary>Why the last run ended on its own, or null when it was stopped on request.</summary>
    public string? Fault { get; private set; }

    /// <summary>The rod is ready but the game refuses Cast (the 20 s "cannot cast" window is running).</summary>
    public bool IsWaitingForCast => IsRunning && _cannotCastSince >= 0 && _stopSince < 0;

    /// <summary>Target fish landed during this run (from the catch log, not the inventory).</summary>
    public int TargetCatches { get; private set; }

    /// <summary>Collectables let go because their collectability was too low.</summary>
    public int Declined { get; private set; }

    public void Start(FishingPlan plan, long now)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _plan = plan;
        IsRunning = true;
        Fault = null;
        TargetCatches = 0;
        Declined = 0;
        _promptSince = -1;
        _promptAnswers = 0;
        _lastState = LineState.Off;
        _lineSource = 0;
        _lastCatch = 0;
        _nextActAt = now;
        _awaitingSince = -1;
        _hookAt = -1;
        _biteHandled = false;
        _lastLureAt = long.MinValue / 2;
        _cannotCastSince = -1;
        _readFailSince = -1;
        _stopSince = -1;
        _lastMessage = null;
        _repeatCount = 0;
        _repeatKind = FishingCommandKind.None;
        _waitStartedAt = -1;
        _biteWait = 0;
        _sawOcean = false;
        _lastProgressAt = now;
        _probe.Clear();
        Status = $"钓鱼：{plan.TargetName}";
    }

    /// <summary>Reels in and puts the rod away over the next frames.</summary>
    public void RequestStop(long now)
    {
        if (IsRunning && _stopSince < 0)
            _stopSince = now;
    }

    public void OnCatch(uint itemId, int amount)
    {
        if (!IsRunning)
            return;
        _lastCatch = itemId;
        if (_biteWait > 0)
            _bites?.Record(_lineSource, itemId, _biteWait);
        _biteWait = 0;
        if (_plan != null && itemId == _plan.TargetItemId)
            TargetCatches += Math.Max(1, amount);
    }

    /// <summary>System chat text such as "the fish sense something amiss"; used to explain a stuck run.</summary>
    public void OnSystemMessage(string text, long now)
    {
        if (!IsRunning || string.IsNullOrEmpty(text))
            return;
        _lastMessage = text;
        _lastMessageAt = now;
    }

    public void Tick(long now)
    {
        if (!IsRunning || _plan == null)
            return;

        if (!_game.TryRead(out var s))
        {
            if (_readFailSince < 0)
                _readFailSince = now;
            else if (now - _readFailSince > ReadFailureFaultMs)
                Finish(_stopSince >= 0 ? null : "角色或钓鱼状态读取失败。");
            return;
        }

        _readFailSince = -1;

        if (s.InOceanFishing)
            _sawOcean = true;
        else if (_sawOcean && _stopSince < 0)
        {
            Fail("海钓已结束。", now);
            return;
        }

        if (_plan.AnswersCollectablePrompt && TickCollectablePrompt(now))
            return;

        if (_stopSince >= 0)
        {
            TickStop(s, now);
            return;
        }

        if (s.State != _lastState)
        {
            if (s.State is LineState.Bite or LineState.Waiting)
                _lastProgressAt = now;
            if (s.State == LineState.Bite)
            {
                _biteWait = _waitStartedAt >= 0 ? (now - _waitStartedAt) / 1000.0 : 0;
                _waitStartedAt = -1;
                _biteHandled = false;
                _hookAt = now + _random.Next(_plan.Settings.HookDelayMinMs, Math.Max(_plan.Settings.HookDelayMinMs, _plan.Settings.HookDelayMaxMs) + 1);
            }

            _lastState = s.State;
            _repeatCount = 0;
            _repeatKind = FishingCommandKind.None;
            _awaitingSince = -1;
        }

        if (now < _nextActAt)
            return;

        switch (s.State)
        {
            case LineState.Bite:
                if (_biteHandled || now < _hookAt)
                    return;
                var hook = FishingDecider.OnBite(s, _plan, _probe, _lineSource, _bites, _biteWait);
                if (Act(hook, now, ActionGapMs))
                {
                    _biteHandled = true;
                    Status = hook == FishingActions.Rest ? "不是目标咬钩，收竿" : "提竿";
                }
                return;

            case LineState.Waiting:
                if (now - _lastLureAt < LureRetryMs)
                    return;
                var lure = FishingDecider.OnWaiting(s, _plan, _probe, _lineSource);
                if (lure != 0 && Act(lure, now, ActionGapMs))
                {
                    _lastLureAt = now;
                    Status = lure == FishingActions.Rest ? "超过咬钩时间，收竿重抛" : "使用诱饵";
                }
                return;

            case LineState.Ready:
            case LineState.Off:
                TickReady(s, now);
                return;

            default:
                return;
        }
    }

    /// <summary>True while the game asks about a collectable catch: nothing else is possible before the answer.</summary>
    private bool TickCollectablePrompt(long now)
    {
        if (_game.ReadCollectablePrompt() is not { } value)
        {
            _promptSince = -1;
            _promptAnswers = 0;
            return false;
        }

        _lastProgressAt = now;
        if (_promptSince < 0)
        {
            _promptSince = now;
            _promptAnsweredAt = long.MinValue / 2;
        }

        if (now - _promptSince < PromptSettleMs || now - _promptAnsweredAt < PromptRetryMs)
            return true;
        if (_promptAnswers >= MaxPromptAnswers)
        {
            if (_stopSince < 0)
                Fail("收藏品确认窗口点不动。", now);
            return false;
        }

        var keep = CollectablePrompt.Keep(value, _plan!.MinimumCollectability);
        _promptAnsweredAt = now;
        if (_promptAnswers++ == 0 && !keep)
            Declined++;
        _game.AnswerCollectablePrompt(keep);
        Status = keep ? $"收下收藏品（收藏价值 {value}）" : $"收藏价值 {value} 不到 {_plan.MinimumCollectability}，放掉";
        return true;
    }

    private void TickReady(in FishingSnapshot s, long now)
    {
        // A cast or mooch was sent; give the client time to start it before deciding again.
        if (_awaitingSince >= 0 && now - _awaitingSince < CastConfirmMs)
            return;
        _awaitingSince = -1;

        // The game said this spot cannot be fished right now; the caller relocates.
        if (FreshMessage(now) is { } blocking && IsBlockingMessage(blocking))
        {
            Fail($"无法抛竿：{blocking}", now);
            return;
        }

        _probe.Now = now;
        var command = FishingDecider.OnReady(s, _plan!, _probe, _lastCatch);

        // Whatever keeps choosing steps without ever reaching the water (an action the game
        // keeps refusing, a toggle that never sticks) must not idle silently forever.
        if (command.Kind != FishingCommandKind.Wait && !s.InOceanFishing && now - _lastProgressAt > NoProgressFaultMs)
        {
            Fail($"{NoProgressFaultMs / 1000} 秒没能抛竿（卡在：{(command.Label.Length > 0 ? command.Label : Status)}）。", now);
            return;
        }

        switch (command.Kind)
        {
            case FishingCommandKind.Wait:
                _cannotCastSince = -1;
                _lastProgressAt = now;
                Status = command.Label;
                return;

            case FishingCommandKind.Fault:
                Fail(command.Label, now);
                return;

            case FishingCommandKind.Item:
            case FishingCommandKind.ChangeBait:
                if (Repeated(command, now))
                    return;
                var sent = command.Kind == FishingCommandKind.Item
                    ? _game.UseItem(command.Id)
                    : _game.ChangeBait(command.Id);
                _nextActAt = now + (sent ? SlowActionGapMs : RefusedRetryMs);
                Status = command.Label;
                return;

            case FishingCommandKind.Action:
                if (Repeated(command, now))
                    return;
                var isLine = command.Id is FishingActions.Cast or FishingActions.Mooch or FishingActions.MoochII;
                var gap = command.Id == FishingActions.ThaliaksFavor ? SlowActionGapMs : ActionGapMs;
                if (!Act(command.Id, now, gap))
                {
                    // Refused: let the next step have a turn instead of retrying this one forever.
                    _probe.Suppress(command.Id, now + (isLine ? CastConfirmMs : RefusedSuppressMs));
                    Status = $"{command.Label}（游戏拒绝，跳过）";
                    return;
                }

                if (!isLine)
                    _cannotCastSince = -1;
                Status = command.Label;
                if (isLine)
                {
                    _cannotCastSince = -1;
                    _lastProgressAt = now;
                    _lineSource = command.Id == FishingActions.Cast ? s.CurrentBait : _lastCatch;
                    _waitStartedAt = now;
                    _lastCatch = 0;
                    _awaitingSince = now;
                }
                return;

            default:
                // Nothing usable, not even Cast: the spot is on alert, the player moved off
                // the shore, or something else blocks fishing.
                // Between ocean zones (and before the first one) the boat does not allow casting.
                if (s.InOceanFishing)
                {
                    _cannotCastSince = -1;
                    Status = s.SpectralCurrent ? "幻光海流中，等待可以抛竿" : "海钓：等待下一片海域";
                    return;
                }

                if (_cannotCastSince < 0)
                    _cannotCastSince = now;
                var alert = FreshMessage(now);
                if (alert != null && IsBlockingMessage(alert))
                    Fail($"无法抛竿：{alert}", now);
                else if (now - _cannotCastSince > CannotCastFaultMs)
                    Fail(alert == null ? "长时间无法抛竿。" : $"长时间无法抛竿：{alert}", now);
                else
                    Status = "等待可以抛竿";
                return;
        }
    }

    private void TickStop(in FishingSnapshot s, long now)
    {
        if (s.State == LineState.Off || now - _stopSince > StopTimeoutMs)
        {
            Finish(Fault);
            return;
        }

        if (now < _nextActAt)
            return;

        var action = s.State switch
        {
            LineState.Bite or LineState.Waiting => FishingActions.Rest,
            LineState.Ready => FishingActions.Quit,
            _ => 0u,
        };
        if (action != 0)
            Act(action, now, ActionGapMs);
        Status = "收竿";
    }

    /// <summary>
    /// Fails the run when the same idle step keeps being chosen without effect (a bait the
    /// player's level cannot use, a buff that never lands). Cast and mooch change the line
    /// state and so reset the count.
    /// </summary>
    private bool Repeated(FishingCommand command, long now)
    {
        if (command.Kind == _repeatKind && command.Id == _repeatId)
        {
            if (++_repeatCount > MaxRepeats)
            {
                Fail($"“{command.Label}”反复执行无效。", now);
                return true;
            }
        }
        else
        {
            _repeatKind = command.Kind;
            _repeatId = command.Id;
            _repeatCount = 1;
        }

        return false;
    }

    private bool Act(uint actionId, long now, long gap)
    {
        if (!_game.IsActionReady(actionId) || !_game.UseAction(actionId))
        {
            // Refused: retry on a short timer instead of every frame.
            _nextActAt = now + RefusedRetryMs;
            return false;
        }

        _nextActAt = now + gap;
        return true;
    }

    /// <summary>The game probe with actions it just refused hidden for a while.</summary>
    private sealed class RefusalAwareProbe(IFishingActionProbe inner) : IFishingActionProbe
    {
        private readonly Dictionary<uint, long> _suppressed = [];

        public long Now { get; set; }

        public void Suppress(uint actionId, long until) => _suppressed[actionId] = until;

        public void Clear() => _suppressed.Clear();

        public bool IsActionReady(uint actionId)
            => (!_suppressed.TryGetValue(actionId, out var until) || Now >= until) && inner.IsActionReady(actionId);

        public bool IsItemReady(uint itemId) => inner.IsItemReady(itemId);

        public int ItemCount(uint itemId) => inner.ItemCount(itemId);
    }

    /// <summary>
    /// CN system lines (LogMessage 3516/5517/5518/1108/1109/10760) meaning a cast here will not
    /// work: spot alert ("……警惕……换个地点/位置/钓场") and "cannot fish". Fish-escape lines
    /// (3562/9976) also mention 警惕 but do not block casting.
    /// </summary>
    internal static bool IsBlockingMessage(string text)
        => (text.Contains("警惕", StringComparison.Ordinal) && text.Contains("换个", StringComparison.Ordinal))
           || text.Contains("无法开始钓鱼", StringComparison.Ordinal)
           || text.Contains("无法进行垂钓", StringComparison.Ordinal);

    /// <summary>System, error and gathering system channels (low 7 bits of the chat type), or any log message id.</summary>
    public static bool IsSystemLine(int logKind)
        => logKind >= 2000 || (logKind & 0x7F) is 57 or 58 or 60 or 67;

    private string? FreshMessage(long now)
        => _lastMessage != null && now - _lastMessageAt <= MessageFreshMs ? _lastMessage : null;

    private void Fail(string reason, long now)
    {
        Fault = reason;
        Status = reason;
        _stopSince = now;
    }

    private void Finish(string? fault)
    {
        Fault = fault;
        IsRunning = false;
        _stopSince = -1;
        Status = fault ?? "已停止";
    }
}
