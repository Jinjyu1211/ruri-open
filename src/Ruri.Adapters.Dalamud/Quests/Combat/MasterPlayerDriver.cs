using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Ruri.Quests.Combat;
using Ruri.Quests.Steps.Interactions;

namespace Ruri.Adapters.Dalamud.Quests.Combat;

/// <summary>
/// MasterPlayer (PromeRadar) as player of solo duties, by its "PromeRadar.Duty." interface version 1
/// (MasterPlayer docs/PromeRadarIPC.md; names and types checked against DutyIntegration.cs on 2026-11-24). It is a
/// satellite of PromeRotation and no plugin of its own to Dalamud, so it is loaded exactly when it answers. While it
/// plays, BossMod stands still. The behaviour in game is pending manual validation.
/// </summary>
public sealed class MasterPlayerDriver : IQuestSoloDutyPlugin, IDisposable
{
    private const int ApiVersion = 1;
    private const string Battle = "battle";

    private readonly IFramework _framework;
    private readonly BossModDriver _bossMod;
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<int> _version;
    private readonly ICallGateSubscriber<uint, string> _support;
    private readonly ICallGateSubscriber<string, string> _start;
    private readonly ICallGateSubscriber<string> _stop;
    private readonly ICallGateSubscriber<string> _state;
    private readonly ICallGateSubscriber<string, object> _changed;
    private readonly MasterPlayerWatch _watch = new();
    private readonly DutyGuide _guide;

    // Framework thread only.
    private bool _subscribed;
    private bool _started;
    private string _mode = Battle;
    private uint _duty;
    private string? _logged;

