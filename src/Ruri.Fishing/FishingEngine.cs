using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.Chat;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace Ruri.Fishing;

/// <summary>
/// Ruri's built-in fisher: runs a <see cref="FishingPlan"/> at the water, or spears matching
/// shadows while a spearfishing window is open. Every member runs on the framework thread.
/// While idle it holds no framework, chat or hook subscriptions, so it costs nothing between orders.
/// </summary>
public sealed unsafe class FishingEngine : IDisposable
{
    // Collectable catches are reported 500,000 above their item id.
    private const uint CollectableCatchOffset = 500_000;
    private const long GigGapMs = 600;
    private const int LaneCount = 3;
    private const long SkillGapMs = 700;

    /// <summary>The window's last messages arrive a moment after it closes.</summary>
    private const long GigCloseDelayMs = 700;

    private readonly IFramework _framework;
    private readonly IChatGui _chat;
    private readonly IPluginLog _log;
    private readonly FishingGame _game;
    private readonly SpearfishingGame _spear;
    private readonly FishingAutomaton _automaton;
    private readonly BiteTimeBook _bites = new();
    private readonly string? _biteTimesPath;
    private readonly SpearAimBook _spearAims = new();
    private SpearSession? _gigSession;
    private FishingActionSettings _gigSettings = new();
    private long _gigClosedAt;
    private long _nextSkillAt;
    private readonly Hook<AgentCatch.Delegates.UpdateCatch>? _catchHook;
    private bool _subscribed;
    private bool _disposed;
    private long _nextCastDiagnosticAt;
    private string? _loggedStatus;
    private const long CastDiagnosticIntervalMs = 3000;

    private bool _gigging;
    private bool _gigRan;
    private long _nextGigAt;

    private FishingEngine(
        IFramework framework,
        IGameInteropProvider interop,
        ISigScanner sigScanner,
        IChatGui chat,
        IGameGui gameGui,
        IObjectTable objects,
        IPluginLog log,
        string? biteTimesPath)
    {
        _framework = framework;
        _biteTimesPath = biteTimesPath;
        if (biteTimesPath != null)
        {
            try
            {
                _bites.Load(biteTimesPath);
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[Fishing] Bite time history could not be read; starting empty.");
            }
        }

        _chat = chat;
        _log = log;
        _game = new FishingGame(sigScanner, gameGui);
        _spear = new SpearfishingGame(gameGui, objects);
        _automaton = new FishingAutomaton(_game, bites: _bites);

        try
        {
            var address = AgentCatch.Addresses.UpdateCatch.Value;
            if (address != 0)
                _catchHook = interop.HookFromAddress<AgentCatch.Delegates.UpdateCatch>(address, OnUpdateCatch);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Fishing] Catch hook unavailable.");
        }

