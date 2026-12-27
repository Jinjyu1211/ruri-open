using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

/// <summary>Missions currently offered by the four mission-board tabs (read off the board window).</summary>
public sealed class MissionBoards
{
    public static readonly MissionBoards Empty = new([], [], [], []);

    public MissionBoards(IEnumerable<ushort> basic, IEnumerable<ushort> provisional, IEnumerable<ushort> critical, IEnumerable<ushort> master)
    {
        Basic = basic.ToHashSet();
        Provisional = provisional.ToHashSet();
        Critical = critical.ToHashSet();
        Master = master.ToHashSet();
    }

    public HashSet<ushort> Basic { get; }
    public HashSet<ushort> Provisional { get; }
    public HashSet<ushort> Critical { get; }
    public HashSet<ushort> Master { get; }

    public bool Any(ushort id) => Basic.Contains(id) || Provisional.Contains(id) || Critical.Contains(id) || Master.Contains(id);

    public HashSet<ushort> For(MissionTypeKind kind) => kind switch
    {
        MissionTypeKind.Critical => Critical,
        MissionTypeKind.Provisional => Provisional,
        MissionTypeKind.Master => Master,
        _ => Basic,
    };
}

/// <summary>Everything selection needs; pure data so it can be unit tested offline.</summary>
public sealed class SelectionInput
{
    public required RunMode Mode { get; init; }
    public required byte SelectedJob { get; init; }
    public required CosmicConfiguration Config { get; init; }
    public required MissionCatalog Catalog { get; init; }
    public required uint TerritoryId { get; init; }
    public required Func<byte, int> JobLevel { get; init; }
    public required Func<ushort, CompletionState> Completion { get; init; }
    public Func<ushort, bool> IsUnsupported { get; init; } = _ => false;
    public bool CollectablesUnlocked { get; init; } = true;
    public ResearchInfo? Research { get; init; }
    public bool HasCosmodrome { get; init; }

    /// <summary>Highest quality target proven for a recipe with the current stats (0 = completion only, -1 = none); null = not evaluated.</summary>
    public Func<uint, int?> ProvenQuality { get; init; } = _ => null;
}

public sealed class CandidatePool
{
    private static readonly MissionBucket[] StandardBuckets = [MissionBucket.Ex, MissionBucket.A, MissionBucket.B, MissionBucket.C, MissionBucket.D];

    public Dictionary<MissionBucket, List<MissionInfo>> Buckets { get; } = Enum.GetValues<MissionBucket>().ToDictionary(b => b, _ => new List<MissionInfo>());

    public List<MissionInfo> this[MissionBucket b] => Buckets[b];

    public bool IsEmpty => Buckets.Values.All(l => l.Count == 0);

    public int StandardCount => StandardBuckets.Sum(b => Buckets[b].Count);

    public bool HasSpecial => Buckets[MissionBucket.Critical].Count + Buckets[MissionBucket.Weather].Count
        + Buckets[MissionBucket.Timed].Count + Buckets[MissionBucket.Sequential].Count > 0;

    public IEnumerable<MissionInfo> All => Buckets.Values.SelectMany(l => l);

    /// <summary>Leveling-mode candidate order (only set in leveling mode).</summary>
    public List<MissionInfo> Leveling { get; } = [];

    public bool Contains(ushort id) => All.Any(m => m.Id == id);
}

public enum SelectionKind : byte
{
    None,
    Accept,
    Stop,
}

public readonly record struct SelectionResult(SelectionKind Kind, ushort MissionId = 0, string? Message = null)
{
    public static readonly SelectionResult None = new(SelectionKind.None);
    public static SelectionResult Accept(ushort id) => new(SelectionKind.Accept, id);
    public static SelectionResult Stop(string message) => new(SelectionKind.Stop, 0, message);
}

public static class MissionSelector
{
    public static bool LevelOk(MissionInfo m, Func<byte, int> level)
        => Math.Min(level(m.FirstJob), level(m.LastJob)) >= m.DerivedLevel;

    public static int JobRank(MissionInfo m, IReadOnlyList<byte> jobPriority)
    {
        var best = int.MaxValue;
        foreach (var j in m.Jobs)
        {
            var i = -1;
            for (var k = 0; k < jobPriority.Count; k++)
            {
                if (jobPriority[k] == j)
                {
                    i = k;
                    break;
                }
            }

            if (i >= 0 && i < best)
                best = i;
        }

        return best;
    }

