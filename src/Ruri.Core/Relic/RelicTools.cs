using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Ruri.Core.Quests;

namespace Ruri.Core.Relic;

/// <summary>The three DoH/DoL relic tool lines (古武).</summary>
public enum RelicLine
{
    /// <summary>莫雯卓越工具 (6.x, 水晶都 乔菈·佐): 卓越 → … → 领航星.</summary>
    Splendorous = 0,

    /// <summary>天钢工具 (5.x, 伊修加德): 天钢 → … → 天工.</summary>
    Skysteel = 1,

    /// <summary>辉煌工具 (5.5, 游末邦 林贝丝): crafters only, a chain of three collectables.</summary>
    Resplendent = 2,
}

/// <summary>Where a token comes from: a collectable handed in at a CollectablesShop, or gathered directly.</summary>
public sealed record RelicTokenSource(
    uint CollectableItemId,
    string CollectableName,
    uint ShopId,
    int Tab,
    IReadOnlyList<int> Thresholds,
    IReadOnlyList<int> Rewards,
    uint RecipeId = 0,
    uint ToolRequired = 0,
    bool Expert = false,
    IReadOnlyList<string>? TabOrder = null)
{
    /// <summary>Tokens a hand-in at the best tier gives.</summary>
    public int TopReward => RewardFor(TopThreshold);

    /// <summary>The highest collectability tier (the target for crafting / gathering).</summary>
    public int TopThreshold => Thresholds.Where(static t => t > 0).DefaultIfEmpty(0).Max();

    public int LowThreshold => Thresholds.Where(static t => t > 0).DefaultIfEmpty(0).Min();

    /// <summary>Tokens a hand-in of <paramref name="collectability"/> gives (0 below the lowest tier).</summary>
    public int RewardFor(int collectability)
    {
        // Plain crafted tokens (no collectable tiers): one per craft.
        if (Thresholds.Count == 0)
            return Rewards.Count > 0 ? Rewards[0] : 1;
        var reward = 0;
        for (var i = 0; i < Thresholds.Count && i < Rewards.Count; i++)
        {
            if (Thresholds[i] > 0 && collectability >= Thresholds[i])
                reward = Rewards[i];
        }

        return reward;
    }
}

/// <summary>A token swapped at an NPC for plain gathered items (天钢 gatherers: 10 黑碧玺 → 1 part).</summary>
public sealed record RelicTokenExchange(uint RawItemId, string RawName, int PerToken, uint ShopId, uint NpcId, bool RawFromDiadem = false)
{
    /// <summary>Raw items still to gather for <paramref name="missing"/> tokens with <paramref name="rawHeld"/> in the bag.</summary>
    public int RawMissing(int missing, int rawHeld) => Math.Max(0, Math.Max(0, missing) * Math.Max(1, PerToken) - Math.Max(0, rawHeld));
}

/// <summary>A token item a stage hands in, and how many.</summary>
/// <param name="Hq">Only HQ copies count (天钢 step 2 crafter tokens, 2026-11-29: NQ ones made the shop answer 必要道具不足).</param>
public sealed record RelicToken(uint ItemId, string Name, int Needed, RelicTokenSource? Source, RelicTokenExchange? Exchange = null, bool Hq = false)
{
    /// <summary>Key into held counts: HQ copies are kept under the game's HQ id (item + 1,000,000).</summary>
    public uint CountKey => Hq ? ItemId + HqOffset : ItemId;

    public const uint HqOffset = 1_000_000;

    /// <summary>Hidden gathering items (灵砂 / 碎晶 / 沥青…) have no collectable: they are gathered as they are.</summary>
    public bool GatheredDirectly => Source is null && Exchange is null;
}

/// <summary>
/// The client's quest objective text names the tool and how many tokens of which item the quest
/// takes, per job ("收集60个&lt;sheet(Item,38772,0)&gt;" or "&lt;sheet(Item,41270,0)&gt;60个"). The sheets
/// have the numbers nowhere else.
/// </summary>
public static class RelicQuestText
{
    private static readonly Regex Colors = new("<(edge)?colortype[^>]*>", RegexOptions.Compiled);

    private static readonly Regex Count = new(
        @"(?<n>\d+)个<sheet\(Item,(?<id>\d+),\d+\)>|<sheet\(Item,(?<id>\d+),\d+\)>(?<n>\d+)个", RegexOptions.Compiled);

    /// <summary>Item id → how many the objective asks for.</summary>
    public static IReadOnlyDictionary<uint, int> Counts(string? macroText)
    {
        var result = new Dictionary<uint, int>();
        if (string.IsNullOrEmpty(macroText))
            return result;
        foreach (Match match in Count.Matches(Colors.Replace(macroText, string.Empty)))
        {
            if (uint.TryParse(match.Groups["id"].Value, out var id) && int.TryParse(match.Groups["n"].Value, out var count) && count > 0)
                result[id] = count;
        }

        return result;
    }
}

