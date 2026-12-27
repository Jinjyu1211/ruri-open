using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Core.Progression;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Reads the progression catalogs from the client sheets (no Dalamud dependency): SpecialShop
/// entries paid with scrips/tomestones, the collectable appraiser (CollectablesShop), the
/// gathering log (GatheringNotebookList) and the class quests that unlock actions.
/// </summary>
public static class ProgressionCatalogBuilder
{
    private const uint SpecialShopFirst = 0x1B0000, SpecialShopLast = 0x1BFFFF;
    private const uint CollectablesShopFirst = 0x3B0000, CollectablesShopLast = 0x3BFFFF;
    private const uint TopicSelectFirst = 0x320000, TopicSelectLast = 0x32FFFF;
    private const uint PreHandlerFirst = 0x360000, PreHandlerLast = 0x36FFFF;
    private const uint InclusionShopFirst = 0x3A0000, InclusionShopLast = 0x3AFFFF;
    private const uint CustomTalkFirst = 0x0B0000, CustomTalkLast = 0x0BFFFF;

    /// <summary>
    /// The Eulmore collectable appraiser (收藏品交易员). Appraisers open the turn-in window from a
    /// CustomTalk script, which the sheets do not link to the shop, so every NPC sharing this
    /// NPC's CustomTalk is an appraiser.
    /// </summary>
    public const uint AnchorAppraiserNpcId = 1027542;

    /// <summary>The "收集品納品" (turn-in) CollectablesShop row in the 2026.11 CN client.</summary>
    public const uint TurnInShopFallbackId = 3866626;

    /// <summary>秦娜娜 (水晶都): 卓越 tools, 特选 materials, 卓越丸子.</summary>
    private static readonly uint[] SplendorousScripShops = [1770637, 1770638];

    private const uint MaxLogPageRow = 2200;
    private const byte CurrencyTypeTomestone = 4;
    private const byte CurrencyTypeScrip = 16;

    /// <summary>Eulmore first: one aetheryte teleport, no aethernet hop.</summary>
    private static readonly ShopNpc[] KnownAppraisers =
    [
        new(AnchorAppraiserNpcId, string.Empty, 820, string.Empty, new Vector3(16.94f, 82.05f, -19.177f)),
        new(0, string.Empty, 1186, string.Empty, new Vector3(-162.17f, 0.9219f, -30.458f)),
    ];

