using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Core.Quests;
using Ruri.Core.Relic;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Reads the relic tool lines from the client sheets. The upgrade quests list every job's tools
/// and tokens in their script params ({JOB}_SDG_STEP_n = tool of step n, {JOB}_SDG_TOKEN_STEP_n[_A|_B]
/// = items handed in); the tokens come from CollectablesShopItem rewards (refine thresholds and
/// CollectablesShopRewardItem counts); crafted collectables from Recipe (ItemRequired = the tool to
/// wear). 天钢's first two steps, 辉煌's final tool and the parts of 天钢 gatherers are SpecialShop
/// exchanges. How many tokens a quest takes is in its objective text (<see cref="RelicQuestText"/>).
/// Facts from the CN client 2026.11.
/// </summary>
public sealed class RelicCatalogBuilder
{
    public static readonly uint[] SplendorousQuests = [70267, 70268, 70304, 70305, 70339, 70340];
    public static readonly uint[] SkysteelQuests = [69429, 69430, 69519];

    /// <summary>德尼斯: 天钢 → 天钢+1, 天钢+1 → 龙诗.</summary>
    public static readonly uint[] SkysteelExchangeShops = [1770066, 1770067];

    /// <summary>德尼斯 (10 raw items → 1 part) and 独臂擎天 (30 云冠 raw items → 1 auxiliary part).</summary>
    public const uint SkysteelPartShop = 1770303;
    public const uint SkysteelAuxiliaryShop = 1770332;

    public const uint SplendorousCollectablesShop = 3866631;
    public const uint SkysteelCollectablesShop = 3866625;
    public const uint SkysteelFinalCollectablesShop = 3866628;

    /// <summary>林贝丝: final materials → 辉煌 tool.</summary>
    public const uint ResplendentToolShop = 1770333;

    /// <summary>林贝丝's collectable window (交换辉煌工具用材料).</summary>
    public const uint ResplendentCollectablesShop = 3866630;

    public const uint SplendorousShopNpc = 1045069;  // 秦娜娜
    public const uint SkysteelShopNpc = 1032900;     // 德尼斯
    public const uint SkysteelFinalShopNpc = 1035014; // 独臂擎天
    public const uint ResplendentNpc = 1027566;      // 林贝丝
    public const uint EulmoreAnchorNpc = 1027544;    // 莫雯 (林贝丝 stands next to him)
    public const uint SkysteelAnchorNpc = 1032898;   // 内耶马尔 (德尼斯 stands next to him)

    private static readonly string[] JobKeys = ["CRP", "BSM", "ARM", "GSM", "LTW", "WVR", "ALC", "CUL", "MIN", "BTN", "FSH"];
    private static readonly Regex StepParam = new("^(?<job>[A-Z]{3})_SDG_STEP_(?<step>\\d+)$", RegexOptions.Compiled);
    private static readonly Regex TokenParam = new("^(?<job>[A-Z]{3})_SDG_TOKEN_STEP_(?<step>\\d+)(_(?<part>[AB]))?$", RegexOptions.Compiled);

    private readonly ExcelModule _excel;
    private readonly QuestCatalogBuilder _quests;
    private readonly Dictionary<uint, List<(uint Shop, int Tab, CollectablesShopItem Row, CollectablesShopRewardItem Reward)>> _byReward = [];
    private readonly ILookup<uint, Recipe> _recipes;
    private readonly Dictionary<uint, RelicTokenExchange> _exchanges = [];

