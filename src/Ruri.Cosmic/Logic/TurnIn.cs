using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

/// <summary>Current mission rank (client WKSMissionModule.MissionRank: Failed = 5, checked against CS).</summary>
public enum MissionRank : ushort
{
    None = 0,
    Bronze = 1,
    Silver = 2,
    Gold = 3,
    Failed = 5,
}

public enum ScoreVerdict : byte
{
    Continue,
    TurnIn,
    Abandon,
    Wait,
}

public sealed record ScoreInput
{
    public required MissionInfo Mission { get; init; }
    public required MissionSettings Settings { get; init; }
    public required MissionRank Rank { get; init; }
    public required uint Score { get; init; }
    public required bool TimedOut { get; init; }
    public RunMode Mode { get; init; }
    public Func<uint, int> Held { get; init; } = _ => 0;
    public int VisitedNodes { get; init; }
    public int NodeLimit { get; init; } = 8;
    public bool Gathering { get; init; }
    public bool ExecutingGatherAction { get; init; }
}

/// <summary>The turn-in decision matrix shared by crafting, gathering, fishing and dual-class loops.</summary>
public static class TurnInRules
{
    public static bool AtLeast(MissionRank r, MissionRank min) => r != MissionRank.Failed && r != MissionRank.None && (ushort)r >= (ushort)min;

    public static ScoreVerdict Decide(ScoreInput s)
    {
        var m = s.Mission;
        if (s.Rank == MissionRank.Failed)
            return ScoreVerdict.Abandon;

        if (m.IsDualClass)
        {
            if (s.TimedOut)
                return ScoreVerdict.Abandon;
            return GoalMet(s) ? ScoreVerdict.TurnIn : ScoreVerdict.Continue;
        }

        var gatherLike = m.HasLandGatherJob || m.HasFisherJob;
        if (gatherLike && m.HasLandGatherJob && s.ExecutingGatherAction)
            return ScoreVerdict.Wait;

        if (m.IsCritical)
        {
            if (m.HasCrafterJob)
                return s.Score >= m.BronzeScore && (m.BronzeScore > 0 || s.Rank != MissionRank.None) ? ScoreVerdict.TurnIn : ScoreVerdict.Continue;
            foreach (var req in m.GatherMinimums)
                if (s.Held(req.ItemId) < req.Amount)
                    return ScoreVerdict.Continue;
            return ScoreVerdict.TurnIn;
        }

        if (m.HasFisherJob && m.Has(MissionTraits.TimeScored) && s.Rank != MissionRank.None)
            return ScoreVerdict.TurnIn;
        if (s.Rank == MissionRank.None)
            return ScoreVerdict.Continue;
        if (m.Has(MissionTraits.TimeScored))
            return ScoreVerdict.TurnIn;
        if (s.TimedOut)
            return ScoreVerdict.TurnIn;
        if (s.Mode == RunMode.Leveling)
            return ScoreVerdict.TurnIn;
        if (m.HasLandGatherJob && m.Has(MissionTraits.LimitedNodes) && s.VisitedNodes >= s.NodeLimit && !s.Gathering)
            return ScoreVerdict.TurnIn;

        return GoalMet(s) ? ScoreVerdict.TurnIn : ScoreVerdict.Continue;
    }

    public static bool GoalMet(ScoreInput s)
    {
        var m = s.Mission;
        var goal = s.Settings.Goal;
        if (m.IsMaster && !m.IsDualClass)
        {
            if (!AtLeast(s.Rank, MissionRank.Gold))
                return false;
            return goal switch
            {
                TurnInGoal.MasterScore => s.Score >= s.Settings.MasterScoreTarget,
                TurnInGoal.MasterTimer => s.TimedOut,
                TurnInGoal.MasterCraftCount when m.HasCrafterJob && m.Products.Count > 0
                    => s.Held(m.Products[0].ItemId) >= s.Settings.MasterCraftTarget,
                _ => true,
            };
        }

        return goal switch
        {
            TurnInGoal.Bronze => AtLeast(s.Rank, MissionRank.Bronze),
            TurnInGoal.Silver => AtLeast(s.Rank, MissionRank.Silver),
            _ => AtLeast(s.Rank, MissionRank.Gold),
        };
    }

    /// <summary>Tier recorded for statistics when a mission is turned in with the given rank.</summary>
    public static TurnInTier TierFor(MissionInfo m, MissionRank rank)
    {
        if (m.IsCritical)
            return TurnInTier.Critical;
        if (m.IsMaster)
            return TurnInTier.Master;
        return rank switch
        {
            MissionRank.Gold => TurnInTier.Gold,
            MissionRank.Silver => TurnInTier.Silver,
            MissionRank.Bronze => TurnInTier.Bronze,
            _ => TurnInTier.None,
        };
    }

    /// <summary>
    /// Gold follow-up after a turn-in ("disable after gold"): returns missions to disable, or to
    /// re-enable when the mission did not reach gold. Chain-wide check.
    /// </summary>
    public static (ushort[] Disable, ushort[] Enable) AfterGold(MissionInfo m, MissionCatalog catalog, Func<ushort, CompletionState> completion, bool keepRankAAndBelow)
    {
        if (completion(m.Id) == CompletionState.Gold)
        {
            var chain = m.Chain.ToArray();
            if (!chain.All(id => completion(id) == CompletionState.Gold))
                return ([], []);
            var disable = chain.Where(id => !keepRankAAndBelow || catalog.Get(id) is { } x && (x.IsCritical || x.IsProvisional)).ToArray();
            return (disable, []);
        }

        return ([], m.Predecessors);
    }
}
