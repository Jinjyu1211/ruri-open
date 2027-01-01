using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Runtime;

internal enum MfState { Missing, Idle, Preparing, Running, Waiting, Paused, Unknown }

/// <summary>Track explicit commands and the idle-to-running edge during our own mission acceptance.</summary>
internal sealed class MissFisherRouter(
    ICosmicFisher local, Func<CosmicConfiguration> config, Func<MfState> read,
    Func<string, bool> command, Func<DateTime> now, Action<string> log) : ICosmicFisher
{
    // Window flags describe the selected preset even when no automation is active.
    internal static MfState ReadSession(Func<bool> running, Func<bool> paused, Func<bool> preparing, Func<bool> waiting)
    {
        if (!running()) return MfState.Idle;
        if (paused()) return MfState.Paused;
        if (preparing()) return MfState.Preparing;
        return waiting() ? MfState.Waiting : MfState.Running;
    }

    private DateTime _nextRead, _deadline, _stopCheckAfter;
    private bool _confirmed;
    private ushort _accepting;
    private DateTime _acceptUntil;
    private bool _autoStarted;
    public bool RetryBeforeCast { get; private set; }

    public bool BeforeAccept(MissionInfo m)
    {
        var state = Probe(true);
        if (ExternalBusy) return false;
        _accepting = 0;
        if (state == MfState.Idle && config().FishingEngine != CosmicFishingEngine.BuiltIn
            && !config().MissionOrDefault(m.Id).ForceRuriFishing)
        {
            _accepting = m.Id;
            _acceptUntil = now().AddSeconds(6);
        }
        return true;
    }

    public void ObserveAcceptance(ushort mission)
    {
        if (_accepting == 0) return;
        if (now() > _acceptUntil || mission != 0 && mission != _accepting)
        {
            _accepting = 0;
            return;
        }
        if (mission == 0 || Probe() != MfState.Running) return;
        BindAcceptedMission(mission);
    }

    private void BindAcceptedMission(ushort mission)
    {
        Owner = mission;
        _accepting = 0;
        _usingLocal = false;
        _confirmed = _autoStarted = true;
        _idleSince = null;
        StopFailed = RetryBeforeCast = false;
        Fault = null;
        log($"任务 {mission} 接取后检测到 MF 同步启动，沿用当前会话。");
    }

    public void ResetAcceptance()
    {
        _accepting = 0;
        RetryBeforeCast = false;
    }

    public void CastObserved() => _autoStarted = false;

    public void PrepareRetry()
    {
        RetryBeforeCast = false;
        Fault = null;
        log("MF 在首竿前退出，等待抛竿可用后原地重试一次。");
    }
    private DateTime? _idleSince;
    private MfState _state;
    public ushort Owner { get; private set; }
    public bool Stopping { get; private set; }
    public bool Owned => Owner != 0;
    public bool IsRunning => Owned || local.IsRunning;
    private string? _fault;
    private bool _usingLocal;
    public string? Fault { get => _usingLocal ? local.Fault : _fault; private set => _fault = value; }
    public bool StopFailed { get; private set; }
    public string? UnavailableReason => config().FishingEngine == CosmicFishingEngine.BuiltIn ? local.UnavailableReason : null;
    public bool ChangeBait(uint baitId) => local.ChangeBait(baitId);

    public MfState Probe(bool force = false)
    {
        if (!force && now() < _nextRead)
            return _state;
        _nextRead = now().AddMilliseconds(250);
        try { _state = read(); }
        catch { _state = MfState.Unknown; }
        return _state;
    }

    public string Status => Stopping ? "MF · 等待停止确认" : local.IsRunning ? $"Ruri · {local.Status}" : Probe() switch
    {
        MfState.Missing => "MF · 未加载",
        MfState.Unknown => "MF · 状态接口不可用",
        MfState.Preparing => "MF · 准备中",
        MfState.Waiting => "MF · 等待窗口",
        MfState.Paused => "MF · 暂停中",
        MfState.Running => "MF · 运行中",
        _ => Owned ? "MF · 等待启动确认" : "MF · 待机中",
    };

    internal (bool Available, string Label) DependencyStatus(bool installed, bool loaded)
    {
        if (!installed) return (false, "未安装");
        if (!loaded) return (false, "未启用");
        return Probe() switch
        {
            MfState.Missing => (false, "命令未注册"),
            MfState.Unknown => (false, "IPC 异常"),
            _ when Stopping => (true, "停止中"),
            MfState.Preparing => (true, "准备中"),
            MfState.Waiting => (true, "等待窗口"),
            MfState.Paused => (true, "已暂停"),
            MfState.Running => (true, "运行中"),
            _ => (true, Owned ? "启动中" : "已加载 · 待机"),
        };
    }

    public bool ExternalBusy => !Owned && Probe() is MfState.Running or MfState.Preparing or MfState.Paused or MfState.Waiting;

    public string? BlockReason(MissionInfo mission)
    {
        var mode = config().FishingEngine;
        var state = Probe();
        if (ExternalBusy) return "接取前检测到 MF 正在运行，已跳过本次启动。";
        if (config().MissionOrDefault(mission.Id).ForceRuriFishing || mode == CosmicFishingEngine.BuiltIn)
            return local.UnavailableReason;
        if (state == MfState.Unknown) return "MF 状态不可用，请检查 IPC 接口。";
        if (state != MfState.Missing) return null;
        return mode == CosmicFishingEngine.MissFisherOnly ? "仅 MF 模式需要先加载 MissFisher。" : local.UnavailableReason;
    }

    public bool TryStart(MissionInfo mission, uint baitId, bool collectable, out string detail)
    {
        detail = "";
        if (Owned)
            return Owner == mission.Id && !Stopping;
        var state = Probe(true);
        if (state == MfState.Running && _accepting == mission.Id && now() <= _acceptUntil)
        {
            BindAcceptedMission(mission.Id);
            return true;
        }
        ResetAcceptance();
        _autoStarted = false;
        _usingLocal = false;
        StopFailed = false;
        Fault = null;
        if (ExternalBusy || local.IsRunning)
        {
            detail = "已有钓鱼任务正在运行，请先停止。";
            return false;
        }
        var settings = config().MissionOrDefault(mission.Id);
        if (settings.ForceRuriFishing || config().FishingEngine == CosmicFishingEngine.BuiltIn ||
            state == MfState.Missing && config().FishingEngine == CosmicFishingEngine.PreferMissFisher)
        {
            log($"任务 {mission.Id} 使用 Ruri 内置钓鱼。");
            _usingLocal = true;
            return local.TryStart(mission, baitId, collectable, out detail);
        }
        if (state != MfState.Idle)
        {
            detail = "请确认 MissFisher 已加载且状态接口可用。";
            return false;
        }
        var preset = settings.FishingPresetName?.Trim() ?? "";
        if (preset.Any(char.IsControl))
        {
            detail = "MF 预设名不能包含控制字符。";
            return false;
        }
        var line = preset.Length == 0 ? "/mf cosmic" : "/mf preset " + preset;
        if (!Send(line))
        {
            detail = "MF 未接受启动命令。";
            return false;
        }
        log($"任务 {mission.Id} 已发送 {line}，等待 MF 确认。");
        Owner = mission.Id;
        _confirmed = false;
        _idleSince = null;
        _deadline = now().AddSeconds(12);
        return true;
    }

    private bool Send(string line)
    {
        try { return command(line); }
        catch (Exception ex) { log($"MF 命令失败：{ex.Message}"); return false; }
    }

    public void Stop()
    {
        if (!Owned)
        {
            if (local.IsRunning) local.Stop();
            return;
        }
        if (Stopping) return;
        Stopping = true;
        _stopCheckAfter = now().AddMilliseconds(500);
        _deadline = now().AddSeconds(5);
        if (!Send("/mf stop"))
            log("MF 停止指令未送达，等待状态确认。");
        _nextRead = DateTime.MinValue;
    }

    public void Tick(ushort mission)
    {
        if (!Owned) return;
        if (Owner != mission) Stop();
        var state = Probe();
        var time = now();
        if (Stopping)
        {
            if (time < _stopCheckAfter) return;
            if (state is MfState.Idle or MfState.Missing)
            {
                Owner = 0;
                Stopping = false;
            }
            else if (time >= _deadline)
            {
                StopFailed = true;
                log("MF 停止确认超时，未继续交付或换职。");
                Fault = "无法确认 MF 已停止，请手动检查 MF。";
                Owner = 0;
                Stopping = false;
            }
            return;
        }
        if (state is MfState.Missing or MfState.Unknown)
            Fault = "MF 连接中断，已暂停自动钓鱼。";
        else if (state != MfState.Idle)
        {
            _confirmed = true;
            _idleSince = null;
        }
        else if (!_confirmed && time >= _deadline)
            Fault = "MF 启动超时，请检查当前任务的宇宙探索预设和抛竿状态。";
        else if (_confirmed && time - (_idleSince ??= time) >= TimeSpan.FromSeconds(1))
        {
            Owner = 0;
            RetryBeforeCast = _autoStarted;
            _autoStarted = false;
            Fault = "MF 已结束，任务目标尚未达到，请检查预设。";
        }
    }
}