    public RelicCatalogBuilder(ExcelModule excel, QuestCatalogBuilder quests)
    {
        _excel = excel ?? throw new ArgumentNullException(nameof(excel));
        _quests = quests ?? throw new ArgumentNullException(nameof(quests));
        var shopItems = excel.GetSubrowSheet<CollectablesShopItem>();
        var rewards = excel.GetSheet<CollectablesShopRewardItem>();
        foreach (var shop in excel.GetSheet<CollectablesShop>())
        {
            if (shop.RewardType != 2)
                continue;
            for (var tab = 0; tab < shop.ShopItems.Count; tab++)
            {
                var rowId = shop.ShopItems[tab].RowId;
                if (rowId == 0 || !shopItems.TryGetRow(rowId, out var rows))
                    continue;
                foreach (var row in rows)
                {
                    if (row.Item.RowId == 0 || rewards.GetRowOrDefault(row.CollectablesShopRewardScrip.RowId) is not { } reward || reward.Item.RowId == 0)
                        continue;
                    if (!_byReward.TryGetValue(reward.Item.RowId, out var list))
                        _byReward[reward.Item.RowId] = list = [];
                    list.Add((shop.RowId, tab, row, reward));
                }
            }
        }

        _recipes = excel.GetSheet<Recipe>().Where(static r => r.ItemResult.RowId != 0 && r.CraftType.RowId <= 7).ToLookup(static r => r.ItemResult.RowId);
        foreach (var shopId in new[] { SkysteelPartShop, SkysteelAuxiliaryShop })
        {
            if (excel.GetSheet<SpecialShop>().GetRowOrDefault(shopId) is not { } shop)
                continue;
            foreach (var entry in shop.Item)
            {
                // Only "n of one item for one part": anything else is not understood here.
                if (TryEntry(entry, out var receive, out var costs) && costs is [var cost] && receive.ReceiveCount == 1)
                {
                    _exchanges.TryAdd(receive.Item.RowId, new RelicTokenExchange(cost.ItemCost.RowId, ItemName(cost.ItemCost.RowId),
                        (int)cost.CurrencyCost, shopId, ShopNpcId(shopId), RawFromDiadem: shopId == SkysteelAuxiliaryShop));
                }
            }
        }
    }

    /// <summary>The NPC that opens a shop of the lines (0 = not one of them).</summary>
    public static uint ShopNpcId(uint shopId) => shopId switch
    {
        SplendorousCollectablesShop or 1770637 or 1770638 => SplendorousShopNpc,
        SkysteelCollectablesShop or SkysteelPartShop or 1770066 or 1770067 => SkysteelShopNpc,
        SkysteelFinalCollectablesShop or SkysteelAuxiliaryShop => SkysteelFinalShopNpc,
        ResplendentCollectablesShop or ResplendentToolShop => ResplendentNpc,
        _ => 0,
    };

    /// <summary>Where that NPC stands (德尼斯 and 林贝丝 have no position of their own: next to a neighbour).</summary>
    public QuestNpcLocation? ShopNpcFor(uint shopId) => ShopNpcId(shopId) switch
    {
        0 => null,
        SkysteelShopNpc => WithAnchor(SkysteelShopNpc, SkysteelAnchorNpc),
        ResplendentNpc => WithAnchor(ResplendentNpc, EulmoreAnchorNpc),
        var npc => _quests.Npc(npc),
    };

    /// <summary>Token counts of a quest from its objective text; empty when the text is not there.</summary>
    public IReadOnlyDictionary<uint, int> QuestTokenCounts(uint questId)
    {
        if (_excel.GetSheet<Quest>().GetRowOrDefault(questId)?.Id.ExtractText() is not { Length: > 0 } id)
            return new Dictionary<uint, int>();
        try
        {
            var result = new Dictionary<uint, int>();
            foreach (var row in _excel.GetSheet<RawRow>(name: $"quest/{(questId & 0xFFFF) / 100:000}/{id}"))
            {
                if (!row.ReadStringColumn(0).ExtractText().Contains("_TODO_", StringComparison.Ordinal))
                    continue;
                foreach (var (item, count) in RelicQuestText.Counts(row.ReadStringColumn(1).ToMacroString()))
                    result.TryAdd(item, count);
            }

            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No such sheet in this client: the known numbers are used.
            return new Dictionary<uint, int>();
        }
    }

    private string ItemName(uint id) => _excel.GetSheet<Item>().GetRowOrDefault(id)?.Name.ExtractText().Trim() ?? id.ToString();

    private static uint JobOf(string key) => (uint)(Array.IndexOf(JobKeys, key) + 8);

    /// <summary>The collectable that pays <paramref name="token"/>, with its tiers and (crafters) recipe.</summary>
    public RelicTokenSource? SourceOf(uint token, uint jobId)
    {
        if (!_byReward.TryGetValue(token, out var list) || list.Count == 0)
            return null;
        var (shop, tab, row, reward) = list[0];
        return MakeSource(shop, tab, row, reward, jobId);
    }