    /// <summary>Build the mode-filtered candidate pool for the current planet.</summary>
    public static CandidatePool BuildPool(SelectionInput input)
    {
        var pool = new CandidatePool();
        var cfg = input.Config;
        var job = input.SelectedJob;

        if (input.Mode == RunMode.Leveling)
        {
            var bracket = ManualTables.LevelBracket(input.JobLevel(job));
            foreach (var m in ManualTables.LevelingCandidates(input.Catalog, input.TerritoryId, job, bracket))
            {
                if (input.IsUnsupported(m.Id))
                    continue;
                pool.Leveling.Add(m);
                pool[m.Bucket].Add(m);
            }

            return pool;
        }

        var missions = input.Catalog.OnTerritory(input.TerritoryId);
        var added = new HashSet<ushort>();
        void Add(MissionInfo m)
        {
            if (added.Add(m.Id))
                pool[m.Bucket].Add(m);
        }

        foreach (var m in missions)
        {
            if (!cfg.Missions.ContainsKey(m.Id))
                continue;
            var enabled = cfg.IsEnabled(m.Id);
            switch (input.Mode)
            {
                case RunMode.Research:
                    // Tool-mastery missions give no research data at all (checked against every
                    // WKSMissionReward row, 2026-11-23): their tab is not worth reading here.
                    if (m.IsMaster)
                        continue;
                    // Weather/timed missions: crafts only. The board lists what is open right now, and the
                    // craft preflight decides whether their (much larger) reward can be reached.
                    if (m.IsProvisional && (m.IsDualClass || m.Products.Count == 0))
                        continue;
                    if (m.IsCritical && !cfg.ResearchAllowsCritical)
                        continue;
                    if (!LevelOk(m, input.JobLevel) || !m.InvolvesJob(job))
                        continue;
                    if (cfg.ResearchOnlyEnabled && !enabled)
                        continue;
                    Add(m);
                    break;

                case RunMode.AllGold:
                {
                    if (input.Completion(m.Id) == CompletionState.Gold)
                        continue;
                    if (m.IsCritical)
                    {
                        if (cfg.CriticalAllJobs || m.InvolvesJob(job))
                            Add(m);
                    }
                    else if (m.IsProvisional)
                    {
                        if (!cfg.ProvisionalAllJobs && !m.InvolvesJob(job))
                            continue;
                        Add(m);
                        if (m.Has(MissionTraits.Sequential) || m.Successors.Length > 0)
                            foreach (var link in GoldChainLinks(m, input))
                                Add(link);
                    }
                    else if (m.InvolvesJob(job))
                    {
                        Add(m);
                    }

                    break;
                }

                default: // Standard and Agenda (agenda picks a standard-style run per entry)
                    if (!enabled || !LevelOk(m, input.JobLevel))
                        continue;
                    if (m.IsProvisional)
                    {
                        if (cfg.ProvisionalAllJobs || m.InvolvesJob(job))
                            Add(m);
                    }
                    else if (m.IsCritical)
                    {
                        if (cfg.CriticalAllJobs || m.InvolvesJob(job))
                            Add(m);
                    }
                    else if (m.InvolvesJob(job))
                    {
                        Add(m);
                    }

                    break;
            }
        }

        foreach (var list in pool.Buckets.Values)
        {
            var sorted = list.Select((m, i) => (m, i)).OrderBy(x => JobRank(x.m, cfg.JobPriority)).ThenBy(x => x.i).Select(x => x.m).ToList();
            list.Clear();
            list.AddRange(sorted);
        }

        return pool;
    }

    /// <summary>
    /// Chain completion for all-gold mode: the chain up to its last non-gold link. Gold links after
    /// it are skipped; gold links before it stay because the later link needs them to unlock.
    /// </summary>
    public static IEnumerable<MissionInfo> GoldChainLinks(MissionInfo m, SelectionInput input)
    {
        var chain = m.Chain.Select(id => input.Catalog.Get(id)).Where(x => x != null && x.TerritoryId == input.TerritoryId).Select(x => x!).ToArray();
        var last = -1;
        for (var i = 0; i < chain.Length; i++)
            if (input.Completion(chain[i].Id) != CompletionState.Gold)
                last = i;
        for (var i = 0; i <= last; i++)
            yield return chain[i];
    }

