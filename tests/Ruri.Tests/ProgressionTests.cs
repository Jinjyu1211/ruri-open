using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Catalog;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class ProgressionTests
{
    private static readonly ClassQuestBook Book = ClassQuestBook.LoadEmbedded(includeTrade: false);

    private static readonly ClassQuestBook FullBook = ClassQuestBook.LoadEmbedded();

    [Fact]
    public void EmbeddedClassQuestBook_HasElevenJobsInChainOrder()
    {
        Assert.Equal(242, Book.All.Count);
        foreach (var job in JobNames.All)
        {
            var quests = Book.ForJob(job);
            Assert.Equal(22, quests.Count);
            Assert.Equal(1, quests[0].Level);
            Assert.Equal(70, quests[^1].Level);
        }

        // CRP lv30 asks for an HQ walnut staff (item 2015).
        var crp30 = Book.ForJob(8).Single(quest => quest.Level == 30);
        Assert.Contains(crp30.TurnIns, item => item.ItemId == 2015 && item.Hq);
        var chain = Book.ChainTo(crp30.QuestId);
        Assert.Equal(crp30.QuestId, chain[^1].QuestId);
        Assert.True(chain.Count >= 7);
        Assert.True(chain.Zip(chain.Skip(1)).All(pair => pair.First.Level <= pair.Second.Level));
    }

    private static DohDolJobState State(uint job, int level, IEnumerable<uint>? done = null, IEnumerable<uint>? early = null, int gear = 1)
        => new()
        {
            ClassJobId = job,
            Level = level,
            CompletedQuests = (done ?? []).ToHashSet(),
            EarlyRequiredQuests = (early ?? []).ToHashSet(),
            LastGearCheckLevel = gear,
        };

    private static IEnumerable<uint> UpTo(uint job, int level) => Book.ForJob(job).Where(q => q.Level <= level).Select(q => q.QuestId);

    [Fact]
    public void Planner_LockedJob_StartsWithTheFirstQuest()
    {
        var step = DohDolLevelingPlanner.Next(Book, new DohDolLevelingSettings(), State(16, 0));
        Assert.Equal(DohDolStepKind.UnlockJob, step.Kind);
        Assert.Equal(Book.ForJob(16)[0].QuestId, step.Quest!.QuestId);
    }

    [Fact]
    public void Planner_LowLevel_FreeCraftsThenCosmic()
    {
        var settings = new DohDolLevelingSettings { CosmicFromLevel = 15, GearCheckEveryLevels = 0, EarlyRequiredQuests = false };
        Assert.Equal(DohDolStepKind.FreeCraft, DohDolLevelingPlanner.Next(Book, settings, State(8, 5)).Kind);
        Assert.Equal(DohDolStepKind.FreeGather, DohDolLevelingPlanner.Next(Book, settings, State(17, 5)).Kind);
        Assert.Equal(DohDolStepKind.Cosmic, DohDolLevelingPlanner.Next(Book, settings, State(8, 15)).Kind);
        Assert.Equal(DohDolStepKind.FreeCraft,
            DohDolLevelingPlanner.Next(Book, settings, State(8, 40) with { CosmicAvailable = false }).Kind);
        Assert.Equal(DohDolStepKind.FreeCraft,
            DohDolLevelingPlanner.Next(Book, settings with { UseCosmic = false }, State(8, 40)).Kind);
        Assert.Equal(DohDolStepKind.Done, DohDolLevelingPlanner.Next(Book, settings, State(18, 40)).Kind);
    }

    [Fact]
    public void Planner_EarlyRequiredQuest_RunsItsChainFirst()
    {
        var min55 = Book.ForJob(16).Single(q => q.Level == 55);
        var settings = new DohDolLevelingSettings { GearCheckEveryLevels = 0 };
        // Level 56 with lv1-45 done: the chain to the lv55 quest starts with the first open link (lv50).
        var step = DohDolLevelingPlanner.Next(Book, settings, State(16, 56, UpTo(16, 45), [min55.QuestId]));
        Assert.Equal(DohDolStepKind.ClassQuest, step.Kind);
        Assert.Equal(50, step.Quest!.Level);

        // Below 55 the quest is not due: keep leveling.
        Assert.Equal(DohDolStepKind.Cosmic,
            DohDolLevelingPlanner.Next(Book, settings, State(16, 54, UpTo(16, 54), [min55.QuestId])).Kind);

        // Chain done except the lv55 quest itself.
        Assert.Equal(min55.QuestId,
            DohDolLevelingPlanner.Next(Book, settings, State(16, 56, UpTo(16, 54), [min55.QuestId])).Quest!.QuestId);
    }

    [Fact]
    public void Planner_AtTarget_DoesRemainingQuestsThenStops()
    {
        var settings = new DohDolLevelingSettings { TargetLevel = 100, GearCheckEveryLevels = 0 };
        var step = DohDolLevelingPlanner.Next(Book, settings, State(9, 100, UpTo(9, 30)));
        Assert.Equal(DohDolStepKind.ClassQuest, step.Kind);
        Assert.Equal(35, step.Quest!.Level);
        Assert.Equal(DohDolStepKind.Done, DohDolLevelingPlanner.Next(Book, settings, State(9, 100, UpTo(9, 70))).Kind);
        Assert.Equal(DohDolStepKind.Done,
            DohDolLevelingPlanner.Next(Book, settings with { ClassQuestsAtTarget = false }, State(9, 100, UpTo(9, 30))).Kind);
    }

    [Fact]
    public void Planner_SkippedQuest_DoesNotLoop()
    {
        var settings = new DohDolLevelingSettings { GearCheckEveryLevels = 0 };
        var q35 = Book.ForJob(9).Single(q => q.Level == 35);
        var state = State(9, 100, UpTo(9, 30)) with { SkippedQuests = new HashSet<uint> { q35.QuestId } };
        Assert.NotEqual(q35.QuestId, DohDolLevelingPlanner.Next(Book, settings, state).Quest?.QuestId);
    }

    [Fact]
    public void Planner_GearCheck_EveryConfiguredLevels()
    {
        var settings = new DohDolLevelingSettings { GearCheckEveryLevels = 10, EarlyRequiredQuests = false };
        Assert.Equal(DohDolStepKind.GearCheck, DohDolLevelingPlanner.Next(Book, settings, State(8, 30, gear: 0)).Kind);
        Assert.Equal(DohDolStepKind.Cosmic, DohDolLevelingPlanner.Next(Book, settings, State(8, 30, gear: 25)).Kind);
        Assert.Equal(DohDolStepKind.GearCheck, DohDolLevelingPlanner.Next(Book, settings, State(8, 35, gear: 25)).Kind);
    }

    [Fact]
    public void MissingTurnIns_CountHqSeparately()
    {
        var quest = Book.ForJob(8).Single(q => q.Level == 30);
        Assert.Single(DohDolLevelingPlanner.MissingTurnIns(quest, (_, hq) => hq ? 0 : 5));
        Assert.Empty(DohDolLevelingPlanner.MissingTurnIns(quest, (_, hq) => hq ? 1 : 0));
    }

    [Fact]
    public void FreeLevelingPicker_PrefersNpcMaterialsInTheTopBand()
    {
        var pick = FreeLevelingPicker.Pick(
        [
            new(1, 1, "a", 20, 500, false),
            new(2, 2, "b", 18, 900, true),
            new(3, 3, "c", 12, 10, true),
            new(4, 4, "d", 25, 1, true),
        ], 20);
        Assert.Equal(2u, pick!.ItemId);
        Assert.Null(FreeLevelingPicker.Pick([new(1, 1, "a", 30, 1, true)], 20));
    }

    private static CollectableCatalog Collectables() => new(
    [
        new CollectableEntry { ItemId = 10, Name = "收藏用A", TabIndex = 0, LevelMin = 90, LowCollectability = 450, MidCollectability = 615, HighCollectability = 779, RewardItemId = ScripIds.PurpleCrafter, LowReward = 107, MidReward = 117, HighReward = 128 },
        new CollectableEntry { ItemId = 11, Name = "收藏用B", TabIndex = 0, LevelMin = 100, LowCollectability = 660, MidCollectability = 900, HighCollectability = 1140, RewardItemId = ScripIds.OrangeCrafter, LowReward = 120, MidReward = 134, HighReward = 144 },
        new CollectableEntry { ItemId = 12, Name = "收藏用矿", TabIndex = 8, LevelMin = 90, LowCollectability = 600, MidCollectability = 800, HighCollectability = 1000, RewardItemId = ScripIds.PurpleGatherer, LowReward = 14, MidReward = 21, HighReward = 35 },
        new CollectableEntry { ItemId = 13, Name = "鱼", TabIndex = 10, LevelMin = 90, RewardItemId = ScripIds.PurpleGatherer, LowReward = 1 },
    ]);

    [Fact]
    public void CollectableRoute_PlansCountToTarget()
    {
        var (plan, _) = CollectableRoutePlanner.Plan(Collectables(), 8, 100, ScripIds.OrangeCrafter, 500, 4000);
        Assert.NotNull(plan);
        Assert.Equal(11u, plan!.Entry.ItemId);
        // 24 × 144 = 3456 → 3956; a 25th would pass the cap and be refused.
        Assert.Equal(24, plan.Quantity);
        Assert.Equal(1140, plan.TargetCollectability);

        var (none, reason) = CollectableRoutePlanner.Plan(Collectables(), 8, 95, ScripIds.OrangeCrafter, 0, 4000);
        Assert.Null(none);
        Assert.Contains("100 级", reason);

        var (full, fullReason) = CollectableRoutePlanner.Plan(Collectables(), 8, 100, ScripIds.OrangeCrafter, 4000, 9999);
        Assert.Null(full);
        Assert.Contains("已达到", fullReason);

        Assert.Equal(12u, CollectableRoutePlanner.BestFor(Collectables(), 16, 92, ScripIds.PurpleGatherer)!.ItemId);
        Assert.Null(CollectableRoutePlanner.BestFor(Collectables(), 18, 92, ScripIds.PurpleGatherer));
        Assert.Equal(117, Collectables().Get(10)!.RewardFor(700));
        Assert.Equal(0, Collectables().Get(10)!.RewardFor(100));
    }

    [Fact]
    public void ExchangePlanner_ClampsToBalance()
    {
        var offer = new ExchangeOffer { ShopId = 1, ItemId = 5, ItemName = "魔晶石", CostItemId = ScripIds.OrangeCrafter, CostName = "巧手橙票", UnitCost = 500 };
        var all = ExchangePlanner.Check(offer, 0, 1700);
        Assert.True(all.Ok);
        Assert.Equal(3, all.Quantity);
        Assert.Equal(1500, all.TotalCost);
        Assert.False(ExchangePlanner.Check(offer, 4, 1700).Ok);
        Assert.False(ExchangePlanner.Check(offer, 0, 100).Ok);

        var catalog = new ExchangeCatalog([offer, offer with { ShopId = 2 }, offer with { ItemId = 6, ItemName = "研磨剂", UnitCost = 10 }]);
        Assert.Equal(2, catalog.ForCurrency(ScripIds.OrangeCrafter).Count());
        Assert.Single(catalog.Search(ScripIds.OrangeCrafter, "研磨"));
    }

    [Fact]
    public void ScripCurrencyIndices_MapToItems()
    {
        Assert.Equal(ScripIds.PurpleCrafter, ScripIds.FromCurrencyIndex(2));
        Assert.Equal(ScripIds.PurpleGatherer, ScripIds.FromCurrencyIndex(4));
        Assert.Equal(ScripIds.OrangeCrafter, ScripIds.FromCurrencyIndex(6));
        Assert.Equal(ScripIds.OrangeGatherer, ScripIds.FromCurrencyIndex(7));
        Assert.Equal(0u, ScripIds.FromCurrencyIndex(1));
    }

    [Fact]
    public void GatheringLogPlanner_FiltersAndOrders()
    {
        var entries = new[]
        {
            new GatheringLogEntry { GatheringItemId = 1, ItemId = 101, ClassJobId = 16, Level = 30, TimedOnly = true },
            new GatheringLogEntry { GatheringItemId = 2, ItemId = 102, ClassJobId = 16, Level = 20 },
            new GatheringLogEntry { GatheringItemId = 3, ItemId = 103, ClassJobId = 16, Level = 10, Completed = true },
            new GatheringLogEntry { GatheringItemId = 4, ItemId = 104, ClassJobId = 16, Level = 90 },
            new GatheringLogEntry { GatheringItemId = 5, ItemId = 105, ClassJobId = 16, Level = 25, NeedsFolklore = true },
            new GatheringLogEntry { GatheringItemId = 6, ItemId = 106, ClassJobId = 17, Level = 5 },
            new GatheringLogEntry { GatheringItemId = 7, ItemId = 107, ClassJobId = 16, Level = 5, HasKnownNode = false },
        };
        var plan = GatheringLogPlanner.Plan(entries, 16, 50);
        Assert.Equal([2u, 1u], plan.Todo.Select(e => e.GatheringItemId).ToArray());
        Assert.Equal(3, plan.Skipped.Count);
        Assert.Equal([2u], GatheringLogPlanner.Plan(entries, 16, 50, new GatheringLogOptions { IncludeTimedNodes = false })
            .Todo.Select(e => e.GatheringItemId).ToArray());
    }

    private static CrafterGearItem Gear(uint id, GearSlot slot, int level, int craft, bool vendor = true, bool unique = false) => new()
    {
        ItemId = id,
        Name = $"g{id}",
        Slot = slot,
        EquipLevel = level,
        ClassJobIds = [8, 9],
        IsUnique = unique,
        Stats = [new GearStat(CrafterGearItem.CraftsmanshipId, "作业精度", craft, craft)],
        Sources = vendor ? [new GearAcquisition { Kind = GearAcquisitionKind.Vendor, NpcId = 1000, CostItemId = 1, Cost = 100 }] : [],
    };

    [Fact]
    public void GearUpgrade_BuysBetterVendorPiecesOnly()
    {
        var catalog = new CrafterGearCatalog(
        [
            Gear(1, GearSlot.Head, 10, 10),
            Gear(2, GearSlot.Head, 20, 30),
            Gear(3, GearSlot.Head, 20, 50, vendor: false),
            Gear(4, GearSlot.Head, 40, 90),
            Gear(5, GearSlot.Ring, 20, 20, unique: true),
            Gear(6, GearSlot.Ring, 15, 15),
        ]);
        var equipped = new[] { new EquippedPiece(GearSlot.Head, 1, false) };
        var upgrades = GearUpgradePlanner.Plan(catalog, 8, 25, equipped);
        Assert.Contains(upgrades, upgrade => upgrade.Slot == GearSlot.Head && upgrade.Item.ItemId == 2);
        var rings = upgrades.Where(upgrade => upgrade.Slot == GearSlot.Ring).Select(upgrade => upgrade.Item.ItemId).ToArray();
        Assert.Equal([5u, 6u], rings.OrderBy(id => id).ToArray());
        Assert.Empty(GearUpgradePlanner.Plan(catalog, 16, 25, equipped));
    }

    [Fact]
    public void DailyRoutinesCommand_UsesTheNumericWorldId()
        => Assert.Equal("/pdr worldtravel 1043", DailyRoutinesWorldTravel.Command(1043));

    [Fact]
    public void TurnInRowIndex_FollowsNaturalOrderNotHeldFirst()
    {
        // Miner tab, lv90-100 band as the CN client lists it (verified in game 2026-11-22:
        // 收藏用钛金矿 is row 5 although the window shows it first while held).
        CollectableEntry E(uint id, int max, int stars = 0) => new() { ItemId = id, TabIndex = 8, LevelMax = max, Stars = stars };
        var catalog = new CollectableCatalog(
        [
            E(43918, 100), E(43921, 100), E(43922, 100, 1), E(43923, 100, 1),
            E(44233, 98), E(43920, 96), E(43919, 93), E(43917, 91),
        ]);
        Assert.Equal(0, catalog.TurnInRowIndex(43922));
        Assert.Equal(3, catalog.TurnInRowIndex(43921));
        Assert.Equal(5, catalog.TurnInRowIndex(43920));
        Assert.Equal(-1, catalog.TurnInRowIndex(1));
    }

    [Fact]
    public void ExchangeCatalog_MergesNpcsAndRoutesAcrossShopCopies()
    {
        var a = new ExchangeOffer { ShopId = 1, ItemId = 5, CostItemId = ScripIds.PurpleGatherer, UnitCost = 1, NpcIds = [9] };
        var b = a with { ShopId = 2, NpcIds = [7, 8], Routes = [new ExchangeRoute(0x3A0008, 4, 1, [7])] };
        var merged = Assert.Single(new ExchangeCatalog([a, b]).Offers);
        Assert.Equal(new uint[] { 9, 7, 8 }, merged.NpcIds);
        Assert.Single(merged.Routes);
    }

    [Fact]
    public void CraftingLogPlanner_SkipsWhatCannotCountAndOrdersByLevel()
    {
        CraftingLogEntry E(uint id, int level, bool done = false, uint book = 0, bool bookOk = true, bool expert = false,
            bool collectable = false, bool special = false, bool questOk = true)
            => new() { RecipeId = id, ItemId = id, ClassJobId = 8, Level = level, Completed = done, SecretBookId = book,
                BookUnlocked = bookOk, Expert = expert, Collectable = collectable, NeedsSpecialCondition = special, QuestDone = questOk };
        var entries = new[]
        {
            E(1, 10), E(2, 5), E(3, 1, done: true), E(4, 90, book: 7, bookOk: false), E(5, 90, book: 8),
            E(6, 50, expert: true), E(7, 50, collectable: true), E(8, 40, special: true), E(9, 30, questOk: false), E(10, 101),
        };
        var plan = CraftingLogPlanner.Plan(entries, 8, 100);
        Assert.Equal(new uint[] { 2, 1, 5 }, plan.Todo.Select(e => e.RecipeId).ToArray());
        Assert.Equal(6, plan.Skipped.Count);
        Assert.Equal(2, CraftingLogPlanner.Plan(entries, 8, 100, new CraftingLogOptions { MaxItems = 2 }).Count);
        Assert.Contains(CraftingLogPlanner.Plan(entries, 8, 100, new CraftingLogOptions { IncludeExpert = true }).Todo, e => e.RecipeId == 6);
    }

    [Theory]
    [InlineData("制作 X ×1 失败：结果不确定：Omni 购买结束但没买到（Market.StartPurchase(7021, NQ, 10, 2147483647)，State=Failed）；Reason=Feature.MarketPurchase.Status.ListingsExhausted, ItemId=7021, Quality=NQ", 7021u)]
    [InlineData("Reason=Feature.MarketPurchase.Status.NoEligibleListings, ItemId=5057, Quality=NQ", 5057u)]
    [InlineData("Reason=Feature.NpcShopPurchase.Status.AutoPathUnavailable, ItemId=5057", null)]
    [InlineData(null, null)]
    public void MarketShortage_ReadsTheItemThatRanOut(string? detail, uint? expected)
        => Assert.Equal(expected, MarketShortage.ShortItem(detail));

    private static CollectableEntry Ore(uint id, int reward, int level = 90) => new()
    {
        ItemId = id, Name = id.ToString(), TabIndex = 8, LevelMin = level, LowCollectability = 600, MidCollectability = 800,
        HighCollectability = 1000, LowReward = reward / 2, MidReward = reward * 2 / 3, HighReward = reward, RewardItemId = ScripIds.PurpleGatherer,
    };

    private static readonly DateTimeOffset RotationNow = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    private static CollectableSpot Timed(CollectableEntry entry, int waitMinutes, bool here = false)
        => new(entry, TimeSpan.FromMinutes(waitMinutes), RotationNow.AddMinutes(Math.Max(0, waitMinutes) + 5.8), here);

    [Fact]
    public void CollectableRotation_TakesTheOpenNodeInsteadOfTheBestItemsNextWindow()
    {
        var gold = Ore(1, 38, 95);
        var obsidian = Ore(2, 35);
        var river = Ore(3, 20);
        // 白黄金矿 spent (31 minutes), 黑琥珀 open: go there.
        var move = CollectableRotation.Next([Timed(gold, 31), Timed(obsidian, 0), new(river, TimeSpan.Zero, null)], RotationNow);
        Assert.Equal(obsidian, move!.Spot.Entry);
        Assert.Null(move.YieldAt);

        // Both open: the better-paying one first.
        Assert.Equal(gold, CollectableRotation.Next([Timed(obsidian, 0), Timed(gold, 0)], RotationNow)!.Spot.Entry);

        // A short gap is waited out for the timed node, not spent on the always-up one.
        Assert.Equal(obsidian, CollectableRotation.Next([Timed(gold, 31), Timed(obsidian, 4), new(river, TimeSpan.Zero, null)], RotationNow)!.Spot.Entry);

        // A long one is filled, ending three minutes before the window.
        var fill = CollectableRotation.Next([Timed(gold, 31), Timed(obsidian, 20), new(river, TimeSpan.Zero, null)], RotationNow);
        Assert.Equal(river, fill!.Spot.Entry);
        Assert.Equal(obsidian, fill.WaitingFor!.Entry);
        Assert.Equal(RotationNow.AddMinutes(17), fill.YieldAt);
    }

    [Fact]
    public void CollectableRotation_SkipsPoorAndClosingNodes()
    {
        var gold = Ore(1, 38, 95);
        var poor = Ore(2, 20, 80);
        var river = Ore(3, 20);
        // 20 of 38 is not worth a teleport.
        Assert.Equal(gold, CollectableRotation.Next([Timed(gold, 5), Timed(poor, 0)], RotationNow)!.Spot.Entry);
        // Timed and always-up pay the same: stay at the always-up node, no waiting.
        var stay = CollectableRotation.Next([Timed(poor, 5), new(river, TimeSpan.Zero, null)], RotationNow);
        Assert.Equal(river, stay!.Spot.Entry);
        Assert.Null(stay.YieldAt);
        // Closes in a minute, in another zone: cannot be reached any more.
        var closing = new CollectableSpot(gold, TimeSpan.Zero, RotationNow.AddSeconds(60));
        Assert.Null(CollectableRotation.Next([closing], RotationNow));
        Assert.Equal(gold, CollectableRotation.Next([closing with { InCurrentZone = true }], RotationNow)!.Spot.Entry);
        Assert.Null(CollectableRotation.Next([], RotationNow));
    }

    [Fact]
    public void CollectableRoute_StopsBelowTheCapAndCountsHeldCopies()
    {
        // 3900 of 4000: a 144-scrip hand-in would be refused, nothing is made for it.
        var (none, reason) = CollectableRoutePlanner.Plan(Collectables(), 8, 100, ScripIds.OrangeCrafter, 3900, 4000);
        Assert.Null(none);
        Assert.Contains("超过上限", reason);
        // Below the cap the goal is still reached, rounding up.
        Assert.Equal(2, CollectableRoutePlanner.Plan(Collectables(), 8, 100, ScripIds.OrangeCrafter, 0, 200).Plan!.Quantity);

        var entry = Collectables().Get(11)!;
        // 5 copies: 2 top, 1 middle, 2 low.
        Assert.Equal(2 * 144 + 134 + 2 * 120, CollectableRoutePlanner.HeldValue(entry, 5, 3, 2));
        Assert.Equal(0, CollectableRoutePlanner.HeldValue(entry, 0, 0, 0));

        // 12 free slots, 5 kinds of material: 5 per round.
        Assert.Equal(5, CollectableRoutePlanner.CraftBatch(20, 12, 5));
        Assert.Equal(1, CollectableRoutePlanner.CraftBatch(20, 3, 5));
        Assert.Equal(0, CollectableRoutePlanner.CraftBatch(20, 1, 5));
        Assert.Equal(3, CollectableRoutePlanner.CraftBatch(3, 60, 5));
    }

    [Fact]
    public void CollectableRoute_PrefersTheBetterPaidEntry()
    {
        var catalog = new CollectableCatalog([Ore(1, 20, 90), Ore(2, 34, 85), Ore(3, 38, 95)]);
        Assert.Equal([3u, 2u, 1u], CollectableRoutePlanner.Candidates(catalog, 16, 100, ScripIds.PurpleGatherer).Select(static e => e.ItemId).ToArray());
        Assert.Equal(2u, CollectableRoutePlanner.BestFor(catalog, 16, 92, ScripIds.PurpleGatherer)!.ItemId);
    }

    [Fact]
    public void GatheringLogPlanner_FinishesTheZoneFirst()
    {
        GatheringLogEntry E(uint id) => new() { GatheringItemId = id, ItemId = id + 100, ClassJobId = 16, Level = (int)id };
        GatheringLogEntry[] left = [E(1), E(2), E(3)];
        Assert.Equal(1, GatheringLogPlanner.NextIndex(left, new HashSet<uint> { 3, 2 }));
        Assert.Equal(0, GatheringLogPlanner.NextIndex(left, new HashSet<uint>()));
    }

    [Fact]
    public void Planner_CosmicPausesForTheNextTradeQuest()
    {
        var settings = new DohDolLevelingSettings { EarlyRequiredQuests = false };
        var done = FullBook.ForJob(9).Where(static q => !q.IsTrade).Select(static q => q.QuestId).Append(68839u).ToList();
        done.AddRange(FullBook.ForJob(9).Where(static q => q.IsTrade && q.Level <= 72).Select(static q => q.QuestId));
        var next = FullBook.ForJob(9).Where(q => q.IsTrade && q.Level > 72 && q.PreviousQuestIds.All(done.Contains)).Min(static q => q.Level);
        Assert.Equal(next, DohDolLevelingPlanner.NextStopLevel(FullBook, settings, State(9, 72, done), 100));
        Assert.Equal(100, DohDolLevelingPlanner.NextStopLevel(FullBook, settings with { TradeQuests = false }, State(9, 72, done), 100));
        // The previous quests of the 73–78 ones are not done: no pause for them.
        Assert.Equal(78, DohDolLevelingPlanner.NextStopLevel(FullBook, settings, State(9, 72), 78));

        var early = Book.ForJob(8).First(static q => q.Level > 20);
        Assert.Equal(early.Level, DohDolLevelingPlanner.NextStopLevel(Book, settings with { EarlyRequiredQuests = true },
            State(8, 20, early: [early.QuestId]), 100));
    }

    [Fact]
    public void Planner_FreeBatchesGrowAndMayRepeat()
    {
        Assert.Equal([10, 20, 30, 40, 40], Enumerable.Range(0, 5).Select(static r => DohDolLevelingPlanner.FreeCraftBatch(10, r)).ToArray());
        Assert.Equal(3, DohDolLevelingPlanner.RepeatLimit(DohDolStepKind.ClassQuest));
        Assert.True(DohDolLevelingPlanner.RepeatLimit(DohDolStepKind.FreeCraft) > 3);
        Assert.True(DohDolLevelingPlanner.RepeatLimit(DohDolStepKind.FreeGather) > 3);
    }

    [Fact]
    public void EmbeddedTradeQuests_AreListedPerJobAndChained()
    {
        var trade = FullBook.All.Where(static q => q.IsTrade).ToList();
        Assert.Equal(91, trade.Select(static q => q.QuestId).Distinct().Count());
        // 中庸工艺馆 (69191) is open to all eleven jobs.
        Assert.Equal(11, trade.Count(static q => q.QuestId == 69191));
        Assert.All(trade, static q => Assert.InRange(q.Level, 70, 100));
        Assert.True(FullBook.Contains(68763));
        Assert.Contains(FullBook.ForJob(9), static q => q.QuestId == 68763);
        Assert.DoesNotContain(FullBook.ForJob(8), static q => q.QuestId == 68763);
        Assert.Equal(new uint[] { 9, 10, 11 }, FullBook.Get(68763)!.ClassJobIds);
    }

    [Fact]
    public void Planner_TradeQuests_WaitForTheirMainScenarioQuest()
    {
        var settings = new DohDolLevelingSettings { GearCheckEveryLevels = 0, EarlyRequiredQuests = false, TargetLevel = 100 };
        var classDone = FullBook.ForJob(9).Where(static q => !q.IsTrade).Select(static q => q.QuestId).ToList();
        // 中庸工艺馆 needs main scenario quest 68839: without it no trade quest is due.
        var blocked = DohDolLevelingPlanner.Next(FullBook, settings, State(9, 72, classDone));
        Assert.NotEqual(DohDolStepKind.ClassQuest, blocked.Kind);

        var withMsq = classDone.Append(68839u).ToList();
        var step = DohDolLevelingPlanner.Next(FullBook, settings, State(9, 72, withMsq));
        Assert.Equal(DohDolStepKind.ClassQuest, step.Kind);
        Assert.Equal(69191u, step.Quest!.QuestId);

        // Then the BSM/ARM/GSM line (68763) once 69191 is done.
        step = DohDolLevelingPlanner.Next(FullBook, settings, State(9, 72, withMsq.Append(69191u)));
        Assert.Equal(68763u, step.Quest!.QuestId);

        // Switched off: no trade quest below the target.
        var off = DohDolLevelingPlanner.Next(FullBook, settings with { TradeQuests = false }, State(9, 72, withMsq));
        Assert.NotEqual(DohDolStepKind.ClassQuest, off.Kind);
    }
}