    private RelicTokenSource MakeSource(uint shop, int tab, CollectablesShopItem row, CollectablesShopRewardItem reward, uint jobId)
    {
        var refine = row.CollectablesShopRefine.ValueNullable;
        var thresholds = new[] { refine?.LowCollectability ?? 0, refine?.MidCollectability ?? 0, refine?.HighCollectability ?? 0 }.Select(static v => (int)v).ToArray();
        var rewards = new[] { (int)reward.RewardLow, reward.RewardMid, reward.RewardHigh };
        var recipe = _recipes[row.Item.RowId].FirstOrDefault(r => r.CraftType.RowId + 8 == jobId);
        return new RelicTokenSource(
            row.Item.RowId,
            ItemName(row.Item.RowId),
            shop,
            tab,
            thresholds,
            rewards,
            recipe.RowId,
            recipe.RowId == 0 ? 0 : recipe.ItemRequired.RowId,
            recipe.RowId != 0 && recipe.IsExpert,
            TabOrder(shop, tab));
    }

    /// <summary>
    /// Items of a CollectablesShop tab as the select callback counts them: natural order LevelMin desc, LevelMax desc,
    /// Stars desc, ItemId (seen on the scrip appraiser, 2026-11-22).
    /// </summary>
    private IReadOnlyList<string> TabOrder(uint shopId, int tab)
    {
        if (_excel.GetSheet<CollectablesShop>().GetRowOrDefault(shopId) is not { } shop || tab < 0 || tab >= shop.ShopItems.Count)
            return [];
        if (!_excel.GetSubrowSheet<CollectablesShopItem>().TryGetRow(shop.ShopItems[tab].RowId, out var rows))
            return [];
        return rows.Where(static r => r.Item.RowId != 0)
            .OrderByDescending(static r => r.LevelMin).ThenByDescending(static r => r.LevelMax).ThenByDescending(static r => r.Stars).ThenBy(static r => r.Item.RowId)
            .Select(r => ItemName(r.Item.RowId)).ToList();
    }

    /// <summary>Stages of the quest-based lines (莫雯卓越, 天钢 steps 3–5) parsed from the quests' params.</summary>
    public IReadOnlyList<RelicJobStage> QuestStages(RelicLine line, IEnumerable<uint> questIds)
    {
        var stages = new List<RelicJobStage>();
        foreach (var questId in questIds)
        {
            if (_excel.GetSheet<Quest>().GetRowOrDefault(questId) is not { } quest)
                continue;
            var counts = QuestTokenCounts(questId);
            var tools = new Dictionary<(uint Job, int Step), uint>();
            var tokens = new Dictionary<uint, List<(int Step, string Part, uint Item)>>();
            foreach (var p in quest.QuestParams)
            {
                var name = p.ScriptInstruction.ExtractText();
                if (p.ScriptArg == 0)
                    continue;
                if (StepParam.Match(name) is { Success: true } step && JobOf(step.Groups["job"].Value) is var job && job >= 8)
                {
                    tools[(job, int.Parse(step.Groups["step"].Value))] = p.ScriptArg;
                }
                else if (TokenParam.Match(name) is { Success: true } token && JobOf(token.Groups["job"].Value) is var tokenJob && tokenJob >= 8)
                {
                    if (!tokens.TryGetValue(tokenJob, out var list))
                        tokens[tokenJob] = list = [];
                    list.Add((int.Parse(token.Groups["step"].Value), token.Groups["part"].Value, p.ScriptArg));
                }
            }

            foreach (var job in tools.Keys.Select(static k => k.Job).Distinct().OrderBy(static j => j))
            {
                var steps = tools.Keys.Where(k => k.Job == job).Select(static k => k.Step).OrderBy(static s => s).ToList();
                if (steps.Count < 2)
                    continue;
                var from = tools[(job, steps[0])];
                var to = tools[(job, steps[^1])];
                var jobTokens = tokens.GetValueOrDefault(job) ?? [];
                var list = jobTokens.Select(t =>
                {
                    var source = SourceOf(t.Item, job);
                    var exchange = source is null ? _exchanges.GetValueOrDefault(t.Item) : null;
                    // The auxiliary parts are the second token, but come from an exchange as the first ones do.
                    var hidden = source is null && (exchange is null || exchange.RawFromDiadem);
                    var needed = counts.TryGetValue(t.Item, out var asked) ? asked : RelicToolPlanner.TokensNeeded(line, steps[0], job, hidden);
                    return new RelicToken(t.Item, ItemName(t.Item), needed, source, exchange);
                }).ToList();
                stages.Add(new RelicJobStage(line, steps[0], job, from, ItemName(from), to, ItemName(to), questId, list));
            }
        }

        return stages;
    }