/// <summary>Which row of the hand-in window an item has.</summary>
public static class RelicHandInRows
{
    /// <summary>
    /// Rows to try, best first. The select callback counts the rows the window offers in their natural
    /// order (<paramref name="tabOrder"/>), without locked stages and whatever is drawn on top because it
    /// is held (seen live 2026-11-24: 座椅 drawn first, selected by 1). Empty when the window was read and
    /// does not list the item: then nothing may be pressed.
    /// </summary>
    public static IReadOnlyList<int> Candidates(IReadOnlyList<string> labels, string itemName, IReadOnlyList<string>? tabOrder)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var wanted = QuestMenuText.Normalize(itemName);
        if (labels.Count == 0 || wanted.Length == 0)
            return [];
        var names = labels.Select(QuestMenuText.Normalize).ToList();
        var shown = names.IndexOf(wanted);
        if (shown < 0)
            shown = names.FindIndex(n => n.Contains(wanted, StringComparison.Ordinal));
        if (shown < 0)
            return [];
        var offered = (tabOrder ?? []).Select(QuestMenuText.Normalize)
            .Where(name => names.Any(n => n == name || n.StartsWith(name, StringComparison.Ordinal))).ToList();
        var natural = offered.Count == names.Count ? offered.IndexOf(wanted) : -1;
        var best = natural < 0 || natural == shown ? new List<int> { shown } : [natural, shown];
        // Then every other row: the order the callback counts in is not always the one guessed (2026-11-29, 辉煌 刻木:
        // [第一次 | 第三次 | 第二次] shown, 0 selected 第三次, 1 selected 第二次). A wrong row hands nothing in.
        best.AddRange(Enumerable.Range(0, names.Count).Where(i => !best.Contains(i)));
        return best;
    }
}

/// <summary>One upgrade step of one job: hand in the tokens (and the tool) at the quest NPC to get the next tool.</summary>
public sealed record RelicJobStage(
    RelicLine Line,
    int Step,
    uint JobId,
    uint FromTool,
    string FromToolName,
    uint ToTool,
    string ToToolName,
    uint QuestId,
    IReadOnlyList<RelicToken> Tokens)
{
    /// <summary>Stages that are exchanged at a shop instead of a quest (天钢 first two steps).</summary>
    public bool ExchangeOnly => QuestId == 0;
}

/// <summary>Where a job stands on a line and what the next stage still needs.</summary>
public sealed record RelicJobProgress(uint JobId, RelicJobStage? Next, bool Finished, bool HasNoTool, IReadOnlyDictionary<uint, int> TokensHeld)
{
    public int Missing(RelicToken token) => Math.Max(0, token.Needed - TokensHeld.GetValueOrDefault(token.CountKey));
}

/// <summary>Pure planning for the relic tool lines.</summary>
public static class RelicToolPlanner
{
    public static string LineName(RelicLine line) => line switch
    {
        RelicLine.Splendorous => "莫雯卓越工具",
        RelicLine.Skysteel => "天钢工具",
        RelicLine.Resplendent => "辉煌工具",
        _ => line.ToString(),
    };

    /// <summary>
    /// Tokens each upgrade quest asks for when the quest's objective text cannot be read
    /// (<see cref="RelicQuestText"/> is the source; these are its numbers of the CN client 2026.11).
    /// <paramref name="hidden"/> = the token without a collectable (碎晶 / 灵砂 / auxiliary part).
    /// </summary>
    public static int TokensNeeded(RelicLine line, int step, uint jobId, bool hidden)
    {
        var fisher = jobId == 18;
        var gatherer = jobId is 16 or 17;
        return (line, step) switch
        {
            // 卓越→改良型, →水晶, →乔菈水晶, →乔菈卓绝, →远见, →领航星.
            (RelicLine.Splendorous, 1) => gatherer ? 180 : 60,
            (RelicLine.Splendorous, 2 or 3 or 4) => gatherer ? 210 : fisher ? 80 : 90,
            (RelicLine.Splendorous, 5 or 6) => gatherer ? 220 : fisher ? 170 : 60,
            // 龙诗→改良型, 改良型→天诗, 天诗→天工.
            (RelicLine.Skysteel, 3) => gatherer ? hidden ? 180 : 50 : fisher ? 6 : 90,
            (RelicLine.Skysteel, 4) => gatherer ? hidden ? 200 : 60 : fisher ? 7 : 105,
            (RelicLine.Skysteel, 5) => gatherer ? hidden ? 25 : 250 : fisher ? 200 : 60,
            (RelicLine.Resplendent, _) => 60,
            _ => 0,
        };
    }