    /// <summary>Check order for one mission type (provisional: sub-kind priority × job priority).</summary>
    public static List<MissionInfo> OrderedList(MissionTypeKind kind, CandidatePool pool, SelectionInput input)
    {
        var cfg = input.Config;
        var result = new List<MissionInfo>();
        var seen = new HashSet<ushort>();
        void AddAll(IEnumerable<MissionInfo> items)
        {
            foreach (var m in items)
                if (seen.Add(m.Id))
                    result.Add(m);
        }

        switch (kind)
        {
            case MissionTypeKind.Critical:
                AddAll(pool[MissionBucket.Critical]);
                break;
            case MissionTypeKind.Provisional:
                foreach (var sub in cfg.ProvisionalPriority)
                {
                    var bucket = sub switch
                    {
                        ProvisionalKind.Weather => MissionBucket.Weather,
                        ProvisionalKind.Timed => MissionBucket.Timed,
                        _ => MissionBucket.Sequential,
                    };
                    foreach (var job in cfg.JobPriority)
                        AddAll(pool[bucket].Where(m => m.InvolvesJob(job)));
                }

                break;
            case MissionTypeKind.Standard:
                MissionBucket[] order = input.Mode == RunMode.AllGold
                    ? [MissionBucket.D, MissionBucket.C, MissionBucket.B, MissionBucket.A, MissionBucket.Ex]
                    : [MissionBucket.Ex, MissionBucket.A, MissionBucket.B, MissionBucket.C, MissionBucket.D];
                foreach (var b in order)
                    AddAll(pool[b]);
                break;
            case MissionTypeKind.Master:
                AddAll(pool[MissionBucket.Master]);
                break;
        }

        return result;
    }

    /// <summary>Types to check, in priority order, each at most once (master is not added twice).</summary>
    public static IReadOnlyList<MissionTypeKind> CheckOrder(SelectionInput input, CandidatePool pool)
    {
        var list = new List<MissionTypeKind>();
        foreach (var kind in input.Config.TypePriority.Distinct())
        {
            switch (kind)
            {
                case MissionTypeKind.DroneSearch:
                    if (input.Config.Drone.AutomateCosmodrome && input.HasCosmodrome)
                        list.Add(kind);
                    break;
                case MissionTypeKind.Critical when pool[MissionBucket.Critical].Count == 0:
                case MissionTypeKind.Master when pool[MissionBucket.Master].Count == 0:
                    break;
                default:
                    list.Add(kind);
                    break;
            }
        }

        return list;
    }

    /// <summary>Selection for one mission type against the boards.</summary>
    public static SelectionResult Select(MissionTypeKind kind, CandidatePool pool, SelectionInput input, MissionBoards boards)
    {
        return input.Mode switch
        {
            RunMode.Leveling => SelectLeveling(pool, input, boards),
            RunMode.Research => SelectResearch(pool, input, boards),
            _ => SelectFirstOnBoard(OrderedList(kind, pool, input), boards.For(kind)),
        };
    }

    public static SelectionResult SelectFirstOnBoard(IEnumerable<MissionInfo> ordered, HashSet<ushort> board)
    {
        foreach (var m in ordered)
            if (board.Contains(m.Id))
                return SelectionResult.Accept(m.Id);
        return SelectionResult.None;
    }

    /// <summary>Leveling: every derived candidate is checked (not just the first), then rank-unlock fill-ins.</summary>
    public static SelectionResult SelectLeveling(CandidatePool pool, SelectionInput input, MissionBoards boards)
    {
        var anyNonCollectable = false;
        MissionInfo? blockedCollectable = null;
        foreach (var m in pool.Leveling)
        {
            var collectable = m.Has(MissionTraits.Collectable) || m.Has(MissionTraits.Reduction);
            if (collectable && !input.CollectablesUnlocked)
            {
                blockedCollectable ??= m;
                continue;
            }

            anyNonCollectable = true;
            if (boards.Basic.Contains(m.Id))
                return SelectionResult.Accept(m.Id);
        }

        if (!anyNonCollectable && blockedCollectable != null)
            return SelectionResult.Stop($"练级任务 {blockedCollectable} 需要收藏品功能，请先在摩杜纳完成解锁收藏品的任务。");

        var unlock = RankUnlockFill(input, boards, researchMode: false);
        return unlock is { } id ? SelectionResult.Accept(id) : SelectionResult.None;
    }

    public static int HighestBasicRank(SelectionInput input, MissionBoards boards)
    {
        var hi = 0;
        foreach (var id in boards.Basic)
            if (input.Catalog.Get(id) is { } m && !m.IsCritical && !m.IsProvisional)
                hi = Math.Max(hi, m.Rank);
        return hi;
    }