    public MasterPlayerDriver(
        IDalamudPluginInterface pluginInterface, IFramework framework, BossModDriver bossMod, IObjectTable objects, ICondition condition, IPluginLog log)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _bossMod = bossMod ?? throw new ArgumentNullException(nameof(bossMod));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _guide = new DutyGuide(pluginInterface, objects, condition, log);
        _version = pluginInterface.GetIpcSubscriber<int>("PromeRadar.Duty.GetApiVersion");
        _support = pluginInterface.GetIpcSubscriber<uint, string>("PromeRadar.Duty.GetSupport");
        _start = pluginInterface.GetIpcSubscriber<string, string>("PromeRadar.Duty.Start");
        _stop = pluginInterface.GetIpcSubscriber<string>("PromeRadar.Duty.Stop");
        _state = pluginInterface.GetIpcSubscriber<string>("PromeRadar.Duty.GetState");
        _changed = pluginInterface.GetIpcSubscriber<string, object>("PromeRadar.Duty.StateChanged");
    }

    public string Name => "MasterPlayer";

    public Task<string?> WhyNotAsync(QuestSoloDutyRequest request, CancellationToken ct) => _framework.Run(() =>
    {
        if (WhyNotUsable() is { } why)
            return why;
        return ReadSupport(request.Duty.Id)?.Level is MasterPlayerLevel.Full or MasterPlayerLevel.Boss or MasterPlayerLevel.Generic ? null : "没有这个副本的模块";
    }, ct);

    public Task<bool> PlaysWholeDutyAsync(QuestDutyInfo duty, CancellationToken ct) =>
        _framework.Run(() => ReadSupport(duty.Id) is { } support
            && (support.Level is MasterPlayerLevel.Full or MasterPlayerLevel.Generic || support.Guided), ct);

    /// <summary>Outside it waits for the duty, and begins by itself.</summary>
    public Task<string?> ArmAsync(QuestDutyInfo duty, CancellationToken ct) => _framework.Run(() =>
    {
        _duty = duty.Id;
        _watch.Begin(DateTimeOffset.UtcNow);
        return Start(Battle);
    }, ct);

    public Task<string?> EnableAsync(QuestSoloDutyAi mode, CancellationToken ct) => _framework.Run(() =>
    {
        var wanted = mode switch
        {
            QuestSoloDutyAi.Passive => "passive",
            QuestSoloDutyAi.Movement => "movement",
            _ => Battle,
        };
        // Time before the duty was entered does not count.
        _watch.Started(DateTimeOffset.UtcNow);
        return _started && wanted == _mode ? null : Start(wanted);
    }, ct);

    public Task<QuestSoloDutyPulse> KeepAsync(bool busy, CancellationToken ct) => _framework.Run(() => Keep(busy), ct);

    public Task DisableAsync() => ModuleRelease.RunAsync(_framework, _log, Name, Stop);

    /// <summary>Everything the interface tells, for the debug command. Changes nothing.</summary>
    /// <param name="duty">ContentFinderCondition row; 0 leaves out the support.</param>
    public Task<string> DescribeAsync(uint duty, CancellationToken ct) => _framework.Run(() =>
    {
        var version = Ask(() => _version.HasFunction ? $"{_version.InvokeFunc()}" : null);
        var support = duty == 0 ? "（没有副本编号）" : Ask(() => _support.HasFunction ? _support.InvokeFunc(duty) : null);
        var state = Ask(() => _state.HasFunction ? _state.InvokeFunc() : null);
        return $"MasterPlayer 接口版本 {version}；副本 {duty} 的支持 {support}；状态 {state}；{(_started ? $"ruri 启动的（{_mode}，副本 {_duty}）" : "ruri 没有启动它")}";
    }, ct);

    private static string Ask(Func<string?> ask)
    {
        try
        {
            return ask() ?? "（没有这个接口）";
        }
        catch (Exception ex)
        {
            return $"（出错：{ex.Message}）";
        }
    }

    private string? WhyNotUsable()
    {
        try
        {
            if (!_version.HasFunction || !_support.HasFunction || !_start.HasFunction || !_stop.HasFunction || !_state.HasFunction)
                return "没有加载";
            var version = _version.InvokeFunc();
            return version == ApiVersion ? null : $"的接口版本是 {version}，ruri 只会用 {ApiVersion}";
        }
        catch (Exception ex)
        {
            _log.Verbose(ex, "[SoloDuty] MasterPlayer version.");
            return "没有响应";
        }
    }

    private MasterPlayerSupport? ReadSupport(uint duty)
    {
        try
        {
            return MasterPlayerSupport.Parse(_support.InvokeFunc(duty));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, $"[SoloDuty] MasterPlayer did not tell its support of duty {duty}.");
            return null;
        }
    }

    private string? Start(string mode)
    {
        try
        {
            // Off first, so that the two never move the player at once.
            _bossMod.Suspend();
            // Before the call: should it throw after it took effect, it is stopped.
            var before = _started;
            _started = true;
            _mode = mode;
            _logged = null;
            var why = _start.InvokeFunc(MasterPlayerJson.Start(mode, _duty));
            if (string.IsNullOrEmpty(why))
            {
                if (!_subscribed)
                {
                    _changed.Subscribe(OnStateChanged);
                    _subscribed = true;
                }

                _log.Information($"[SoloDuty] MasterPlayer started (duty {_duty}, {mode}).");
                return null;
            }

            _log.Warning($"[SoloDuty] MasterPlayer did not start (duty {_duty}, {mode}): {why}");
            // A refusal leaves what ran before, which then is the player's.
            _started = before;
            Stop();
            return why;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[SoloDuty] MasterPlayer did not start.");
            Stop();
            return "没有响应";
        }
    }

    private QuestSoloDutyPulse Keep(bool busy)
    {
        if (!_started)
            return default;
        var state = ReadState();
        if (state is not null)
            LogState(state);
        var (step, why) = _watch.Look(state, busy, DateTimeOffset.UtcNow);
        switch (step)
        {
            case MasterPlayerStep.Restart:
                _log.Warning($"[SoloDuty] MasterPlayer is started again: {why}");
                Stop();
                _watch.Started(DateTimeOffset.UtcNow);
                return Start(_mode) is { } refused
                    ? new QuestSoloDutyPulse(null, $"{why}，重新开始又被拒绝：{refused}")
                    : new QuestSoloDutyPulse($"{why}，重新开始", null);
            case MasterPlayerStep.GiveUp:
                _log.Warning($"[SoloDuty] MasterPlayer is given up: {why}");
                Stop();
                return new QuestSoloDutyPulse(null, why);
            default:
                return _guide.Look(
                        !busy && _mode == Battle && state is { Phase: MasterPlayerPhase.Running }, state?.IdleSeconds ?? 0, DateTimeOffset.UtcNow) is { } goal
                    ? new QuestSoloDutyPulse($"{state?.Describe()}，ruri 走向 {goal}", null)
                    : new QuestSoloDutyPulse(state?.Describe(), null);
        }
    }

    private MasterPlayerState? ReadState()
    {
        try
        {
            return _state.HasFunction ? MasterPlayerState.Parse(_state.InvokeFunc()) : null;
        }
        catch (Exception ex)
        {
            _log.Verbose(ex, "[SoloDuty] MasterPlayer state.");
            return null;
        }
    }

    /// <summary>In the middle of MasterPlayer's update: only notes what it says.</summary>
    private void OnStateChanged(string json)
    {
        try
        {
            if (_started && MasterPlayerState.Parse(json) is { } state)
                LogState(state);
        }
        catch (Exception ex)
        {
            _log.Verbose(ex, "[SoloDuty] MasterPlayer state change.");
        }
    }

    private void LogState(MasterPlayerState state)
    {
        var text = state.DescribeForLog();
        if (text == _logged)
            return;
        _logged = text;
        _log.Information($"[SoloDuty] MasterPlayer {text}");
    }

    /// <summary>Framework thread. Only what ruri started is stopped.</summary>
    private void Stop()
    {
        _guide.Stop();
        if (_subscribed)
        {
            _subscribed = false;
            _changed.Unsubscribe(OnStateChanged);
        }

        if (_started)
        {
            _started = false;
            try
            {
                if (_stop.HasFunction && _stop.InvokeFunc() is { Length: > 0 } why)
                    _log.Warning($"[SoloDuty] MasterPlayer did not stop: {why}");
                else
                    _log.Information("[SoloDuty] MasterPlayer stopped.");
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[SoloDuty] MasterPlayer could not be stopped.");
            }
        }

        // After it, so that the two never move the player at once.
        _bossMod.Resume();
    }

    /// <summary>Framework thread (plugin unload).</summary>
    public void Dispose() => Stop();
}