    public static ProgressionCatalogs Build(ExcelModule excel, IEnumerable<uint> classQuestIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(excel);
        var items = excel.GetSheet<Item>();
        string ItemName(uint id) => items.GetRowOrDefault(id)?.Name.ExtractText().Trim() ?? id.ToString();

        var npcPositions = ReadNpcPositions(excel, cancellationToken);
        var residents = excel.GetSheet<ENpcResident>();
        var territories = excel.GetSheet<TerritoryType>();
        ShopNpc Npc(uint id)
        {
            npcPositions.TryGetValue(id, out var where);
            var territoryName = territories.GetRowOrDefault(where.Territory)?.PlaceName.ValueNullable?.Name.ExtractText().Trim() ?? string.Empty;
            return new ShopNpc(id, residents.GetRowOrDefault(id)?.Singular.ExtractText().Trim() ?? string.Empty,
                where.Territory, territoryName, where.Position);
        }

        // Shops per NPC (directly or through topic / pre-handler menus).
        var topics = excel.GetSheet<TopicSelect>();
        var preHandlers = excel.GetSheet<PreHandler>();
        var inclusion = new InclusionResolver(excel);
        var npcsByShop = new Dictionary<uint, List<uint>>();
        var anchorTalks = excel.GetSheet<ENpcBase>().GetRowOrDefault(AnchorAppraiserNpcId) is { } anchor
            ? anchor.ENpcData.Select(static d => d.RowId).Where(static id => id is >= CustomTalkFirst and <= CustomTalkLast).ToHashSet()
            : [];
        var appraiserIds = new List<uint>();
        foreach (var npc in excel.GetSheet<ENpcBase>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var shops = new HashSet<uint>();
            foreach (var data in npc.ENpcData)
            {
                CollectShops(data.RowId, topics, preHandlers, inclusion, shops, 0);
                if (anchorTalks.Contains(data.RowId) && npcPositions.ContainsKey(npc.RowId) && !appraiserIds.Contains(npc.RowId))
                    appraiserIds.Add(npc.RowId);
            }
            foreach (var shop in shops)
            {
                if (!npcsByShop.TryGetValue(shop, out var list))
                    npcsByShop[shop] = list = [];
                list.Add(npc.RowId);
            }
        }

        // Tomestone index (SpecialShop UseCurrencyType 4) → item id.
        var tomestoneByIndex = new Dictionary<uint, uint>();
        foreach (var row in excel.GetSheet<TomestonesItem>())
        {
            if (row.Tomestones.RowId != 0 && row.Item.RowId != 0)
                tomestoneByIndex[row.Tomestones.RowId] = row.Item.RowId;
        }

        var tomestoneItems = excel.GetSheet<TomestonesItem>().Select(static row => row.Item.RowId).Where(static id => id != 0).ToHashSet();
        uint ResolveCost(uint shopId, byte currencyType, uint costId)
        {
            // 秦娜娜's two shops say "tomestone" (type 4) but count in scrips (巧手工票 / 大地工票).
            if (SplendorousScripShops.Contains(shopId))
                return ScripIds.FromCurrencyIndex(costId);
            if (costId >= 100)
                return ScripIds.IsScrip(costId) || tomestoneItems.Contains(costId) ? costId : 0;
            return currencyType switch
            {
                CurrencyTypeScrip => ScripIds.FromCurrencyIndex(costId),
                CurrencyTypeTomestone => tomestoneByIndex.GetValueOrDefault(costId),
                _ => 0,
            };
        }

        var npcsById = new Dictionary<uint, ShopNpc>();
        IReadOnlyList<uint> NpcsOf(uint shopId)
        {
            if (!npcsByShop.TryGetValue(shopId, out var list))
                return [];
            foreach (var id in list)
                npcsById.TryAdd(id, Npc(id));
            // NPCs with a known position first: purchase helpers can only walk to those.
            return list.OrderBy(id => npcPositions.ContainsKey(id) ? 0 : 1).ToArray();
        }

        // Scrip-exchange windows: where each special shop sits, and which NPCs open the window.
        var routesByShop = new Dictionary<uint, List<ExchangeRoute>>();
        foreach (var (windowId, npcs) in npcsByShop.Where(static pair => pair.Key is >= InclusionShopFirst and <= InclusionShopLast))
        {
            var ordered = npcs.OrderBy(id => npcPositions.ContainsKey(id) ? 0 : 1).ToArray();
            foreach (var id in ordered)
                npcsById.TryAdd(id, Npc(id));
            foreach (var (special, page, sub) in inclusion.Layout(windowId))
            {
                if (!routesByShop.TryGetValue(special, out var list))
                    routesByShop[special] = list = [];
                list.Add(new ExchangeRoute(windowId, page, sub, ordered));
            }
        }

        var offers = new List<ExchangeOffer>();
        foreach (var shop in excel.GetSheet<SpecialShop>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (shop.RequiredFestival.RowId != 0 || !npcsByShop.ContainsKey(shop.RowId))
                continue;
            var shopName = shop.Name.ExtractText().Trim();
            foreach (var entry in shop.Item)
            {
                var receives = entry.ReceiveItems.Where(static r => r.Item.RowId != 0 && r.ReceiveCount > 0).ToArray();
                var costs = entry.ItemCosts.Where(static c => c.ItemCost.RowId != 0 && c.CurrencyCost > 0).ToArray();
                if (receives.Length != 1 || costs.Length != 1 || costs[0].CollectabilityCost != 0)
                    continue;
                var costItem = ResolveCost(shop.RowId, shop.UseCurrencyType, costs[0].ItemCost.RowId);
                if (costItem == 0)
                    continue;
                offers.Add(new ExchangeOffer
                {
                    ShopId = shop.RowId,
                    ShopName = shopName,
                    ItemId = receives[0].Item.RowId,
                    ItemName = ItemName(receives[0].Item.RowId),
                    ReceiveCount = (int)receives[0].ReceiveCount,
                    CostItemId = costItem,
                    CostName = ItemName(costItem),
                    UnitCost = (int)costs[0].CurrencyCost,
                    NpcIds = NpcsOf(shop.RowId),
                    Routes = routesByShop.TryGetValue(shop.RowId, out var routes) ? routes : [],
                    RequiredQuestId = entry.Quest.RowId != 0 ? entry.Quest.RowId : shop.Quest.RowId,
                });
            }
        }

        // Collectable appraiser: the CollectablesShop whose entries pay scrips (RewardType 1)
        // and that an NPC actually opens.
        var collectables = new List<CollectableEntry>();
        var appraisers = new List<ShopNpc>();
        uint collectablesQuest = 0;
        var shopItems = excel.GetSubrowSheet<CollectablesShopItem>();
        var turnInShop = excel.GetSheet<CollectablesShop>().GetRowOrDefault(TurnInShopFallbackId)
            ?? excel.GetSheet<CollectablesShop>()
                .Where(static shop => shop.RewardType == 1)
                .OrderByDescending(static shop => shop.ShopItems.Count(static tab => tab.RowId != 0))
                .Select(static shop => (CollectablesShop?)shop)
                .FirstOrDefault();
        // Appraisers placed after 5.0 have no Level row (their position lives in the zone
        // layout), so the ones the turn-in route uses are pinned (positions measured by the
        // GatherBuddyReborn collectable module, Apache-2.0, as facts).
        foreach (var known in KnownAppraisers)
        {
            if (appraisers.Any(npc => npc.TerritoryId == known.TerritoryId))
                continue;
            var name = residents.GetRowOrDefault(known.NpcId)?.Singular.ExtractText().Trim() ?? "收藏品交易员";
            var territoryName = territories.GetRowOrDefault(known.TerritoryId)?.PlaceName.ValueNullable?.Name.ExtractText().Trim() ?? string.Empty;
            appraisers.Add(known with { Name = name, TerritoryName = territoryName });
        }

        foreach (var id in appraiserIds)
        {
            var npc = Npc(id);
            npcsById.TryAdd(id, npc);
            appraisers.Add(npc);
        }

        if (turnInShop is { } turnIn)
        {
            collectablesQuest = turnIn.Quest.RowId;
            for (var tab = 0; tab < turnIn.ShopItems.Count && tab <= 10; tab++)
            {
                var rowId = turnIn.ShopItems[tab].RowId;
                if (rowId == 0 || !shopItems.TryGetRow(rowId, out var rows))
                    continue;
                foreach (var row in rows)
                {
                    if (row.Item.RowId == 0)
                        continue;
                    var refine = row.CollectablesShopRefine.ValueNullable;
                    var reward = row.CollectablesShopRewardScrip.ValueNullable;
                    collectables.Add(new CollectableEntry
                    {
                        ItemId = row.Item.RowId,
                        Name = ItemName(row.Item.RowId),
                        TabIndex = tab,
                        LevelMin = row.LevelMin,
                        LevelMax = row.LevelMax,
                        LowCollectability = refine?.LowCollectability ?? 0,
                        MidCollectability = refine?.MidCollectability ?? 0,
                        HighCollectability = refine?.HighCollectability ?? 0,
                        RewardItemId = reward is { } scrip ? ScripIds.FromCurrencyIndex(scrip.Currency) : 0,
                        LowReward = reward?.LowReward ?? 0,
                        MidReward = reward?.MidReward ?? 0,
                        HighReward = reward?.HighReward ?? 0,
                        Stars = row.Stars,
                    });
                }
            }
        }

        var log = ReadGatheringLog(excel, ItemName, cancellationToken);
        var craftingLog = ReadCraftingLog(excel, ItemName, cancellationToken);
        var early = ReadEarlyRequiredQuests(excel, classQuestIds);
        return new ProgressionCatalogs(
            new ExchangeCatalog(offers),
            new CollectableCatalog(collectables),
            appraisers,
            log,
            early,
            npcsById,
            collectablesQuest)
        {
            CraftingLog = craftingLog,
        };
    }

