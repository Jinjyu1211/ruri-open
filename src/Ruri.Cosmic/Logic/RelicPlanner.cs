using System.Globalization;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

/// <summary>One job's row in the cosmic tool (肝武) run: level, research state, whether it is ticked.</summary>
public sealed record RelicJob(byte Job, int Level, ResearchInfo Research, bool Selected = true);

public enum RelicDecisionKind : byte
{
    /// <summary>Work this job on the current planet (research mode; the engine turns in by itself).</summary>
    Work,

    /// <summary>The job's tool level needs a higher class level first (cosmic leveling).</summary>
    Level,

    /// <summary>Every ticked job reached the current planet's cap: the next planet is needed.</summary>
    NextPlanet,

    /// <summary>Every ticked job is at stage 20.</summary>
    AllDone,

    /// <summary>Research cannot be read (not on a planet, module not loaded).</summary>
    Unknown,
}

public readonly record struct RelicDecision(RelicDecisionKind Kind, byte Job = 0, MoonInfo? Planet = null, string Reason = "");

/// <summary>The 选择目的地 window (WKSPlanetSelect): its planet names in order, unlocked bits, selected index.</summary>
public sealed record PlanetSelectState(IReadOnlyList<string> Names, int UnlockedMask, int SelectedIndex);

/// <summary>
/// Keeps one 肝武 run from travelling in circles: only towards a higher cap, and each hop between
/// two planets once per run.
/// </summary>
public sealed class RelicTravelGuard
{
    private readonly HashSet<(ushort From, ushort To)> _hops = [];

    /// <summary>Records the hop and returns null, or the reason it must not be made.</summary>
    public string? TryBegin(uint fromTerritory, MoonInfo? target)
    {
        if (target is null)
            return "不知道要去哪个星球。";
        if (MoonRegistry.ByTerritory(fromTerritory) is not { } from)
            return "不在宇宙探索星球上，不能换星球。";
        if (target.MaxResearchStage <= from.MaxResearchStage)
            return $"{target.ChineseName}的上限不比{from.ChineseName}高，不用过去。";
        return _hops.Add((from.TerritoryId, target.TerritoryId))
            ? null
            : $"这次已经从{from.ChineseName}去过一次{target.ChineseName}，不再来回换。";
    }
}

/// <summary>
/// Order and gates of the cosmic tool run. One job is worked to
/// the planet's cap before the next (the completed-tool bonus rewards finishing a tool first);
/// jobs are taken in the owner's order.
/// </summary>
public static class RelicPlanner
{
    public const byte FinalStage = MoonRegistry.GlobalMaxResearchStage;