    /// <summary>天钢 steps 1–2: SpecialShop exchanges (receive = next tool; costs = tool + tokens).</summary>
    public IReadOnlyList<RelicJobStage> SkysteelExchangeStages()
    {
        var stages = new List<RelicJobStage>();
        var step = 1;
        foreach (var shopId in SkysteelExchangeShops)
        {
            if (_excel.GetSheet<SpecialShop>().GetRowOrDefault(shopId) is not { } shop)
                continue;
            var entryIndex = -1;
            foreach (var entry in shop.Item)
            {
                entryIndex++;
                if (!TryEntry(entry, out var receive, out var costs))
                    continue;
                if (receive.Item.RowId == 0 || receive.Item.ValueNullable?.ClassJobUse.RowId is not { } jobId || jobId is < 8 or > 18)
                    continue;
                // The cheapest-by-count cost item that is a tool of the same job is the old tool.
                var toolIndex = costs.FindIndex(c => c.ItemCost.ValueNullable?.ClassJobUse.RowId == jobId && c.CurrencyCost == 1);
                if (toolIndex < 0)
                    continue;
                var tool = costs[toolIndex];
                var tokens = costs.Where(c => c.ItemCost.RowId != tool.ItemCost.RowId)
                    .Select(c => new RelicToken(c.ItemCost.RowId, ItemName(c.ItemCost.RowId), (int)c.CurrencyCost,
                        CraftSource(c.ItemCost.RowId, jobId), Hq: CostNeedsHq(shopId, entryIndex, c.ItemCost.RowId)))
                    .ToList();
                stages.Add(new RelicJobStage(RelicLine.Skysteel, step, jobId, tool.ItemCost.RowId, ItemName(tool.ItemCost.RowId),
                    receive.Item.RowId, ItemName(receive.Item.RowId), 0, tokens));
            }

            step++;
        }

        return stages;
    }

    // SpecialShop columns: 60 entries; then 3 cost slots of 4 columns of 60 each (item, count, HQ, collectability),
    // starting at column 481. The generated sheet has no name for the HQ flag.
    private const int ShopEntries = 60;
    private const int FirstCostColumn = 481;

    /// <summary>
    /// Whether the cost <paramref name="costItem"/> of entry <paramref name="entryIndex"/> must be HQ (天钢 step 2:
    /// crafters hand in HQ tokens; NQ ones made the game answer 无法进行交易，必要道具不足, 2026-11-29).
    /// </summary>
    private bool CostNeedsHq(uint shopId, int entryIndex, uint costItem)
    {
        if (entryIndex is < 0 or >= ShopEntries || _excel.GetSheet<RawRow>(name: "SpecialShop").GetRowOrDefault(shopId) is not { } row)
            return false;
        for (var slot = 0; slot < 3; slot++)
        {
            var itemColumn = FirstCostColumn + slot * 4 * ShopEntries + entryIndex;
            if ((uint)row.ReadInt32Column(itemColumn) == costItem)
                return row.ReadUInt8Column(itemColumn + 2 * ShopEntries) != 0;
        }

        return false;
    }

    /// <summary>
    /// First received item and the non-empty costs of a SpecialShop entry; false for empty entries
    /// (their collections can throw on access in Lumina).
    /// </summary>
    private static bool TryEntry(SpecialShop.ItemStruct entry, out SpecialShop.ItemStruct.ReceiveItemsStruct receive,
        out List<SpecialShop.ItemStruct.ItemCostsStruct> costs)
    {
        receive = default;
        costs = [];
        try
        {
            foreach (var r in entry.ReceiveItems)
            {
                if (r.Item.RowId != 0)
                {
                    receive = r;
                    break;
                }
            }

            if (receive.Item.RowId == 0)
                return false;
            costs = entry.ItemCosts.Where(static c => c.ItemCost.RowId != 0 && c.CurrencyCost > 0).ToList();
            return true;
        }
        catch (NullReferenceException)
        {
            return false;
        }
    }

    /// <summary>A plain (non-collectable) crafted token: its recipe for the job, no shop.</summary>
    private RelicTokenSource? CraftSource(uint item, uint jobId)
    {
        var recipe = _recipes[item].FirstOrDefault(r => r.CraftType.RowId + 8 == jobId);
        return recipe.RowId == 0
            ? null
            : new RelicTokenSource(item, ItemName(item), 0, -1, [], [1], recipe.RowId, recipe.ItemRequired.RowId, recipe.IsExpert);
    }