    private static IReadOnlyList<CraftingLogEntry> ReadCraftingLog(
        ExcelModule excel, Func<uint, string> itemName, CancellationToken cancellationToken)
    {
        var items = excel.GetSheet<Item>();
        var result = new List<CraftingLogEntry>();
        foreach (var recipe in excel.GetSheet<Recipe>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (recipe.ItemResult.RowId == 0 || recipe.RecipeLevelTable.RowId == 0 || recipe.CraftType.RowId > 7)
                continue;
            var level = recipe.RecipeLevelTable.ValueNullable;
            result.Add(new CraftingLogEntry
            {
                RecipeId = recipe.RowId,
                ItemId = recipe.ItemResult.RowId,
                Name = itemName(recipe.ItemResult.RowId),
                ClassJobId = recipe.CraftType.RowId + 8,
                Level = level?.ClassJobLevel ?? 0,
                Stars = level?.Stars ?? 0,
                SecretBookId = recipe.SecretRecipeBook.RowId,
                RequiredQuestId = recipe.Quest.RowId,
                Expert = recipe.IsExpert,
                Specialist = recipe.IsSpecializationRequired,
                NeedsSpecialCondition = recipe.ItemRequired.RowId != 0 || recipe.StatusRequired.RowId != 0,
                Collectable = items.GetRowOrDefault(recipe.ItemResult.RowId)?.AlwaysCollectable ?? false,
                NeedsGearMaterial = recipe.Ingredient.Any(ingredient => ingredient.RowId != 0
                    && items.GetRowOrDefault(ingredient.RowId)?.EquipSlotCategory.RowId is > 0),
                Ingredients = recipe.Ingredient.Where(static ingredient => ingredient.RowId != 0)
                    .Select(static ingredient => ingredient.RowId).Distinct().ToArray(),
            });
        }

        return result;
    }