        UnavailableReason = !_game.CanReadTug
            ? "无法定位咬钩类型地址（客户端版本不匹配）。"
            : _catchHook == null
                ? "无法挂接钓获记录（客户端版本不匹配）。"
                : null;
    }

    public static FishingEngine Create(
        IFramework framework,
        IGameInteropProvider interop,
        ISigScanner sigScanner,
        IChatGui chat,
        IGameGui gameGui,
        IObjectTable objects,
        IPluginLog log,
        string? biteTimesPath = null)
    {
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(interop);
        ArgumentNullException.ThrowIfNull(sigScanner);
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(gameGui);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(log);
        return new FishingEngine(framework, interop, sigScanner, chat, gameGui, objects, log, biteTimesPath);
    }

    /// <summary>Null when the client build is supported.</summary>
    public string? UnavailableReason { get; }

    public bool IsAvailable => UnavailableReason == null && !_disposed;
    public bool IsRunning => _automaton.IsRunning;
    public string Status => _gigging ? "刺鱼中" : _automaton.Status;
    public string? Fault => _automaton.Fault;
    public int TargetCatches => _automaton.TargetCatches;

    /// <summary>Starts fishing <paramref name="plan"/> where the player stands.</summary>
    public bool TryStart(FishingPlan plan, out string detail)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (UnavailableReason != null)
        {
            detail = UnavailableReason;
            return false;
        }

        if (_automaton.IsRunning || _gigging)
        {
            detail = "内置钓鱼已在运行。";
            return false;
        }

        _automaton.Start(plan, Environment.TickCount64);
        Subscribe();
        detail = $"开始钓 {plan.TargetName}";
        _log.Information($"[Fishing] Start {plan.TargetItemId} '{plan.TargetName}', bait={plan.Normal.BaitId}, intuition={(plan.Intuition != null)}, collectable={plan.Collectable}.");
        return true;
    }

    /// <summary>Reels in and puts the rod away; the run ends a few frames later. Also ends a gig session.</summary>
    public void RequestStop()
    {
        if (_automaton.IsRunning)
            _automaton.RequestStop(Environment.TickCount64);
        EndGig("stopped");
    }

    public bool IsSpearfishingWindowOpen => _spear.IsWindowOpen;

    public bool IsGigging => _gigging;

    /// <summary>Every loaded gathering point around the player.</summary>
    public IReadOnlyList<SpearNode> ReadSpearfishNodes() => _spear.ReadNodes();

    /// <summary>Interacts with a shadow point. Null when sent, else why not (Chinese).</summary>
    public string? InteractWithNode(ulong objectId, float maxDistance, SpearInteraction how)
        => _spear.Interact(objectId, maxDistance, how);

    /// <summary>Selected object (0 none), visible addons and the spearfishing addon's state.</summary>
    public (ulong TargetId, IReadOnlyList<string> VisibleAddons, string WindowState) ReadSpearUi()
        => (SpearfishingGame.TargetId, _spear.VisibleAddons(), _spear.WindowState);

    /// <summary>Spears shadows matching <paramref name="target"/> until the spearfishing window closes.</summary>
    public void StartGig(SpearfishTarget target, FishingActionSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(settings);
        _gigSettings = settings;
        _nextGigAt = 0;
        _nextSkillAt = 0;
        _gigClosedAt = 0;
        _gigSession = new SpearSession(target, settings.GigHitbox, _spearAims, Environment.TickCount64, line => _log.Debug($"[Spearfish] {line}"));
        _gigging = true;
        _log.Information($"[Spearfish] Spearing size {target.Size}, speed {target.Speed}; {_spear.DescribeWindow()}.");
        Subscribe();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _gigging = false;
        Unsubscribe();
        SaveBiteTimes();
        _catchHook?.Dispose();
    }

    private void Subscribe()
    {
        if (_subscribed)
            return;
        _subscribed = true;
        _catchHook?.Enable();
        _chat.ChatMessage += OnChatMessage;
        _chat.LogMessage += OnLogMessage;
        _framework.Update += OnFrameworkUpdate;
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
            return;
        _subscribed = false;
        _framework.Update -= OnFrameworkUpdate;
        _chat.ChatMessage -= OnChatMessage;
        _chat.LogMessage -= OnLogMessage;
        _catchHook?.Disable();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        try
        {
            if (_gigging)
                GigTick(now);
            else if (_automaton.IsRunning)
            {
                _automaton.Tick(now);
                LogCastBlocker(now);
                LogStatusChange();
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[Fishing] Tick failed; stopping.");
            EndGig("tick failed");
            _automaton.RequestStop(now);
        }

        if (!_automaton.IsRunning && !_gigging)
        {
            Unsubscribe();
            SaveBiteTimes();
            if (_gigRan)
            {
                // A spearfishing window has its own summary line.
                _gigRan = false;
                return;
            }

            _log.Information($"[Fishing] Idle: {_automaton.Fault ?? "stopped"}; target catches {_automaton.TargetCatches}.");
        }
    }

    /// <summary>Every change of what the fisher is doing goes to the log (a stuck run shows where).</summary>
    private void LogStatusChange()
    {
        var status = _automaton.Status;
        if (status == _loggedStatus)
            return;
        _loggedStatus = status;
        _log.Information($"[Fishing] {status}");
    }

    /// <summary>While the run waits for Cast, say every few seconds what the game answers (for the log).</summary>
    private void LogCastBlocker(long now)
    {
        if (!_automaton.IsWaitingForCast || now < _nextCastDiagnosticAt)
            return;
        _nextCastDiagnosticAt = now + CastDiagnosticIntervalMs;
        var read = _game.TryRead(out var s);
        _log.Information(
            $"[Fishing] Waiting to cast: Cast status={_game.ActionStatus(FishingActions.Cast)}, "
            + (read ? $"line={s.State}, bait={s.CurrentBait}, gp={s.Gp}/{s.MaxGp}, buffs={s.Buffs}." : "player not readable."));
    }

    private void GigTick(long now)
    {
        if (_gigSession is not { } session)
        {
            _gigging = false;
            return;
        }

        Span<SpearfishLane> lanes = stackalloc SpearfishLane[LaneCount];
        if (!_spear.TryReadLanes(lanes, out var width, out var wariness, out var warinessMax))
        {
            // Window closed: the node is spent or the player left it.
            if (_gigClosedAt == 0)
                _gigClosedAt = now;
            else if (now - _gigClosedAt >= GigCloseDelayMs)
                EndGig("window closed");
            return;
        }

        _gigClosedAt = 0;
        session.Observe(lanes, width, wariness, warinessMax, now);
        if (now >= _nextGigAt && session.TryPlan(lanes, width, out var plan))
        {
            if (_spear.Gig())
            {
                session.Thrown(plan, now);
                _nextGigAt = now + GigGapMs;
                _nextSkillAt = Math.Max(_nextSkillAt, now + GigGapMs);
            }

            return;
        }

        if (now < _nextSkillAt || now < _nextGigAt || session.AwaitingResult)
            return;
        _nextSkillAt = now + SkillGapMs;
        if (!_game.TryRead(out var s))
            return;
        var skill = SpearSkills.Choose(
            new SpearSkillState(s.Gp, s.MaxGp, s.AnglersArt, s.Has(FishingBuffs.VitalSight), s.Has(FishingBuffs.NaturesBounty),
                wariness, warinessMax, session.TargetVisible, session.TargetNearLine,
                _gigSettings.UseThaliaksFavor, _gigSettings.UseNaturesBounty),
            _game.IsActionReady);
        if (skill != 0 && _game.UseAction(skill))
            session.SkillUsed(skill);
    }

    private void EndGig(string why)
    {
        _gigging = false;
        if (_gigSession is not { } session)
            return;
        _gigSession = null;
        _gigRan = true;
        _log.Information($"[Spearfish] Window done ({why}): {session.Summary(Environment.TickCount64)}.");
    }

    private void OnLogMessage(ILogMessage message)
    {
        if (_gigSession is not { } session)
            return;
        try
        {
            var text = message.GameData.ValueNullable?.Text.ExtractText() ?? string.Empty;
            var parameters = string.Empty;
            for (var i = 0; i < message.ParameterCount && i < 6; i++)
            {
                if (message.TryGetIntParameter(i, out var value))
                    parameters += $" {value}";
            }

            session.Message(message.LogMessageId, text + (parameters.Length == 0 ? string.Empty : $" [{parameters.Trim()}]"), Environment.TickCount64);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Spearfish] Message could not be read.");
        }
    }

    /// <summary>True while the player is on the ocean fishing boat.</summary>
    public bool IsInOceanFishing => _game.TryRead(out var s) && s.InOceanFishing;

    private void SaveBiteTimes()
    {
        if (_biteTimesPath == null || !_bites.IsDirty)
            return;
        try
        {
            _bites.Save(_biteTimesPath);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Fishing] Bite time history could not be saved.");
        }
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        // Only system lines explain why a cast is refused (spot alert, cannot fish here). The
        // automaton only acts on the specific blocking texts, so a wider filter is harmless,
        // while a too narrow one (the old "LogKind < 2000 is not a system line") hid them.
        if (!FishingAutomaton.IsSystemLine((int)message.LogKind))
            return;
        _automaton.OnSystemMessage(message.Message.TextValue, Environment.TickCount64);
    }

    private void OnUpdateCatch(AgentCatch* agent, uint itemId, bool large, ushort size, byte amount, byte level, byte unk7, byte unk8, bool unk9, bool unk10, byte unk11, byte unk12)
    {
        _catchHook!.Original(agent, itemId, large, size, amount, level, unk7, unk8, unk9, unk10, unk11, unk12);
        try
        {
            var id = itemId > CollectableCatchOffset ? itemId - CollectableCatchOffset : itemId;
            _automaton.OnCatch(id, amount);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Fishing] Catch record failed.");
        }
    }
}