    /// <summary>Default order: miner, botanist, fisher, then the eight crafters.</summary>
    public static readonly IReadOnlyList<byte> DefaultOrder =
        [CosmicJobs.Miner, CosmicJobs.Botanist, CosmicJobs.Fisher, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>
    /// Class level the tool of a stage needs to be equipped: v0.1 10, v0.2–v0.8 30/50/60/70/80/90/100,
    /// Cosmic and later 100 (wiki table; the client decides in the end).
    /// </summary>
    public static int LevelForStage(byte stage) => stage switch
    {
        <= 1 => 10,
        2 => 30,
        3 => 50,
        4 => 60,
        5 => 70,
        6 => 80,
        7 => 90,
        _ => 100,
    };

    /// <summary>The planet whose cap is the first one above <paramref name="stage"/>.</summary>
    public static MoonInfo PlanetFor(byte stage)
        => MoonRegistry.All.FirstOrDefault(moon => stage < moon.MaxResearchStage) ?? MoonRegistry.Auxesia;

    /// <summary>The job still open on this planet: below the cap (or able to turn in up to it).</summary>
    public static bool OpenHere(RelicJob job, byte planetCap)
        => job.Research.IsKnown && job.Research.Stage < Math.Min(planetCap, FinalStage);

    public static RelicDecision Decide(IReadOnlyList<RelicJob> ordered, uint territoryId)
    {
        var planet = MoonRegistry.ByTerritory(territoryId);
        var ticked = ordered.Where(static job => job.Selected).ToArray();
        if (ticked.Length == 0)
            return new(RelicDecisionKind.AllDone, Reason: "没有勾选职业。");
        if (planet is null)
            return new(RelicDecisionKind.Unknown, Reason: "不在宇宙探索星球上，读不到研究进度。");
        if (ticked.Any(static job => !job.Research.IsKnown))
            return new(RelicDecisionKind.Unknown, Reason: "研究进度暂时读不到。");
        if (ticked.All(static job => job.Research.Stage >= FinalStage))
            return new(RelicDecisionKind.AllDone, Reason: "勾选的职业都到 20 阶了。");

        foreach (var job in ticked)
        {
            if (!OpenHere(job, planet.MaxResearchStage))
                continue;
            var nextStage = (byte)(job.Research.Stage + 1);
            if (job.Level < LevelForStage(nextStage))
                return new(RelicDecisionKind.Level, job.Job, planet,
                    $"{CosmicJobs.Name(job.Job)} {job.Level} 级，下一阶工具要 {LevelForStage(nextStage)} 级。");
            return new(RelicDecisionKind.Work, job.Job, planet);
        }

        // Everyone left is capped here: the next planet is the lowest one somebody still needs.
        var behind = ticked.Where(static job => job.Research.Stage < FinalStage).OrderBy(static job => job.Research.Stage).First();
        var next = PlanetFor(behind.Research.Stage);
        return new(RelicDecisionKind.NextPlanet, behind.Job, next,
            $"本星球（{planet.ChineseName}）勾选的职业都到上限 {planet.MaxResearchStage} 阶了，接下来去{next.ChineseName}。");
    }

    private const int PlanetNameValue = 16;
    private const int PlanetMaskValue = 21;
    private const int PlanetSelectedValue = 23;

    /// <summary>
    /// Reads WKSPlanetSelect from an AtkValue dump ("0:1 1:'text' 2:3u …"): 16–19 planet names,
    /// 21 unlocked bits, 23 selected index. Null when the dump does not have that shape.
    /// </summary>
    public static PlanetSelectState? ParsePlanetSelect(string dump)
    {
        var values = ParseAtkDump(dump);
        if (values.Count <= PlanetSelectedValue)
            return null;
        var names = values.Skip(PlanetNameValue).Take(MoonRegistry.All.Count).ToArray();
        if (names.Any(static name => !name.IsText) || names.All(static name => name.Value.Length == 0)
            || !TryNumber(values[PlanetMaskValue], out var mask) || !TryNumber(values[PlanetSelectedValue], out var selected))
            return null;
        // Bits or an index beyond the four names mean the window is not the one described above.
        if (mask >= 1 << names.Length || selected >= names.Length)
            return null;
        return new(names.Select(static name => name.Value).ToArray(), mask, selected);
    }

    /// <summary>The planet's index in the window, or -1 when it is missing or not unique.</summary>
    public static int PlanetIndex(PlanetSelectState state, MoonInfo planet)
    {
        var found = -1;
        for (var i = 0; i < state.Names.Count; i++)
        {
            if (!string.Equals(ShortName(state.Names[i]), ShortName(planet.ChineseName), StringComparison.Ordinal))
                continue;
            if (found >= 0)
                return -1;
            found = i;
        }

        return found;
    }

    /// <summary>Why the planet cannot be chosen in this window, or null with its index.</summary>
    public static string? RefusePlanet(PlanetSelectState? state, MoonInfo planet, out int index)
    {
        index = -1;
        if (state is null)
            return "选星球窗口的内容读不出来。";
        index = PlanetIndex(state, planet);
        if (index < 0)
            return $"选星球窗口里没有找到{planet.ChineseName}（可能还没解锁）。";
        return (state.UnlockedMask & (1 << index)) != 0 ? null : $"{planet.ChineseName}还没解锁，请先在游戏里开放它。";
    }

    /// <summary>The window says 法恩娜 where the registry says 法恩娜行星.</summary>
    private static string ShortName(string name)
    {
        var trimmed = name.Trim();
        return trimmed.EndsWith("行星", StringComparison.Ordinal) ? trimmed[..^2] : trimmed;
    }

    private static bool TryNumber((bool IsText, string Value) value, out int number)
    {
        number = -1;
        return !value.IsText
               && int.TryParse(value.Value.TrimEnd('u'), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    /// <summary>Values of a dump in order; stops at the first one that is out of shape.</summary>
    private static List<(bool IsText, string Value)> ParseAtkDump(string dump)
    {
        var values = new List<(bool, string)>();
        var at = 0;
        while (at < dump.Length)
        {
            var prefix = $"{values.Count}:";
            if (string.CompareOrdinal(dump, at, prefix, 0, prefix.Length) != 0)
                break;
            at += prefix.Length;
            var isText = at < dump.Length && dump[at] == '\'';
            var start = isText ? at + 1 : at;
            // Texts may hold spaces and quotes: a value ends where the next index starts.
            var next = $"{values.Count + 1}:";
            var separator = (isText ? "' " : " ") + next;
            var end = dump.IndexOf(separator, start, StringComparison.Ordinal);
            if (end < 0)
            {
                values.Add((isText, isText ? dump[start..].TrimEnd('\'') : dump[start..]));
                break;
            }

            values.Add((isText, dump[start..end]));
            at = end + separator.Length - next.Length;
        }

        return values;
    }

    /// <summary>What a job still lacks for its next stage, e.g. "I 120 / III 40"; empty when ready or unknown.</summary>
    public static string Missing(ResearchInfo research)
    {
        if (!research.IsKnown)
            return string.Empty;
        var parts = research.Types.Where(static t => t.Current < t.Needed)
            .Select(static t => $"{Roman(t.Type)} {t.Needed - t.Current}");
        return string.Join(" / ", parts);
    }

    public static string Roman(byte type) => type switch
    {
        1 => "I",
        2 => "II",
        3 => "III",
        4 => "IV",
        5 => "V",
        6 => "VI",
        7 => "VII",
        _ => type.ToString(),
    };
}