    /// <summary>
    /// Class quests that unlock a gathering action (Action.UnlockLink), a crafting action
    /// (CraftAction.QuestRequirement) or a recipe (Recipe.Quest). The lv1 job quests (gear set,
    /// recipe book) are covered because every later quest chains to them.
    /// </summary>
    internal static IReadOnlySet<uint> ReadEarlyRequiredQuests(ExcelModule excel, IEnumerable<uint> classQuestIds)
    {
        var known = classQuestIds.ToHashSet();
        var result = new HashSet<uint>();
        foreach (var action in excel.GetSheet<Lumina.Excel.Sheets.Action>())
        {
            if (action.ClassJob.RowId is >= 8 and <= 18 && known.Contains(action.UnlockLink.RowId))
                result.Add(action.UnlockLink.RowId);
        }

        foreach (var action in excel.GetSheet<CraftAction>())
        {
            if (known.Contains(action.QuestRequirement.RowId))
                result.Add(action.QuestRequirement.RowId);
        }

        foreach (var recipe in excel.GetSheet<Recipe>())
        {
            if (known.Contains(recipe.Quest.RowId))
                result.Add(recipe.Quest.RowId);
        }

        return result;
    }

    private static IReadOnlyList<GatheringLogEntry> ReadGatheringLog(
        ExcelModule excel, Func<uint, string> itemName, CancellationToken cancellationToken)
    {
        var gatheringItems = excel.GetSheet<GatheringItem>();
        // GatheringItem → (job, timed, folklore) from the gathering points that hold it.
        var jobs = new Dictionary<uint, HashSet<uint>>();
        var hasNormal = new HashSet<uint>();
        var hasAny = new HashSet<uint>();
        var folklore = new HashSet<uint>();
        var transients = excel.GetSheet<GatheringPointTransient>();
        var bases = excel.GetSheet<GatheringPointBase>();
        foreach (var point in excel.GetSheet<GatheringPoint>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (point.GatheringPointBase.RowId == 0 || bases.GetRowOrDefault(point.GatheringPointBase.RowId) is not { } pointBase)
                continue;
            var job = pointBase.GatheringType.RowId switch { 0 or 1 => 16u, 2 or 3 => 17u, _ => 0u };
            if (job == 0)
                continue;
            var transient = transients.GetRowOrDefault(point.RowId);
            var timed = transient is { } t && (t.GatheringRarePopTimeTable.RowId != 0 || t.EphemeralStartTime != 65535);
            var book = point.GatheringSubCategory.ValueNullable is { } sub && sub.Item.RowId != 0;
            foreach (var reference in pointBase.Item)
            {
                var id = reference.RowId;
                if (id == 0)
                    continue;
                if (!jobs.TryGetValue(id, out var set))
                    jobs[id] = set = [];
                set.Add(job);
                hasAny.Add(id);
                if (!timed)
                    hasNormal.Add(id);
                if (book)
                    folklore.Add(id);
            }
        }

        var result = new List<GatheringLogEntry>();
        var seen = new HashSet<(uint, uint)>();
        foreach (var page in excel.GetSheet<GatheringNotebookList>())
        {
            // Rows 0–139 are the level pages, 2000–2199 the special-node pages; 2200+ hold the
            // Ishgard restoration / Diadem and collectable sets, which are not gathered in the
            // open world and are not what "complete the log" means.
            if (page.RowId >= MaxLogPageRow)
                continue;
            var ids = page.GatheringItem.Select(static r => r.RowId).Where(id => id != 0 && gatheringItems.HasRow(id)).ToArray();
            if (ids.Length == 0)
                continue;
            // The page's job is the job most of its items are gathered by (crystals are on both).
            var pageJob = ids.SelectMany(id => jobs.GetValueOrDefault(id) ?? []).GroupBy(static job => job)
                .OrderByDescending(static group => group.Count()).Select(static group => group.Key).FirstOrDefault();
            if (pageJob == 0)
                continue;
            foreach (var id in ids)
            {
                if (!seen.Add((pageJob, id)))
                    continue;
                var row = gatheringItems.GetRow(id);
                var itemId = row.Item.RowId;
                if (itemId == 0)
                    continue;
                var item = excel.GetSheet<Item>().GetRowOrDefault(itemId);
                result.Add(new GatheringLogEntry
                {
                    GatheringItemId = id,
                    ItemId = itemId,
                    Name = itemName(itemId),
                    ClassJobId = pageJob,
                    Level = row.GatheringItemLevel.ValueNullable?.GatheringItemLevel ?? 0,
                    Hidden = row.IsHidden,
                    Collectable = item?.IsCollectable ?? false,
                    HasKnownNode = hasAny.Contains(id),
                    TimedOnly = hasAny.Contains(id) && !hasNormal.Contains(id),
                    NeedsFolklore = folklore.Contains(id),
                });
            }
        }

        return result;
    }

