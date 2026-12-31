using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Xunit;

namespace Ruri.Tests;

public sealed class CosmicCatalogTests
{
    private static RawToDo ToDo(uint text, uint tempAction = 0, IReadOnlyList<ItemAmount>? required = null, uint bronze = 0)
        => new(500, bronze, null, text, tempAction, 0, required ?? [], 0, 0);

    private static RawMission Row(uint id, uint cat0 = 9, uint cat1 = 0, byte rank = 1, RawToDo? todo = null, Action<RawMissionBuilder>? edit = null)
    {
        var b = new RawMissionBuilder { RowId = id, Cat0 = cat0, Cat1 = cat1, Rank = rank, ToDo = todo };
        edit?.Invoke(b);
        return b.Build();
    }

    /// <summary>Mutable builder so tests can tweak a few RawMission fields compactly.</summary>
    private sealed class RawMissionBuilder
    {
        public uint RowId;
        public uint Cat0;
        public uint Cat1;
        public byte Rank;
        public RawToDo? ToDo;
        public bool Special;
        public uint Weather;
        public byte Start;
        public byte End;
        public uint LockedBehind;
        public uint PlaceName;
        public List<RawRecipe> Recipes = [];
        public uint RewardItem;
        public int RewardCount;

        public RawMission Build() => new()
        {
            RowId = RowId,
            Name = $"Mission {RowId}",
            ClassJobCategory0 = Cat0,
            ClassJobCategory1 = Cat1,
            LevelGroup = Rank,
            ToDo = ToDo,
            IsSpecialQuest = Special,
            WeatherId = Weather,
            StartHour = Start,
            EndHour = End,
            LockedBehind = LockedBehind,
            PlaceNameId = PlaceName,
            Recipes = Recipes,
            RewardItemId = RewardItem,
            RewardItemCount = RewardCount,
        };
    }

    private static RawRecipe RecipeRow(uint recipeId, uint itemId, bool expert = false, byte collectableKey = 0, params ItemAmount[] ingredients)
        => new(recipeId, itemId, ingredients, expert, collectableKey, 100, 80, 1000, 100);

    private static MissionInfo BuildSingle(RawMission row, IReadOnlyDictionary<uint, ushort>? places = null)
        => Assert.Single(MissionCatalogBuilder.Build([row], places).All);

    // ------------------------------------------------------------ names, jobs, levels

    [Fact]
    public void CleanName_RemovesNbspSoftHyphenMarkerAndPrivateGlyph()
    {
        Assert.Equal("A BC", MissionCatalogBuilder.CleanName("A B<->C"));
        Assert.Equal("Name", MissionCatalogBuilder.CleanName("  Name  "));
        Assert.Equal(string.Empty, MissionCatalogBuilder.CleanName(""));
        Assert.Equal(string.Empty, MissionCatalogBuilder.CleanName(null!));
    }