    /// <summary>
    /// The job's next stage: the last stage whose resulting tool is owned is done; the stage after it
    /// is next. Owning none of the line's tools means the line has not started for this job.
    /// </summary>
    public static RelicJobProgress Progress(uint jobId, IReadOnlyList<RelicJobStage> stages, Func<uint, bool> owns, Func<uint, int> held)
    {
        ArgumentNullException.ThrowIfNull(stages);
        ArgumentNullException.ThrowIfNull(owns);
        ArgumentNullException.ThrowIfNull(held);
        var own = stages.Where(s => s.JobId == jobId).OrderBy(static s => s.Step).ToList();
        if (own.Count == 0)
            return new RelicJobProgress(jobId, null, false, true, new Dictionary<uint, int>());
        var doneIndex = -1;
        for (var i = own.Count - 1; i >= 0; i--)
        {
            if (owns(own[i].ToTool))
            {
                doneIndex = i;
                break;
            }
        }

        var tokens = own.SelectMany(static s => s.Tokens).Select(static t => t.ItemId).Distinct().ToDictionary(static id => id, held);
        if (doneIndex == own.Count - 1)
            return new RelicJobProgress(jobId, null, true, false, tokens);
        var next = own[doneIndex + 1];
        var hasTool = owns(next.FromTool);
        return new RelicJobProgress(jobId, next, false, !hasTool, tokens);
    }

    /// <summary>Hand-ins of the source collectable still needed for a token (best tier assumed).</summary>
    public static int CollectablesNeeded(RelicToken token, int held)
    {
        var missing = Math.Max(0, token.Needed - held);
        if (missing == 0 || token.Source is not { } source)
            return token.Source is null ? missing : 0;
        var per = Math.Max(1, source.TopReward);
        return (missing + per - 1) / per;
    }

    /// <summary>Everything a number of crafts uses, without crystals when told so.</summary>
    public static IReadOnlyDictionary<uint, int> MaterialTotals(IEnumerable<(uint ItemId, int PerCraft)> ingredients, int crafts, bool crystals = true)
    {
        ArgumentNullException.ThrowIfNull(ingredients);
        var result = new Dictionary<uint, int>();
        foreach (var (id, per) in ingredients)
        {
            if (id == 0 || per <= 0 || crafts <= 0 || (!crystals && id is >= 2 and <= 19))
                continue;
            result[id] = result.GetValueOrDefault(id) + per * crafts;
        }

        return result;
    }

    /// <summary>Total of a currency the remaining collectables need (one scrip material per craft).</summary>
    public static int ScripCost(int crafts, int unitCost) => Math.Max(0, crafts) * Math.Max(0, unitCost);

    /// <summary>
    /// 辉煌工具: crafts of each of the three collectables (material k → part k → material k+1),
    /// working back from the 60 final materials. <paramref name="held"/> = materials held per step
    /// (index 0 = first material … 3 = final material); <paramref name="perCraft"/> = materials one
    /// craft of step k uses; <paramref name="reward"/> = materials of step k+1 one best-tier hand-in gives.
    /// Returns crafts per step and the first materials to buy.
    /// </summary>
    public static (int[] Crafts, int BuyFirst) ChainPlan(int finalNeeded, IReadOnlyList<int> held, IReadOnlyList<int> perCraft, IReadOnlyList<int> reward)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(perCraft);
        ArgumentNullException.ThrowIfNull(reward);
        var steps = perCraft.Count;
        var crafts = new int[steps];
        var need = Math.Max(0, finalNeeded - held.ElementAtOrDefault(steps));
        for (var k = steps - 1; k >= 0; k--)
        {
            var per = Math.Max(1, reward.ElementAtOrDefault(k));
            crafts[k] = (need + per - 1) / per;
            need = Math.Max(0, crafts[k] * Math.Max(1, perCraft.ElementAtOrDefault(k)) - held.ElementAtOrDefault(k));
        }

        return (crafts, need);
    }
}

/// <summary>辉煌工具 chain step k: craft the collectable from material k, hand it in for material k+1.</summary>
public sealed record RelicChainStep(uint MaterialId, string MaterialName, int PerCraft, uint CollectableId, uint RecipeId, RelicTokenSource Source, uint RewardMaterialId);

/// <summary>辉煌工具 for one crafter: three chain steps, then the final materials buy the tool.</summary>
public sealed record RelicChain(uint JobId, IReadOnlyList<RelicChainStep> Steps, uint FinalMaterialId, int FinalNeeded, uint ToolItemId, string ToolName, uint ToolShopId);

/// <summary>Everything the 古武 page and runner need for one line, read from the client sheets.</summary>
public sealed record RelicLineCatalog(
    RelicLine Line,
    Ruri.Core.Quests.QuestNpcLocation? QuestNpc,
    Ruri.Core.Quests.QuestNpcLocation? ShopNpc,
    IReadOnlyList<RelicJobStage> Stages,
    IReadOnlyList<RelicChain> Chains,
    uint PrerequisiteQuestId)
{
    public IReadOnlyList<RelicJobStage> StagesFor(uint jobId) => Stages.Where(s => s.JobId == jobId).OrderBy(static s => s.Step).ToList();

    /// <summary>Every tool item of the line for a job (owned-tool detection).</summary>
    public IEnumerable<uint> ToolsFor(uint jobId)
        => StagesFor(jobId).SelectMany(static s => new[] { s.FromTool, s.ToTool })
            .Concat(Chains.Where(c => c.JobId == jobId).Select(static c => c.ToolItemId))
            .Where(static id => id != 0).Distinct();
}
