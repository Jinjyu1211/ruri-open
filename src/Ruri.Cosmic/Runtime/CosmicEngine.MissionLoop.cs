using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

internal sealed class MissionLoopRun(MissionLoopProfile profile, MissionCatalog? catalog = null)
{
    private readonly MissionLoopEntry[] _entries = profile.Entries.Select(e =>
        catalog?.Get(e.MissionId)?.RequiresLoopCheck == true ? e with { SkipUnavailable = true } : e).ToArray();
    public int Rounds { get; } = profile.Rounds;
    public int Round { get; private set; } = 1;
    public int Index { get; private set; }
    public int Done { get; private set; }
    public int Deliveries { get; private set; }
    public int Skipped { get; private set; }
    public bool Finished { get; private set; }
    public MissionLoopEntry Current => _entries[Index];
    private int _roundStart;

    public void Delivered(ushort id)
    {
        if (Finished || Current.MissionId != id)
            return;
        Deliveries++;
        if (++Done == Current.Count)
            Advance();
    }

    // True means back off before polling again, including an entirely unavailable round.
    public bool Unavailable()
    {
        if (Finished || !Current.SkipUnavailable)
            return true;
        Skipped++;
        return Advance();
    }

    private bool Advance()
    {
        Done = 0;
        if (++Index < _entries.Length)
            return false;
        Index = 0;
        if (Rounds > 0 && Round >= Rounds)
        {
            Finished = true;
            return false;
        }
        Round++;
        var idle = Deliveries == _roundStart;
        _roundStart = Deliveries;
        return idle;
    }
}

public sealed partial class CosmicEngine
{
    private MissionLoopRun? _loop;
    private ushort _loopReported;
    public string? LoopProgress => _loop is { Finished: false } run
        ? $"第 {run.Round}/{(run.Rounds == 0 ? "∞" : run.Rounds)} 轮 · 第 {run.Index + 1} 项 · {CosmicJobs.Name(run.Current.Job)} · {Catalog.Get(run.Current.MissionId)} · {run.Done}/{run.Current.Count}"
        : null;

    private string? LoopSetupError()
    {
        if (Config.AcceptOnly)
            return "请先关闭仅接取任务选项。";
        var plan = Config.SelectedLoop;
        if (plan == null || plan.Entries.Count == 0)
            return "请在议程的自定义任务循环中添加任务。";
        if (plan.Rounds < 0)
            return "循环轮数不能为负数。";
        foreach (var e in plan.Entries)
        {
            var m = Catalog.Get(e.MissionId);
            if (m == null || !m.InvolvesJob(e.Job) || e.Count < 1)
                return $"请检查任务 {e.MissionId} 的职业和次数。";
            if (m.TerritoryId != _game.TerritoryId)
                return $"任务 {m} 不在当前星球，请切换方案。";
            if (!MissionSelector.LevelOk(m, _game.JobLevel))
                return $"任务 {m} 的职业等级不足。";
        }
        if (_game.CurrentMissionId != 0 && _game.CurrentMissionId != plan.Entries[0].MissionId)
            return "请先完成当前任务，或将它排在循环首项。";
        return null;
    }

    private bool OutsideLoopWindow(MissionInfo mission)
        => !EorzeaClock.IsAvailable(mission, EorzeaClock.Hour(_clock.UtcNow))
            || mission.WeatherId != 0 && _game.CurrentWeatherId is var weather && weather != 0 && weather != mission.WeatherId;

    private void PlanLoopPick()
    {
        var run = _loop!;
        if (run.Finished)
        {
            SetState(CosmicState.StartCheck);
            return;
        }
        var mission = Catalog.Get(run.Current.MissionId)!;
        _loopReported = 0;
        if (OutsideLoopWindow(mission))
        {
            LoopUnavailable(mission);
            return;
        }
        _selection = null;
        _pool = null;
        Array.Clear(_boardTabTries);
        _game.ClearBoards();
        _queue.Enqueue("打开任务板", OpenBoard);
        var selected = false;
        _queue.Enqueue($"查找指定任务 {mission.Id}", () =>
        {
            if (Unsupported.Contains(mission.Id) || OutsideLoopWindow(mission))
                return LoopUnavailable(mission);
            if (!_game.AddonReady(MissionBoardAddon))
            {
                OpenBoard();
                return StepStatus.Pending;
            }
            if (!selected || _game.BoardJob != SelectedJob)
            {
                selected = LiveEnabled && _game.SetBoardJob(SelectedJob, 0);
                return StepStatus.Pending;
            }
            var tab = BoardTabOf(mission);
            if (!BoardTabReady(tab, mustShow: true))
                return StepStatus.Pending;
            if (!FittingBoards(mission.IsMaster, out _).Any(mission.Id))
                return LoopUnavailable(mission);
            BeginAccept(mission.Id, reroll: false);
            return StepStatus.Done;
        });
    }

    private StepStatus LoopUnavailable(MissionInfo m)
    {
        var skip = _loop!.Current.SkipUnavailable;
        var wait = _loop.Unavailable();
        _log.Info($"指定任务 {m} 暂不可接，{(skip ? "跳过本项" : "等待任务板刷新")}。");
        _waitSpecialSince = _clock.UtcNow;
        SetState(wait ? CosmicState.WaitSpecial : CosmicState.StartCheck);
        return StepStatus.Done;
    }

    private void CountLoopDelivery()
    {
        if (_loop != null && _loopReported != 0 && _loopReported == _previousMissionId)
        {
            _loop.Delivered(_loopReported);
            _log.Info($"循环任务 {_loopReported} 已交付，累计 {_loop.Deliveries} 次。");
        }
        _loopReported = 0;
    }
}