    [Fact]
    public void JobFromCategory_IsRowMinusOne()
    {
        Assert.Equal(8, MissionCatalogBuilder.JobFromCategory(9));
        Assert.Equal(18, MissionCatalogBuilder.JobFromCategory(19));
        Assert.Equal(0, MissionCatalogBuilder.JobFromCategory(0));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 10)]
    [InlineData(2, 50)]
    [InlineData(3, 90)]
    [InlineData(4, 100)]
    [InlineData(5, 100)]
    [InlineData(6, 100)]
    public void DerivedLevel_FromRank(byte rank, byte level)
        => Assert.Equal(level, CosmicRules.DerivedLevel(rank));

    [Fact]
    public void Build_CleansNameAndMapsJob()
    {
        var m = BuildSingle(Row(10, cat0: 17, todo: ToDo(103)));
        Assert.Equal("Mission 10", m.Name);
        Assert.Equal([CosmicJobs.Miner], m.Jobs);
        Assert.Equal(CosmicTestData.Sinus, m.TerritoryId);
    }

    [Fact]
    public void Build_SkipsRowsWithoutJobCategoryOrRowId()
    {
        var catalog = MissionCatalogBuilder.Build([Row(0), Row(5, cat0: 0), Row(6)]);
        Assert.Equal([(ushort)6], catalog.All.Select(m => m.Id));
    }

    // ------------------------------------------------------------ craft traits

    [Theory]
    [InlineData(100u)]
    [InlineData(147u)]
    public void DeriveTraits_CraftCollectableText(uint text)
    {
        var t = MissionCatalogBuilder.DeriveTraits(Row(1, todo: ToDo(text)), [CosmicJobs.Carpenter], []);
        Assert.True(t.HasFlag(MissionTraits.Craft));
        Assert.True(t.HasFlag(MissionTraits.Collectable));
        Assert.False(t.HasFlag(MissionTraits.Gather));
    }

    [Fact]
    public void DeriveTraits_CraftPlainTextIsNotCollectable()
    {
        var t = MissionCatalogBuilder.DeriveTraits(Row(1, todo: ToDo(101)), [CosmicJobs.Carpenter], []);
        Assert.Equal(MissionTraits.Craft, t);
    }

    [Fact]
    public void Build_ExpertAndCollectableRecipeFlags()
    {
        var expert = BuildSingle(Row(1, todo: ToDo(101), edit: b => b.Recipes = [RecipeRow(7000, 900, expert: true)]));
        Assert.True(expert.Has(MissionTraits.ExpertRecipe));
        Assert.False(expert.Has(MissionTraits.Collectable));
        Assert.True(expert.Products[0].IsExpert);

        var collectable = BuildSingle(Row(2, todo: ToDo(101), edit: b => b.Recipes = [RecipeRow(7001, 901, collectableKey: 1)]));
        Assert.True(collectable.Has(MissionTraits.Collectable));
        Assert.True(collectable.Products[0].IsCollectable);

        var otherKey = BuildSingle(Row(3, todo: ToDo(101), edit: b => b.Recipes = [RecipeRow(7002, 902, collectableKey: 2)]));
        Assert.False(otherKey.Has(MissionTraits.Collectable));
    }

    // ------------------------------------------------------------ gather text map

    [Theory]
    [InlineData(103u, MissionTraits.LimitedNodes)]
    [InlineData(105u, MissionTraits.QuantityScored)]
    [InlineData(108u, MissionTraits.ChainScored | MissionTraits.BoonScored)]
    [InlineData(110u, MissionTraits.Reduction | MissionTraits.TimeScored)]
    [InlineData(113u, MissionTraits.VarietyScored | MissionTraits.TimeScored)]
    [InlineData(117u, MissionTraits.LimitedBait | MissionTraits.MaxSizeScored)]
    [InlineData(999u, MissionTraits.None)]
    public void TextTraits_Map(uint text, MissionTraits expected)
        => Assert.Equal(expected, MissionCatalogBuilder.TextTraits(text, fisher: false));

    [Fact]
    public void DeriveTraits_GatherAndFishBaseFlags()
    {
        var gather = MissionCatalogBuilder.DeriveTraits(Row(1, cat0: 17, todo: ToDo(103)), [CosmicJobs.Miner], []);
        Assert.Equal(MissionTraits.Gather | MissionTraits.LimitedNodes, gather);

        var fish = MissionCatalogBuilder.DeriveTraits(Row(1, cat0: 19, todo: ToDo(117)), [CosmicJobs.Fisher], []);
        Assert.Equal(MissionTraits.Fish | MissionTraits.LimitedBait | MissionTraits.MaxSizeScored, fish);
    }

    [Theory]
    [InlineData(108u, MissionTraits.GreaterReachBoonChain)]
    [InlineData(107u, MissionTraits.GreaterReachBoon)]
    [InlineData(106u, MissionTraits.GreaterReachChain)]
    [InlineData(105u, MissionTraits.GreaterReachQuantity)]
    public void DeriveTraits_GreaterReachRewrite(uint text, MissionTraits gr)
    {
        var t = MissionCatalogBuilder.DeriveTraits(Row(1, cat0: 18, todo: ToDo(text, MissionCatalogBuilder.GreaterReachActionId)), [CosmicJobs.Botanist], []);
        Assert.True(t.HasFlag(gr));
        Assert.Equal(gr, t & MissionTraits.GreaterReach);
        Assert.Equal(MissionTraits.None, t & (MissionTraits.BoonScored | MissionTraits.ChainScored | MissionTraits.QuantityScored));
        Assert.Equal(42060u, MissionCatalogBuilder.GreaterReachActionId);
    }

    [Fact]
    public void DeriveTraits_GreaterReachKeepsOtherTextTraits()
    {
        var t = MissionCatalogBuilder.DeriveTraits(Row(1, cat0: 17, todo: ToDo(103, 42060)), [CosmicJobs.Miner], []);
        Assert.True(t.HasFlag(MissionTraits.LimitedNodes));
        Assert.True(t.HasFlag(MissionTraits.GreaterReachQuantity));
    }

    [Fact]
    public void DeriveTraits_OtherTemporaryActionDoesNotRewrite()
    {
        var t = MissionCatalogBuilder.DeriveTraits(Row(1, cat0: 17, todo: ToDo(108, MissionCatalogBuilder.MaterialMiracleActionId)), [CosmicJobs.Miner], []);
        Assert.True(t.HasFlag(MissionTraits.ChainScored | MissionTraits.BoonScored));
        Assert.Equal(MissionTraits.None, t & MissionTraits.GreaterReach);
    }

    // ------------------------------------------------------------ master / special bits

    [Fact]
    public void DeriveTraits_MasterIsRankSixNonCriticalNonProvisional()
    {
        MissionTraits T(Action<RawMissionBuilder> e)
            => MissionCatalogBuilder.DeriveTraits(Row(1, rank: 6, todo: ToDo(101), edit: e), [CosmicJobs.Carpenter], []);

        Assert.True(T(_ => { }).HasFlag(MissionTraits.Master));
        Assert.False(T(b => b.Special = true).HasFlag(MissionTraits.Master));
        Assert.True(T(b => b.Special = true).HasFlag(MissionTraits.Critical));
        Assert.False(T(b => b.Weather = 3).HasFlag(MissionTraits.Master));
        Assert.False(T(b => b.Start = 4).HasFlag(MissionTraits.Master));
        Assert.False(T(b => b.LockedBehind = 2).HasFlag(MissionTraits.Master));
        Assert.False(MissionCatalogBuilder.DeriveTraits(Row(1, rank: 5, todo: ToDo(101)), [CosmicJobs.Carpenter], []).HasFlag(MissionTraits.Master));
    }

    [Fact]
    public void DeriveTraits_WeatherTimeSequentialBits()
    {
        MissionTraits T(Action<RawMissionBuilder> e)
            => MissionCatalogBuilder.DeriveTraits(Row(1, todo: ToDo(101), edit: e), [CosmicJobs.Carpenter], []);

        var weather = T(b => { b.Weather = 7; b.Start = 4; b.End = 8; });
        Assert.True(weather.HasFlag(MissionTraits.WeatherBound));
        Assert.False(weather.HasFlag(MissionTraits.TimeBound));

        Assert.True(T(b => { b.Start = 4; b.End = 8; }).HasFlag(MissionTraits.TimeBound));
        Assert.True(T(b => b.End = 2).HasFlag(MissionTraits.TimeBound));
        Assert.True(T(b => b.LockedBehind = 5).HasFlag(MissionTraits.Sequential));
        Assert.Equal(MissionTraits.Craft, T(_ => { }));
    }

    [Fact]
    public void Build_WeatherMissionClearsHourWindow()
    {
        var m = BuildSingle(Row(1, todo: ToDo(101), edit: b => { b.Weather = 7; b.Start = 4; b.End = 8; }));
        Assert.Equal(0, m.StartHour);
        Assert.Equal(0, m.EndHour);
        Assert.Equal(7u, m.WeatherId);
        Assert.Equal(MissionBucket.Weather, m.Bucket);

        var timed = BuildSingle(Row(2, todo: ToDo(101), edit: b => { b.Start = 4; b.End = 8; }));
        Assert.Equal(4, timed.StartHour);
        Assert.Equal(8, timed.EndHour);
        Assert.Equal(MissionBucket.Timed, timed.Bucket);
    }

    // ------------------------------------------------------------ dual class

    [Fact]
    public void Build_DualClassPutsGatherJobFirst()
    {
        var gather = BuildSingle(Row(1, cat0: 9, cat1: 17, todo: ToDo(101)));
        Assert.Equal([CosmicJobs.Miner, CosmicJobs.Carpenter], gather.Jobs);
        Assert.True(gather.IsDualClass);
        Assert.Equal(MissionTraits.DualClass | MissionTraits.Craft | MissionTraits.Gather, gather.Traits);

        var fish = BuildSingle(Row(2, cat0: 9, cat1: 19, todo: ToDo(101)));
        Assert.Equal([CosmicJobs.Fisher, CosmicJobs.Carpenter], fish.Jobs);
        Assert.Equal(MissionTraits.DualClass | MissionTraits.Craft | MissionTraits.Fish, fish.Traits);

        var already = BuildSingle(Row(3, cat0: 18, cat1: 10, todo: ToDo(101)));
        Assert.Equal([CosmicJobs.Botanist, (byte)9], already.Jobs);
    }

    // ------------------------------------------------------------ recipes

    [Fact]
    public void SplitRecipes_OneRecipeUsesTodoAmount()
    {
        var row = Row(1, todo: ToDo(101, required: [new(900, 4)]), edit: b => b.Recipes = [RecipeRow(7000, 900, ingredients: [new(1, 2)])]);
        var (products, pre) = MissionCatalogBuilder.SplitRecipes(row, CosmicTestData.Sinus);
        var p = Assert.Single(products);
        Assert.Empty(pre);
        Assert.Equal(7000u, p.RecipeId);
        Assert.Equal(900u, p.ItemId);
        Assert.Equal(4, p.Required);
    }

    [Fact]
    public void SplitRecipes_IndependentPairAreBothProducts()
    {
        var row = Row(1, todo: ToDo(101, required: [new(901, 1), new(902, 2)]), edit: b => b.Recipes =
            [RecipeRow(7001, 901), RecipeRow(7002, 902)]);
        var (products, pre) = MissionCatalogBuilder.SplitRecipes(row, CosmicTestData.Sinus);
        Assert.Empty(pre);
        Assert.Equal([902u, 901u], products.Select(p => p.ItemId));
    }

    [Fact]
    public void SplitRecipes_TwoRecipesIsMainPlusPreCraft()
    {
        // Sheet order: [pre-craft, main]; ruri walks Recipe[n] -> Recipe[0].
        var row = Row(1, todo: ToDo(101, required: [new(900, 2)]), edit: b => b.Recipes =
        [
            RecipeRow(7001, 800, ingredients: [new(700, 2), new(701, 1)]),
            RecipeRow(7002, 900, ingredients: [new(800, 3), new(5, 1)]),
        ]);
        var (products, pre) = MissionCatalogBuilder.SplitRecipes(row, CosmicTestData.Sinus);
        var main = Assert.Single(products);
        var p = Assert.Single(pre);
        Assert.Equal(7002u, main.RecipeId);
        Assert.Equal(2, main.Required);
        Assert.Equal(7001u, p.RecipeId);
        Assert.Equal(3, p.Required); // main ingredient[0] amount
        Assert.Equal(700u, p.BaseMaterialItemId);
        Assert.Equal(0u, main.BaseMaterialItemId);
    }

    [Fact]
    public void SplitRecipes_ThreeRecipesAreAllProductsReversed()
    {
        var row = Row(1, todo: ToDo(101, required: [new(903, 1), new(902, 5), new(901, 2)]), edit: b => b.Recipes =
        [
            RecipeRow(7001, 901),
            RecipeRow(7002, 902),
            RecipeRow(7003, 903),
        ]);
        var (products, pre) = MissionCatalogBuilder.SplitRecipes(row, CosmicTestData.Sinus);
        Assert.Empty(pre);
        Assert.Equal([7003u, 7002u, 7001u], products.Select(p => p.RecipeId));
        Assert.Equal([1, 5, 2], products.Select(p => p.Required));
    }

    [Fact]
    public void SplitRecipes_DropsZeroAndDuplicateRecipes()
    {
        var row = Row(1, todo: ToDo(101), edit: b => b.Recipes = [RecipeRow(7001, 901), RecipeRow(0, 0), RecipeRow(7001, 901)]);
        var (products, pre) = MissionCatalogBuilder.SplitRecipes(row, CosmicTestData.Sinus);
        Assert.Single(products);
        Assert.Empty(pre);
        Assert.Equal(1, products[0].Required);
    }

    [Theory]
    [InlineData(CosmicTestData.Sinus, 3)]
    [InlineData(CosmicTestData.Phaenna, 2)]
    [InlineData(CosmicTestData.Oizys, 2)]
    public void SplitRecipes_CriticalRequiredPerPlanet(ushort territory, int required)
    {
        var row = Row(1, todo: ToDo(101, required: [new(901, 9)]), edit: b =>
        {
            b.Special = true;
            b.Recipes = [RecipeRow(7001, 901), RecipeRow(7002, 902)];
        });
        var (products, pre) = MissionCatalogBuilder.SplitRecipes(row, territory);
        var p = Assert.Single(products);
        Assert.Empty(pre);
        Assert.Equal(7001u, p.RecipeId);
        Assert.Equal(required, p.Required);
    }

    [Fact]
    public void CraftableCount_UsesRealPerCraftAmounts()
    {
        var r = CosmicTestData.Recipe(1, 900, 1, new ItemAmount(1, 3), new ItemAmount(2, 1));
        Assert.Equal(2, r.CraftableCount(CosmicTestData.Held((1, 7), (2, 10))));
        Assert.Equal(0, r.CraftableCount(CosmicTestData.Held((1, 2), (2, 10))));
        Assert.Equal(0, CosmicTestData.Recipe(2, 901, 1).CraftableCount(_ => 99));
    }

    // ------------------------------------------------------------ territories

    [Fact]
    public void ResolveTerritory_PlaceNameWinsOverRowRange()
    {
        var warnings = new List<string>();
        var row = Row(5, edit: b => b.PlaceName = 77);
        var t = MissionCatalogBuilder.ResolveTerritory(row, new Dictionary<uint, ushort> { [77] = CosmicTestData.Phaenna }, warnings);
        Assert.Equal(CosmicTestData.Phaenna, t);
        Assert.Single(warnings);
    }

    [Theory]
    [InlineData(1u, 1237)]
    [InlineData(544u, 1237)]
    [InlineData(545u, 1291)]
    [InlineData(1039u, 1291)]
    [InlineData(1040u, 1310)]
    [InlineData(1369u, 1310)]
    [InlineData(1370u, 1319)]
    [InlineData(1703u, 1319)]
    [InlineData(1704u, 0)]
    public void ResolveTerritory_FallsBackToRowRanges(uint row, int territory)
    {
        var places = new Dictionary<uint, ushort> { [1] = CosmicTestData.Oizys };
        Assert.Equal((ushort)territory, MissionCatalogBuilder.ResolveTerritory(Row(row, edit: b => b.PlaceName = 99), places, null));
    }

    [Fact]
    public void Build_SkipsUnresolvableTerritoryWithWarning()
    {
        var catalog = MissionCatalogBuilder.Build([Row(2000), Row(3)]);
        Assert.Equal([(ushort)3], catalog.All.Select(m => m.Id));
        Assert.Contains(catalog.Warnings, w => w.Contains("2000"));
    }

    // ------------------------------------------------------------ chains and rewards

    [Fact]
    public void Build_ExpandsChainsOnEveryLink()
    {
        var catalog = MissionCatalogBuilder.Build(
        [
            Row(10),
            Row(11, edit: b => b.LockedBehind = 10),
            Row(12, edit: b => b.LockedBehind = 11),
            Row(13),
        ]);
        var a = catalog.Get(10)!;
        var b = catalog.Get(11)!;
        var c = catalog.Get(12)!;
        Assert.Empty(a.Predecessors);
        Assert.Equal([(ushort)11, 12], a.Successors);
        Assert.Equal([(ushort)10], b.Predecessors);
        Assert.Equal([(ushort)12], b.Successors);
        Assert.Equal([(ushort)10, 11], c.Predecessors);
        Assert.Empty(c.Successors);
        Assert.Equal([(ushort)10, 11, 12], c.Chain);
        Assert.Equal([(ushort)10, 11, 12], a.Chain);
        Assert.Empty(catalog.Get(13)!.Successors);
        Assert.True(b.Has(MissionTraits.Sequential));
    }

    [Fact]
    public void ExpandChains_IgnoresUnknownPredecessorAndCycles()
    {
        var x = CosmicTestData.Mission(20, [8], previous: 999);
        var p = CosmicTestData.Mission(21, [8], previous: 22);
        var q = CosmicTestData.Mission(22, [8], previous: 21);
        MissionCatalogBuilder.ExpandChains([x, p, q]);
        Assert.Empty(x.Predecessors);
        Assert.Equal([(ushort)22], p.Predecessors);
        Assert.Equal([(ushort)21], q.Predecessors);
    }

    [Fact]
    public void Build_TokenRewardUsesRewardItemAndCount()
    {
        var m = BuildSingle(Row(600, edit: b => { b.RewardItem = 47594; b.RewardCount = 3; }));
        Assert.Equal(47594u, m.TokenItemId);
        Assert.Equal(3, m.TokenCount);

        var noCount = BuildSingle(Row(601, edit: b => { b.RewardItem = 47594; b.RewardCount = 0; }));
        Assert.Equal(0u, noCount.TokenItemId);
        Assert.Equal(0, noCount.TokenCount);

        var noItem = BuildSingle(Row(602, edit: b => { b.RewardItem = 0; b.RewardCount = 5; }));
        Assert.Equal(0u, noItem.TokenItemId);
        Assert.Equal(0, noItem.TokenCount);
    }

    [Fact]
    public void Catalog_LookupAndTerritoryIndex()
    {
        var catalog = MissionCatalogBuilder.Build([Row(3), Row(600), Row(601)]);
        Assert.Equal(3, catalog.Count);
        Assert.NotNull(catalog.Get(600));
        Assert.Null(catalog.Get(5000));
        Assert.False(catalog.TryGet(4, out _));
        Assert.Single(catalog.OnTerritory(CosmicTestData.Sinus));
        Assert.Equal(2, catalog.OnTerritory(CosmicTestData.Phaenna).Count);
        Assert.Empty(catalog.OnTerritory(1));
    }

    // ------------------------------------------------------------ hours and weather

    [Theory]
    [InlineData(5, 4, 6, true)]
    [InlineData(4, 4, 6, true)]
    [InlineData(6, 4, 6, false)]
    [InlineData(23, 22, 2, true)]
    [InlineData(0, 22, 2, true)]
    [InlineData(1, 22, 2, true)]
    [InlineData(2, 22, 2, false)]
    [InlineData(12, 22, 2, false)]
    [InlineData(17, 3, 3, true)]
    public void IsHourInWindow_HalfOpenAndWrapping(int hour, int start, int end, bool inside)
        => Assert.Equal(inside, CosmicRules.IsHourInWindow(hour, start, end));

    [Fact]
    public void EorzeaClock_HoursAndCountdowns()
    {
        Assert.Equal(0, EorzeaClock.Hour(DateTimeOffset.FromUnixTimeSeconds(0)));
        Assert.Equal(1, EorzeaClock.Hour(DateTimeOffset.FromUnixTimeSeconds(175)));
        Assert.Equal(23, EorzeaClock.Hour(DateTimeOffset.FromUnixTimeSeconds(175 * 23 + 10)));
        Assert.Equal(0, EorzeaClock.Hour(DateTimeOffset.FromUnixTimeSeconds(175 * 24)));
        Assert.Equal(3600L, EorzeaClock.EorzeaSeconds(DateTimeOffset.FromUnixTimeSeconds(175)));

        Assert.Equal(175.0, EorzeaClock.SecondsUntilHour(0, 1), 6);
        Assert.Equal(175.0 * 24, EorzeaClock.SecondsUntilHour(3600, 1), 6);
        Assert.Equal(175.0 * 3, EorzeaClock.SecondsLeftInWindow(23 * 3600, 22, 2), 6);
        Assert.Equal(175.0, EorzeaClock.SecondsLeftInWindow(5 * 3600, 4, 6), 6);
    }

    [Fact]
    public void EorzeaClock_IsAvailableOnlyGatesTimedMissions()
    {
        var plain = CosmicTestData.Mission(1, [8]);
        Assert.True(EorzeaClock.IsAvailable(plain, 12));

        var timed = new MissionInfo
        {
            Id = 2, Name = "t", TerritoryId = 1237, Jobs = [8], Rank = 1,
            Traits = MissionTraits.TimeBound, StartHour = 22, EndHour = 2,
        };
        Assert.True(EorzeaClock.IsAvailable(timed, 23));
        Assert.True(EorzeaClock.IsAvailable(timed, 1));
        Assert.False(EorzeaClock.IsAvailable(timed, 12));
    }

    [Fact]
    public void WeatherForecaster_RefreshCollapsesDuplicates()
    {
        var f = new WeatherForecaster();
        Assert.True(f.NeedsRefresh(1237, 0, 14100));
        f.Refresh(1237, 0, 14100, i => i < 3 ? 2u : i < 5 ? 0u : 3u);
        Assert.Equal(2, f.Entries.Count);
        Assert.Equal(new ForecastEntry(2, 14000), f.Entries[0]);
        Assert.Equal(new ForecastEntry(3, WeatherForecaster.PeriodStart(14100 + 5 * 1400)), f.Entries[1]);
    }

    [Fact]
    public void WeatherForecaster_CurrentWeatherOverridesPeriodZero()
    {
        var f = new WeatherForecaster();
        f.Refresh(1237, 9, 14100, _ => 2);
        Assert.Equal([9u, 2u], f.Entries.Select(e => e.WeatherId));
    }

    [Fact]
    public void WeatherForecaster_RefreshConditions()
    {
        var f = new WeatherForecaster();
        f.Refresh(1237, 0, 15350, i => i == 0 ? 2u : 3u); // second entry starts at 15400
        Assert.False(f.NeedsRefresh(1237, 0, 15399));
        Assert.False(f.NeedsRefresh(1237, 2, 15399));
        Assert.True(f.NeedsRefresh(1291, 0, 15399)); // zone change
        Assert.True(f.NeedsRefresh(1237, 5, 15399)); // real weather disagrees
        Assert.True(f.NeedsRefresh(1237, 0, 15400)); // second entry has started

        var g = new WeatherForecaster();
        g.Refresh(1237, 0, 14100, _ => 2);
        Assert.False(g.NeedsRefresh(1237, 0, 14399));
        Assert.True(g.NeedsRefresh(1237, 0, 14400)); // 300 s age
    }

    [Fact]
    public void WeatherForecaster_SingleEntryNeverIndexesOutOfRange()
    {
        var f = new WeatherForecaster();
        f.Refresh(1237, 0, 14100, _ => 4);
        Assert.Single(f.Entries);
        Assert.False(f.NeedsRefresh(1237, 4, 14200));
        f.Clear();
        Assert.Empty(f.Entries);
        Assert.True(f.NeedsRefresh(1237, 4, 14200));
    }

    // ------------------------------------------------------------ registry and tables

    [Fact]
    public void MoonRegistry_TerritoryAndRowLookup()
    {
        Assert.Same(MoonRegistry.Sinus, MoonRegistry.ByTerritory(1237));
        Assert.Null(MoonRegistry.ByTerritory(132));
        Assert.True(MoonRegistry.IsCosmicTerritory(1319));
        Assert.Same(MoonRegistry.Oizys, MoonRegistry.ByMissionRow(1100));
        Assert.Equal(9, MoonRegistry.StageCap(1237));
        Assert.Equal(MoonRegistry.GlobalMaxResearchStage, MoonRegistry.StageCap(1));
        Assert.NotNull(MoonRegistry.Oizys.Npc(HubNpcKind.Drone));
        Assert.Null(MoonRegistry.Sinus.Npc(HubNpcKind.Drone));
    }

    [Fact]
    public void ManualTables_LevelingCandidatesDerivedFromCatalog()
    {
        var catalog = new MissionCatalog(
        [
            CosmicTestData.Mission(1, [8], rank: 1, sortKey: 5),
            CosmicTestData.Mission(2, [8], rank: 1, traits: MissionTraits.Collectable, sortKey: 1),
            CosmicTestData.Mission(3, [8], rank: 1, sortKey: 2),
            CosmicTestData.Mission(4, [8], rank: 2),
            CosmicTestData.Mission(5, [9], rank: 1),
            CosmicTestData.Mission(6, [8], rank: 1, traits: MissionTraits.Critical),
            CosmicTestData.Mission(7, [16, 8], rank: 1),
        ]);
        Assert.Equal([(ushort)3, 1, 2], ManualTables.LevelingCandidates(catalog, 1237, 8, 10).Select(m => m.Id));
        Assert.Equal([(ushort)4], ManualTables.LevelingCandidates(catalog, 1237, 8, 50).Select(m => m.Id));
        Assert.True(ManualTables.HasLevelingMissions(catalog, 1237, 8));
        Assert.False(ManualTables.HasLevelingMissions(catalog, 1237, 10));
        Assert.Equal(90, ManualTables.LevelBracket(95));
        Assert.Equal(50, ManualTables.LevelBracket(89));
        Assert.Equal(10, ManualTables.LevelBracket(49));
    }

    [Fact]
    public void ShopCatalogAndFishingStrategies_Lookups()
    {
        Assert.Equal(1000, ShopCatalog.Price(46252));
        Assert.Equal(0, ShopCatalog.Price(1));
        Assert.Equal(ShopKind.Gear, ShopCatalog.Find(47929)!.Kind);

        var s = FishingStrategies.For(451)!;
        Assert.Equal([45947u, 45948u], s.Baits);
        Assert.Equal(45948u, s.PreferredBait(CosmicTestData.Held((45948, 2))));
        Assert.Equal(0u, s.PreferredBait(_ => 0));
        Assert.False(FishingStrategies.Has(1));
    }

    [Fact]
    public void MissionInfo_GradeAndBucket()
    {
        Assert.Equal('A', CosmicTestData.Mission(1, [8], rank: 4).Grade);
        Assert.Equal('A', CosmicTestData.Mission(1, [8], rank: 5).Grade);
        Assert.Equal('D', CosmicTestData.Mission(1, [8], rank: 1).Grade);
        Assert.Equal('?', CosmicTestData.Mission(1, [8], rank: 1, traits: MissionTraits.Critical).Grade);
        Assert.Equal(MissionBucket.Ex, CosmicTestData.Mission(1, [8], rank: 5).Bucket);
        Assert.Equal(MissionBucket.Critical, CosmicTestData.Mission(1, [8], rank: 5, traits: MissionTraits.Critical).Bucket);
        Assert.Equal(MissionBucket.Master, CosmicTestData.Mission(1, [8], rank: 6, traits: MissionTraits.Master).Bucket);
        Assert.Equal(MissionBucket.Sequential, CosmicTestData.Mission(1, [8], rank: 6, traits: MissionTraits.Sequential | MissionTraits.Critical).Bucket);
    }
}
