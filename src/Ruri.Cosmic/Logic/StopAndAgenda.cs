using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

/// <summary>Player facts read once per start-check. Unknown values are null and fail closed.</summary>
public sealed class PlayerFacts
{
    public required uint TerritoryId { get; init; }
    public required Func<byte, int> JobLevel { get; init; }
    public required Func<byte, int?> ClassScore { get; init; }
    public required Func<byte, int?> Mastery { get; init; }
    public required Func<byte, ResearchInfo> Research { get; init; }
    public int? Cosmocredits { get; init; }
    public int? PlanetCredits { get; init; }
    public int? Dronebits { get; init; }
    public required Func<ushort, CompletionState> Completion { get; init; }
}

public enum StopCheck : byte
{
    Pass,
    Stop,
    Retry,
}

public readonly record struct StopResult(StopCheck Check, string? Message = null)
{
    public static readonly StopResult Pass = new(StopCheck.Pass);
    public static StopResult Stop(string message) => new(StopCheck.Stop, message);
    public static StopResult Retry(string message) => new(StopCheck.Retry, message);
}

public static class StopConditions
{
    /// <summary>Standard-mission gold check: selected job, this planet, no provisional/critical, count &gt; 0.</summary>
    public static bool AllStandardGold(MissionCatalog catalog, uint territory, byte job, Func<ushort, CompletionState> completion)
    {
        var list = catalog.OnTerritory(territory).Where(m => m.InvolvesJob(job) && !m.IsProvisional && !m.IsCritical).ToArray();
        return list.Length > 0 && list.All(m => completion(m.Id) == CompletionState.Gold);
    }

    /// <summary>Stop checks for the fixed modes (not agenda).</summary>
    /// <param name="autoResearchTurnIn">Whether this run hands research in (null = the configured value).</param>
    public static StopResult Check(CosmicConfiguration cfg, byte job, PlayerFacts f, MissionCatalog catalog, bool? autoResearchTurnIn = null)
    {
        var s = cfg.Stop;
        if (s.Level && f.JobLevel(job) >= s.LevelTarget)
            return StopResult.Stop($"{CosmicJobs.Name(job)} 已达到 {s.LevelTarget} 级。");
        if (s.ClassScore)
        {
            if (f.ClassScore(job) is not { } score)
                return StopResult.Retry("职业宇宙分暂不可读。");
            if (score >= s.ClassScoreCap)
                return StopResult.Stop($"{CosmicJobs.Name(job)} 宇宙分已达到 {s.ClassScoreCap}。");
        }

        if (s.PlanetCredits)
        {
            if (f.PlanetCredits is not { } pc)
                return StopResult.Retry("不在已知星球，暂不判断星球信用点。");
            if (pc >= s.PlanetCreditCap)
                return StopResult.Stop($"星球信用点已达到 {s.PlanetCreditCap}。");
        }

        if (s.Cosmocredits && !cfg.Shop.BuyItems)
        {
            if (f.Cosmocredits is not { } cc)
                return StopResult.Retry("宇宙信用点暂不可读。");
            if (cc >= s.CosmocreditCap)
                return StopResult.Stop($"宇宙信用点已达到 {s.CosmocreditCap}。");
        }

        var research = f.Research(job);
        if (s.ResearchComplete)
        {
            if (!research.IsKnown)
                return StopResult.Retry("研究进度暂不可读，稍后重试。");
            if (research.CanTurnIn && !(autoResearchTurnIn ?? cfg.AutoResearchTurnIn))
                return StopResult.Stop("研究可以交付了（未开启自动交付研究）。");
            if (research.IsMaxed)
                return StopResult.Stop("研究已全部满级。");
        }

        if (s.ResearchStage && research.IsKnown && research.Stage >= s.ResearchStageTarget)
            return StopResult.Stop($"研究阶段已达到 {s.ResearchStageTarget}。");
        if (s.Mastery)
        {
            if (f.Mastery(job) is not { } mastery)
                return StopResult.Retry("熟练度暂不可读。");
            if (mastery >= s.MasteryCap)
                return StopResult.Stop($"熟练度已达到 {s.MasteryCap}。");
        }

        if (s.AllStandardGold && AllStandardGold(catalog, f.TerritoryId, job, f.Completion))
            return StopResult.Stop("本星球该职业的标准任务已全部金牌。");
        return StopResult.Pass;
    }

    /// <summary>Agenda-mode stop checks: planet credits, Cosmocredits (HUD value), all standard gold.</summary>
    public static StopResult CheckAgenda(CosmicConfiguration cfg, byte job, PlayerFacts f, MissionCatalog catalog)
    {
        var s = cfg.Stop;
        if (s.PlanetCredits)
        {
            if (f.PlanetCredits is not { } pc)
                return StopResult.Retry("不在已知星球，暂不判断星球信用点。");
            if (pc >= s.PlanetCreditCap)
                return StopResult.Stop($"星球信用点已达到 {s.PlanetCreditCap}。");
        }

        if (s.Cosmocredits && !cfg.Shop.BuyItems && f.Cosmocredits is { } cc && cc >= s.CosmocreditCap)
            return StopResult.Stop($"宇宙信用点已达到 {s.CosmocreditCap}。");
        if (s.AllStandardGold && AllStandardGold(catalog, f.TerritoryId, job, f.Completion))
            return StopResult.Stop("本星球该职业的标准任务已全部金牌。");
        return StopResult.Pass;
    }
}

public enum AgendaState : byte
{
    Reached,
    NotReached,
    Unknown,
}