    /// <summary>InclusionShop (the newer scrip exchanges) → categories → series → SpecialShop rows.</summary>
    private sealed class InclusionResolver(ExcelModule excel)
    {
        private readonly ExcelSheet<InclusionShop> _shops = excel.GetSheet<InclusionShop>();
        private readonly ExcelSheet<InclusionShopCategory> _categories = excel.GetSheet<InclusionShopCategory>();
        private readonly SubrowExcelSheet<InclusionShopSeries> _series = excel.GetSubrowSheet<InclusionShopSeries>();

        /// <summary>(special shop, category position, sub-category position) of one exchange window.</summary>
        public IEnumerable<(uint SpecialShop, int Page, int SubPage)> Layout(uint inclusionShopId)
        {
            if (_shops.GetRowOrDefault(inclusionShopId) is not { } shop)
                yield break;
            var page = 0;
            foreach (var category in shop.Category)
            {
                if (category.RowId == 0 || _categories.GetRowOrDefault(category.RowId) is not { } row)
                    continue;
                var seriesId = row.InclusionShopSeries.RowId;
                if (seriesId != 0 && _series.TryGetRow(seriesId, out var subrows))
                {
                    var sub = 0;
                    foreach (var series in subrows)
                    {
                        if (series.SpecialShop.RowId != 0)
                            yield return (series.SpecialShop.RowId, page, sub);
                        sub++;
                    }
                }

                page++;
            }
        }

        public IEnumerable<uint> SpecialShops(uint inclusionShopId)
        {
            if (_shops.GetRowOrDefault(inclusionShopId) is not { } shop)
                yield break;
            foreach (var category in shop.Category)
            {
                if (category.RowId == 0 || _categories.GetRowOrDefault(category.RowId) is not { } row)
                    continue;
                var seriesId = row.InclusionShopSeries.RowId;
                if (seriesId == 0 || !_series.TryGetRow(seriesId, out var subrows))
                    continue;
                foreach (var series in subrows)
                {
                    if (series.SpecialShop.RowId != 0)
                        yield return series.SpecialShop.RowId;
                }
            }
        }
    }

    private static void CollectShops(
        uint rowId, ExcelSheet<TopicSelect> topics, ExcelSheet<PreHandler> preHandlers, InclusionResolver inclusion,
        HashSet<uint> shopIds, int depth)
    {
        if (rowId == 0 || depth > 3)
            return;
        if (rowId is >= SpecialShopFirst and <= SpecialShopLast or >= CollectablesShopFirst and <= CollectablesShopLast)
        {
            shopIds.Add(rowId);
        }
        else if (rowId is >= InclusionShopFirst and <= InclusionShopLast)
        {
            shopIds.Add(rowId);
            foreach (var special in inclusion.SpecialShops(rowId))
                shopIds.Add(special);
        }
        else if (rowId is >= TopicSelectFirst and <= TopicSelectLast)
        {
            if (topics.GetRowOrDefault(rowId) is { } topic)
            {
                foreach (var shop in topic.Shop)
                    CollectShops(shop.RowId, topics, preHandlers, inclusion, shopIds, depth + 1);
            }
        }
        else if (rowId is >= PreHandlerFirst and <= PreHandlerLast)
        {
            if (preHandlers.GetRowOrDefault(rowId) is { } handler)
                CollectShops(handler.Target.RowId, topics, preHandlers, inclusion, shopIds, depth + 1);
        }
    }

    private static Dictionary<uint, (uint Territory, Vector3 Position)> ReadNpcPositions(ExcelModule excel, CancellationToken cancellationToken)
    {
        var result = new Dictionary<uint, (uint, Vector3)>();
        foreach (var level in excel.GetSheet<Level>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (level.Type != 8 || level.Object.RowId == 0 || level.Territory.RowId == 0 || result.ContainsKey(level.Object.RowId))
                continue;
            result[level.Object.RowId] = (level.Territory.RowId, new Vector3(level.X, level.Y, level.Z));
        }

        return result;
    }
}