    /// <summary>辉煌工具 chains for the eight crafters (林贝丝's window, three collectables each).</summary>
    public IReadOnlyList<RelicChain> ResplendentChains()
    {
        var chains = new List<RelicChain>();
        var shopItems = _excel.GetSubrowSheet<CollectablesShopItem>();
        var rewards = _excel.GetSheet<CollectablesShopRewardItem>();
        var toolShop = _excel.GetSheet<SpecialShop>().GetRowOrDefault(ResplendentToolShop);
        if (_excel.GetSheet<CollectablesShop>().GetRowOrDefault(ResplendentCollectablesShop) is not { } shop)
            return chains;
        for (var tab = 0; tab < shop.ShopItems.Count && tab < 8; tab++)
        {
            var jobId = (uint)(tab + 8);
            var rowId = shop.ShopItems[tab].RowId;
            if (rowId == 0 || !shopItems.TryGetRow(rowId, out var rows))
                continue;
            var steps = new List<RelicChainStep>();
            foreach (var row in rows.OrderBy(static r => r.SubrowId))
            {
                var recipe = _recipes[row.Item.RowId].FirstOrDefault(r => r.CraftType.RowId + 8 == jobId);
                if (recipe.RowId == 0 || rewards.GetRowOrDefault(row.CollectablesShopRewardScrip.RowId) is not { } reward)
                    continue;
                // The chain material is the recipe ingredient that is not a crystal (ItemUICategory 59).
                var index = Enumerable.Range(0, recipe.Ingredient.Count)
                    .FirstOrDefault(i => recipe.Ingredient[i].RowId != 0 && recipe.Ingredient[i].ValueNullable?.ItemUICategory.RowId != 59, -1);
                if (index < 0)
                    continue;
                var material = recipe.Ingredient[index].RowId;
                var source = MakeSource(shop.RowId, tab, row, reward, jobId);
                steps.Add(new RelicChainStep(material, ItemName(material), recipe.AmountIngredient[index], row.Item.RowId, recipe.RowId,
                    source, reward.Item.RowId));
            }

            if (steps.Count == 0)
                continue;
            var final = steps[^1].RewardMaterialId;
            uint tool = 0;
            var needed = 60;
            if (toolShop is { } ts)
            {
                foreach (var entry in ts.Item)
                {
                    if (!TryEntry(entry, out var receive, out var costs))
                        continue;
                    var costIndex = costs.FindIndex(c => c.ItemCost.RowId == final);
                    if (costIndex < 0)
                        continue;
                    var cost = costs[costIndex];
                    tool = receive.Item.RowId;
                    needed = (int)cost.CurrencyCost;
                    break;
                }
            }

            chains.Add(new RelicChain(jobId, steps, final, needed, tool, ItemName(tool), ResplendentToolShop));
        }

        return chains;
    }

    public RelicLineCatalog Build(RelicLine line) => line switch
    {
        RelicLine.Splendorous => new RelicLineCatalog(line, _quests.Npc(1045068), _quests.Npc(SplendorousShopNpc),
            QuestStages(line, SplendorousQuests), [], 70266),
        RelicLine.Skysteel => new RelicLineCatalog(line, _quests.Npc(1032899), WithAnchor(SkysteelShopNpc, SkysteelAnchorNpc),
            SkysteelExchangeStages().Concat(QuestStages(line, SkysteelQuests)).ToList(), [], 69384),
        RelicLine.Resplendent => new RelicLineCatalog(line, null, WithAnchor(ResplendentNpc, EulmoreAnchorNpc), [], ResplendentChains(), 69139),
        _ => throw new ArgumentOutOfRangeException(nameof(line)),
    };

    /// <summary>NPCs without a Level row: walk to a neighbour, then find the NPC by id on the spot.</summary>
    private QuestNpcLocation? WithAnchor(uint npcId, uint anchorId)
    {
        var npc = _quests.Npc(npcId);
        if (npc is { HasPosition: true })
            return npc;
        var anchor = _quests.Npc(anchorId);
        return npc is null || anchor is null ? npc : npc with { TerritoryId = anchor.TerritoryId, Position = anchor.Position };
    }
}