    /// <summary>
    /// Rank-unlock fill: pick a not-yet-completed unlock mission on the board so higher ranks open.
    /// Research mode additionally aims for A rank at level 100 (assumed 3 B golds and 5 B completions).
    /// </summary>
    public static ushort? RankUnlockFill(SelectionInput input, MissionBoards boards, bool researchMode)
    {
        var hi = HighestBasicRank(input, boards);
        var level = input.JobLevel(input.SelectedJob);
        IEnumerable<MissionInfo> OnBoard(int rank) => boards.Basic
            .Select(id => input.Catalog.Get(id))
            .Where(m => m != null && m.Rank == rank && ManualTables.IsUnlockMission(m) && m.InvolvesJob(input.SelectedJob))
            .Select(m => m!)
            .OrderBy(m => m.Id);
        ushort? FirstNot(int rank, CompletionState notState)
        {
            foreach (var m in OnBoard(rank))
            {
                var c = input.Completion(m.Id);
                if (notState == CompletionState.Gold ? c != CompletionState.Gold : c == CompletionState.None)
                    return m.Id;
            }

            return null;
        }

        if (researchMode && level >= 100 && hi < 4)
        {
            if (hi < 2)
                return FirstNot(1, CompletionState.Completed);
            if (hi < 3)
                return FirstNot(2, CompletionState.Completed);
            var bMissions = input.Catalog.OnTerritory(input.TerritoryId)
                .Where(m => m.Rank == 3 && ManualTables.IsUnlockMission(m) && m.InvolvesJob(input.SelectedJob)).ToArray();
            var golds = bMissions.Count(m => input.Completion(m.Id) == CompletionState.Gold);
            var done = bMissions.Count(m => input.Completion(m.Id) != CompletionState.None);
            if (golds < 3)
                return FirstNot(3, CompletionState.Gold);
            if (done < 5)
                return FirstNot(3, CompletionState.Completed);
            return null;
        }

        if (level >= 90 && hi < 3)
            return FirstNot(2, CompletionState.Completed);
        if (level >= 50 && hi < 2)
            return FirstNot(1, CompletionState.Completed);
        return null;
    }

    /// <summary>
    /// Research: rank each candidate by the time it saves. Critical missions are compared against
    /// their own board too, so "research allows critical" actually works.
    /// </summary>
    public static SelectionResult SelectResearch(CandidatePool pool, SelectionInput input, MissionBoards boards)
    {
        var research = input.Research;
        if (research is not { IsKnown: true })
            return SelectionResult.None;
        if (RankUnlockFill(input, boards, researchMode: true) is { } unlock)
            return SelectionResult.Accept(unlock);

        // Ranked by the time a mission saves until the next stage (spec 3.5: a quick gold beats a
        // long bronze); the top three go to the log.
        var ranked = ResearchMath.Rank(research, pool.All, m => OnResearchBoard(m, input, boards),
            id => input.Config.Missions.GetValueOrDefault(id), input.ProvenQuality);
        if (ranked.Count == 0)
            return SelectionResult.None;
        return new SelectionResult(SelectionKind.Accept, ranked[0].Mission.Id, $"研究候选：{string.Join("；", ranked.Take(3))}");
    }

    private static bool OnResearchBoard(MissionInfo m, SelectionInput input, MissionBoards boards)
        => (boards.Basic.Contains(m.Id) || boards.Provisional.Contains(m.Id)
            || (m.IsCritical && boards.Critical.Contains(m.Id)))
           && m.Jobs.All(j => input.JobLevel(j) >= m.DerivedLevel);

    /// <summary>
    /// Missions whose craft quality is worth proving now: on the board and with data that still
    /// counts; EX and EX+ first, because without a proof they are only a last resort.
    /// </summary>
    public static IEnumerable<MissionInfo> ResearchProofCandidates(CandidatePool pool, SelectionInput input, MissionBoards boards)
    {
        if (input.Research is not { IsKnown: true } research)
            return [];
        var gaps = ResearchMath.Gaps(research);
        return pool.All
            .Where(m => m.HasCrafterJob && !m.IsDualClass && m.Research.Any(r => gaps.ContainsKey(r.Type)) && OnResearchBoard(m, input, boards))
            .OrderByDescending(static m => m.Rank);
    }

    /// <summary>All-gold "wait for special missions": special work left but nothing standard to reroll.</summary>
    public static bool ShouldWaitForSpecial(SelectionInput input, CandidatePool pool)
        => input.Mode == RunMode.AllGold && pool.StandardCount == 0
           && pool.All.Any(m => (m.IsCritical || m.IsProvisional) && input.Completion(m.Id) != CompletionState.Gold);
}