public static class AgendaRules
{
    public static RunMode DefaultModeFor(AgendaGoal goal) => goal switch
    {
        AgendaGoal.SinusToolMax or AgendaGoal.PhaennaToolMax or AgendaGoal.OizysToolMax or AgendaGoal.AuxesiaToolMax
            or AgendaGoal.ToolXpFull or AgendaGoal.ResearchStage => RunMode.Research,
        AgendaGoal.ClassLevel => RunMode.Leveling,
        AgendaGoal.AllGold => RunMode.AllGold,
        _ => RunMode.Standard,
    };

    /// <summary>Whether one agenda entry is reached. Unavailable data is Unknown (never "reached").</summary>
    public static AgendaState Evaluate(AgendaEntry e, PlayerFacts f, MissionCatalog catalog)
    {
        var research = f.Research(e.Job);
        AgendaState Stage(byte stage) => !research.IsKnown && research.Stage == 0 ? AgendaState.Unknown
            : research.Stage >= stage ? AgendaState.Reached : AgendaState.NotReached;
        AgendaState Cmp(int? have, int want) => have is not { } v ? AgendaState.Unknown : v >= want ? AgendaState.Reached : AgendaState.NotReached;

        return e.Goal switch
        {
            AgendaGoal.SinusToolMax => Stage(MoonRegistry.Sinus.MaxResearchStage),
            AgendaGoal.PhaennaToolMax => Stage(MoonRegistry.Phaenna.MaxResearchStage),
            AgendaGoal.OizysToolMax => Stage(MoonRegistry.Oizys.MaxResearchStage),
            AgendaGoal.AuxesiaToolMax => Stage(MoonRegistry.Auxesia.MaxResearchStage),
            AgendaGoal.ResearchStage => Stage((byte)Math.Clamp(e.ResearchStage, 1, 20)),
            AgendaGoal.Cosmocredits => Cmp(f.Cosmocredits, e.Cosmocredits),
            AgendaGoal.PlanetCredits => Cmp(f.PlanetCredits, e.PlanetCredits),
            AgendaGoal.Dronebits => Cmp(f.Dronebits, e.Dronebits),
            AgendaGoal.ClassLevel => Cmp(f.JobLevel(e.Job), e.ClassLevel),
            AgendaGoal.ClassScore => Cmp(f.ClassScore(e.Job), e.ClassScore),
            AgendaGoal.Mastery => Cmp(f.Mastery(e.Job), e.Mastery),
            AgendaGoal.ToolXpFull => !research.IsKnown ? AgendaState.Unknown : research.IsMaxed ? AgendaState.Reached : AgendaState.NotReached,
            AgendaGoal.AllGold => AllGoldState(e.Job, f, catalog),
            _ => AgendaState.Reached,
        };
    }

    private static AgendaState AllGoldState(byte job, PlayerFacts f, MissionCatalog catalog)
    {
        var list = catalog.OnTerritory(f.TerritoryId).Where(m => m.InvolvesJob(job)).ToArray();
        if (list.Length == 0)
            return AgendaState.Unknown;
        return list.All(m => f.Completion(m.Id) == CompletionState.Gold) ? AgendaState.Reached : AgendaState.NotReached;
    }

    /// <summary>First entry not reached (Unknown counts as not reached), or null when everything is done.</summary>
    public static int? FirstOpen(IReadOnlyList<AgendaEntry> entries, PlayerFacts f, MissionCatalog catalog)
    {
        for (var i = 0; i < entries.Count; i++)
            if (Evaluate(entries[i], f, catalog) != AgendaState.Reached)
                return i;
        return null;
    }

    /// <summary>Progress 0..1 for the UI bar.</summary>
    public static double Progress(AgendaEntry e, PlayerFacts f)
    {
        var research = f.Research(e.Job);
        double Ratio(int? have, int want) => have is not { } v || want <= 0 ? 0 : Math.Clamp((double)v / want, 0, 1);
        return e.Goal switch
        {
            AgendaGoal.SinusToolMax => Ratio(research.Stage, MoonRegistry.Sinus.MaxResearchStage),
            AgendaGoal.PhaennaToolMax => Ratio(research.Stage, MoonRegistry.Phaenna.MaxResearchStage),
            AgendaGoal.OizysToolMax => Ratio(research.Stage, MoonRegistry.Oizys.MaxResearchStage),
            AgendaGoal.AuxesiaToolMax => Ratio(research.Stage, MoonRegistry.Auxesia.MaxResearchStage),
            AgendaGoal.ResearchStage => Ratio(research.Stage, e.ResearchStage),
            AgendaGoal.Cosmocredits => Ratio(f.Cosmocredits, e.Cosmocredits),
            AgendaGoal.PlanetCredits => Ratio(f.PlanetCredits, e.PlanetCredits),
            AgendaGoal.Dronebits => Ratio(f.Dronebits, e.Dronebits),
            AgendaGoal.ClassLevel => Ratio(f.JobLevel(e.Job), e.ClassLevel),
            AgendaGoal.ClassScore => Ratio(f.ClassScore(e.Job), e.ClassScore),
            AgendaGoal.Mastery => Ratio(f.Mastery(e.Job), e.Mastery),
            AgendaGoal.ToolXpFull => research.Types.Count == 0 ? 0 : research.Types.Average(t => t.Max <= 0 ? 1 : Math.Clamp((double)t.Current / t.Max, 0, 1)),
            _ => 0,
        };
    }
}
