using System.Numerics;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const uint QuitFishingAction = 299;
    private bool _criticalInteracted;
    private int _criticalWaitCount;
    private bool _criticalNavStopped;

    // ---------------------------------------------------------------- execute dispatch

    private void PlanExecute()
    {
        _queue.Enqueue("执行分派", () =>
        {
            var id = _game.CurrentMissionId;
            if (id == 0)
            {
                SetState(CosmicState.PickMission);
                return StepStatus.Done;
            }

            _missionStart ??= _clock.UtcNow;
            var m = Catalog.Get(id);
            if (m == null || Config.AcceptOnly || Unsupported.Contains(id))
            {
                SetState(CosmicState.Manual);
                return StepStatus.Done;
            }

            if (m.HasFisherJob && _fisher.UnavailableReason is { } why)
            {
                _game.PrintError($"钓鱼引擎不可用（{why}），任务 {m} 转为手动模式。");
                SetState(CosmicState.Manual);
                return StepStatus.Done;
            }

            if (m.HasCrafterJob && (m.HasLandGatherJob || m.HasFisherJob))
                SetState(CosmicState.DualLoop);
            else if (m.HasFisherJob)
                SetState(CosmicState.FishLoop);
            else if (m.HasLandGatherJob)
                SetState(CosmicState.GatherLoop);
            else if (m.HasCrafterJob)
            {
                if (_crafter.UnavailableReason is { } craftWhy)
                {
                    _game.PrintError($"制作求解器不可用（{craftWhy}），任务 {m} 转为手动模式。");
                    SetState(CosmicState.Manual);
                }
                else
                {
                    SetState(CosmicState.CraftLoop);
                }
            }
            else
                SetState(CosmicState.Manual);
            return StepStatus.Done;
        });
    }

    // ---------------------------------------------------------------- score check

    private void PlanScoreCheck()
    {
        _queue.Enqueue("评分检查", () =>
        {
            var id = _game.CurrentMissionId;
            if (id == 0)
            {
                SetState(CosmicState.StartCheck);
                return StepStatus.Done;
            }

            var m = Catalog.Get(id);
            if (m == null)
            {
                if (_throttle.Ready("score-unknown", 2000))
                    _log.Warn($"任务 {id} 无法解析，等待任务状态。");
                return StepStatus.Pending;
            }

            // Dispatch by the mission's jobs (never by the player's current job).
            if (m.IsDualClass)
                State = CosmicState.DualLoop;
            else if (m.HasCrafterJob)
                State = CosmicState.CraftLoop;
            else if (m.HasFisherJob)
                State = CosmicState.FishLoop;
            else
                State = CosmicState.GatherLoop;
            StatusText = StateName(State);

            var verdict = ScoreVerdictNow(m, out var ready);
            if (!ready)
                return StepStatus.Pending;
            ApplyVerdict(m, verdict);
            return StepStatus.Done;
        });
    }

    /// <summary>Evaluate the turn-in matrix; <paramref name="ready"/> is false until the info window is open.</summary>
    private ScoreVerdict ScoreVerdictNow(MissionInfo m, out bool ready)
    {
        ready = EnsureMissionInfo(1000);
        if (!ready)
            return ScoreVerdict.Wait;
        LogScore(m);
        var settings = Config.MissionOrDefault(m.Id);
        return TurnInRules.Decide(new ScoreInput
        {
            Mission = m,
            Settings = settings,
            Rank = _game.CurrentRank,
            Score = _game.CurrentScore,
            TimedOut = _game.MissionTimedOut,
            Mode = SelectionMode,
            Held = Held,
            VisitedNodes = _nodes.Visited,
            NodeLimit = 8,
            Gathering = _game.Condition(CosmicCondition.Gathering),
            ExecutingGatherAction = _game.Condition(CosmicCondition.ExecutingGatheringAction),
        });
    }

    /// <summary>Act on a verdict. Returns true when the state changed (turn-in or abandon).</summary>
    private bool ApplyVerdict(MissionInfo m, ScoreVerdict verdict)
    {
        switch (verdict)
        {
            case ScoreVerdict.TurnIn:
                SetState(CosmicState.TurnIn);
                return true;
            case ScoreVerdict.Abandon:
                if (m.HasFisherJob && _fisher.IsRunning)
                    _fisher.Stop();
                SetState(CosmicState.Abandon);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Score check used inside work loops: returns Done to continue the loop, Pending while the
    /// info window is not ready; switches state (and clears the queue) when the mission should end.
    /// </summary>
    private StepStatus LoopScoreCheck()
    {
        var id = _game.CurrentMissionId;
        if (id == 0)
        {
            SetState(CosmicState.StartCheck);
            return StepStatus.Done;
        }

        if (Catalog.Get(id) is not { } m)
            return StepStatus.Pending;
        var verdict = ScoreVerdictNow(m, out var ready);
        if (!ready || verdict == ScoreVerdict.Wait)
            return StepStatus.Pending;
        ApplyVerdict(m, verdict);
        return StepStatus.Done;
    }

    // ---------------------------------------------------------------- turn-in

    private void PlanTurnIn()
    {
        var m = CurrentMission;
        _criticalInteracted = false;
        _criticalWaitCount = 0;
        _criticalNavStopped = false;
        if (m is { IsCritical: true })
            _queue.Enqueue("红警位置检查", () => CriticalPositionCheck(m), TimeSpan.FromMinutes(10));
        _queue.EnqueueLong("交付任务", TurnInLoop);
        _queue.Enqueue("金牌检查", GoldCheck);
        EnqueuePostCommands();
        _queue.Enqueue("切回主职业", ReturnToMainJob);
        _queue.Enqueue("交付完成", () =>
        {
            AfterMissionEnded();
            return StepStatus.Done;
        });
    }

    private StepStatus CriticalPositionCheck(MissionInfo m)
    {
        if (Config.Movement.DisableCriticalPathing)
            return StepStatus.Done;
        var pos = _game.Position;
        if (InMissionCircle(m, pos) || InCriticalZone(m, pos))
            return StepStatus.Done;
        if (m.MarkerRadius <= 0 && CriticalSpotOf(m) == null)
        {
            if (_throttle.Ready("critical-nozone", 2000))
                _log.Error($"红警任务 {m} 没有区域数据，直接寻找收集点。");
            return StepStatus.Done;
        }

        var zone = CriticalTarget(m);
        if (RedAlertNpcTravel(m, zone) is { } viaNpc)
            return viaNpc;
        return TravelTo(zone, 75, inMission: true);
    }

    private StepStatus TurnInLoop()
    {
        var id = _game.CurrentMissionId;
        if (id == 0)
        {
            CompleteTurnIn();
            return StepStatus.Done;
        }

        _previousMissionId = id;
        if (LeftoverStep(null, finish: false) is { } leftover)
            return leftover;
        var m = Catalog.Get(id);
        if (m is { IsCritical: true })
            return CriticalTurnIn();

        if (_game.Condition(CosmicCondition.Fishing))
        {
            if (_throttle.Ready("quit-fish", 2000) && Live("收竿"))
                _game.UseAction(QuitFishingAction);
            return StepStatus.Pending;
        }

        if (CloseWorkWindows())
            return StepStatus.Pending;

        if (_throttle.Ready("tier", 2000) && m != null)
            _pendingTier = TurnInRules.TierFor(m, _game.CurrentRank);
        if (_game.IsBusy)
            return StepStatus.Pending;

        if (_throttle.Ready("report", 500))
        {
            if (_scoreBeforeTurnIn < 0)
                _scoreBeforeTurnIn = _game.ClassScore(SelectedJob) ?? -1;
            var reportedRank = _game.CurrentRank;
            if (Live("交付任务") && _game.ReportMission() && reportedRank is not (MissionRank.None or MissionRank.Failed))
                _loopReported = id;
        }

        return StepStatus.Pending;
    }

    /// <summary>Close gathering/collectable/recipe windows before reporting. True while still closing.</summary>
    private bool CloseWorkWindows()
    {
        foreach (var addon in new[] { "Gathering", "GatheringMasterpiece", "WKSRecipeNotebook" })
        {
            if (!_game.AddonReady(addon))
                continue;
            if (_throttle.Ready("close-" + addon, 500) && Live("关闭" + addon))
                _game.Callback(addon, true, -1);
            return true;
        }

        return false;
    }

    private StepStatus CriticalTurnIn()
    {
        _pendingTier = TurnInTier.Critical;
        if (!_criticalNavStopped)
        {
            _criticalNavStopped = true;
            if (_nav.IsRunning)
                _nav.Stop();
        }

        var point = _game.FindNearest(MoonRegistry.CollectionPointBaseIds, ObjectKindFilter.EventObject);
        if (point is not { } p)
            return StepStatus.Pending;
        if (Vector3.Distance(p.Position, _game.Position) > 4)
        {
            TravelTo(p.Position, 4, inMission: true);
            return StepStatus.Pending;
        }

        if (_nav.IsRunning && _throttle.Ready("crit-stop", 500))
            _nav.Stop();

        if (!_criticalInteracted)
        {
            if (_game.Condition(CosmicCondition.OccupiedInQuestEvent) || _game.Condition(CosmicCondition.OccupiedInEvent))
            {
                _criticalInteracted = true;
                _loopReported = _game.CurrentMissionId;
                return StepStatus.Pending;
            }

            if (_throttle.Ready("crit-interact", 500) && Live("交互收集点"))
                _game.Interact(p.ObjectId);
            return StepStatus.Pending;
        }

        if (_throttle.Ready("crit-wait", 6000) && ++_criticalWaitCount > 1)
        {
            _criticalInteracted = false;
            _criticalWaitCount = 0;
        }

        return StepStatus.Pending;
    }

    private void CompleteTurnIn()
    {
        RefreshCompletion();
        _criticalInteracted = false;
        CountLoopDelivery();
        var m = Catalog.Get(_previousMissionId);
        if (m != null)
        {
            var settings = Config.MissionOrDefault(m.Id);
            var seconds = _missionStart is { } s ? (_clock.UtcNow - s).TotalSeconds : 0;
            var tier = _pendingTier == TurnInTier.None ? TurnInRules.TierFor(m, MissionRank.Bronze) : _pendingTier;
            if (seconds > 0)
                MissionStatistics.RecordCompletion(settings.Stats, seconds, tier, Config.HistoryLimit, _craftAimed);
            NoteAimedResult(m, settings, tier);
            LearnScore(m, tier);
            _store.MarkDirty(_clock.UtcNow);
        }

        if (_fisher.IsRunning)
            _fisher.Stop();
        _pendingTier = TurnInTier.None;
        _missionStart = null;
        RefreshCompletion();
    }

    private void LearnScore(MissionInfo m, TurnInTier tier)
    {
        var before = _scoreBeforeTurnIn;
        _scoreBeforeTurnIn = -1;
        if (before < 0 || m.IsCritical)
            return;
        // Learned against the main (selected) job's total, as the snapshot before the turn-in was.
        var after = _game.ClassScore(SelectedJob);
        if (after is not { } a)
            return;
        var learned = MissionScoreTable.Learn(Config.LearnedScores, m.Id, before, a, tier);
        if (learned != null)
            _log.Info($"已记录任务 {m.Id} 的基础分 {learned}。");
    }

    private StepStatus GoldCheck()
    {
        if (!_game.WksLoaded)
            return StepStatus.Pending;
        RefreshCompletion();
        if (_loop == null && Config.DisableAfterGold && Catalog.Get(_previousMissionId) is { } m)
        {
            var (disable, enable) = TurnInRules.AfterGold(m, Catalog, CompletionOf, Config.KeepRankAAndBelow);
            foreach (var id in disable)
                Config.MissionOrDefault(id).Enabled = false;
            foreach (var id in enable)
                Config.MissionOrDefault(id).Enabled = true;
            if (disable.Length + enable.Length > 0)
                _store.MarkDirty(_clock.UtcNow);
        }

        return StepStatus.Done;
    }

    private void EnqueuePostCommands()
    {
        if (SelectionMode == RunMode.Leveling && _effects.StylistAvailable)
        {
            _queue.Enqueue("Stylist", () =>
            {
                if (Live("Stylist"))
                    _game.ExecuteCommand(CosmicJobs.IsCrafter(_game.JobId) ? "/stylist crafter" : "/stylist gatherer");
                return StepStatus.Done;
            });
            _queue.EnqueueDelay("Stylist 延迟", TimeSpan.FromMilliseconds(500));
        }

        foreach (var cmd in Config.PostCommands.ToArray())
        {
            if (string.IsNullOrWhiteSpace(cmd.Command))
                continue;
            var c = cmd;
            _queue.Enqueue($"任务后命令 {c.Command}", () =>
            {
                if (Live("任务后命令"))
                    _game.ExecuteCommand(c.Command.Trim());
                return StepStatus.Done;
            });
            if (c.DelayMs > 0)
                _queue.EnqueueDelay("任务后命令延迟", TimeSpan.FromMilliseconds(c.DelayMs));
        }
    }

    private StepStatus ReturnToMainJob()
    {
        var prev = Catalog.Get(_previousMissionId);
        if (prev is not { IsDualClass: true } || SelectedJob == 0 || _game.JobId == SelectedJob)
            return StepStatus.Done;
        return SwitchJobStep(SelectedJob, 1000);
    }

    // ---------------------------------------------------------------- abandon

    private void PlanAbandon()
    {
        _queue.EnqueueLong("放弃任务", AbandonLoop);
        _queue.Enqueue("金牌检查", GoldCheck);
        EnqueuePostCommands();
        if (Config.Safety.AcceptDelay && Config.Safety.AcceptDelayMs > 0)
            _queue.EnqueueDelay("接任务延迟", TimeSpan.FromMilliseconds(Config.Safety.AcceptDelayMs));
        _queue.Enqueue("放弃完成", () =>
        {
            AfterMissionEnded();
            return StepStatus.Done;
        });
    }

    private StepStatus AbandonLoop()
    {
        var id = _game.CurrentMissionId;
        if (id == 0)
        {
            CountLoopDelivery();
            if (!_forcedAbandon && Catalog.Get(_previousMissionId) is { } m)
            {
                var stats = Config.MissionOrDefault(m.Id).Stats;
                if (_pendingTier != TurnInTier.None)
                {
                    var seconds = _missionStart is { } s ? (_clock.UtcNow - s).TotalSeconds : 0;
                    MissionStatistics.RecordCompletion(stats, Math.Max(seconds, 0.01), _pendingTier, Config.HistoryLimit, _craftAimed);
                    NoteAimedResult(m, Config.MissionOrDefault(m.Id), _pendingTier);
                    LearnScore(m, _pendingTier);
                }
                else
                {
                    MissionStatistics.RecordAbandon(stats);
                }

                _store.MarkDirty(_clock.UtcNow);
                RefreshCompletion();
            }

            _pendingTier = TurnInTier.None;
            _forcedAbandon = false;
            _scoreBeforeTurnIn = -1;
            if (_fisher.IsRunning)
                _fisher.Stop();
            return StepStatus.Done;
        }

        _previousMissionId = id;
        if (_game.Condition(CosmicCondition.Fishing))
        {
            if (_throttle.Ready("quit-fish", 2000) && Live("收竿"))
                _game.UseAction(QuitFishingAction);
            return StepStatus.Pending;
        }

        if (LeftoverStep(null, finish: false) is { } leftover)
            return leftover;
        if (CloseWorkWindows() || _game.IsBusy)
            return StepStatus.Pending;

        // One call per second, then wait for the mission id to change (never every frame).
        if (!_throttle.Ready("abandon-call", 1000))
            return StepStatus.Pending;
        var rank = _game.CurrentRank;
        if (rank != MissionRank.None)
        {
            if (rank != MissionRank.Failed && Catalog.Get(id) is { } mm && !_forcedAbandon)
                _pendingTier = TurnInRules.TierFor(mm, rank);
            if (_scoreBeforeTurnIn < 0)
                _scoreBeforeTurnIn = _game.ClassScore(SelectedJob) ?? -1;
            if (Live("报告任务") && _game.ReportMission() && rank != MissionRank.Failed && !_forcedAbandon)
                _loopReported = id;
        }
        else if (Live("放弃任务"))
        {
            _game.AbandonMission();
        }

        return StepStatus.Pending;
    }
}
