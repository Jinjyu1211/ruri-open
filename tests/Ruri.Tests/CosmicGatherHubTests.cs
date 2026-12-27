using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Xunit;
using static Ruri.Tests.CosmicTestData;

namespace Ruri.Tests;

public sealed class CosmicGatherHubTests
{
    private const byte Min = CosmicJobs.Miner;
    private const byte Btn = CosmicJobs.Botanist;

    // ------------------------------------------------------------ default skill sets

    [Fact]
    public void DefaultEnabled_PerTraits()
    {
        HashSet<CosmicGatherSkill> D(MissionTraits t, byte[]? jobs = null, RunMode mode = RunMode.Standard)
            => GatherPlanner.DefaultEnabled(Mission(1, jobs ?? [Min], traits: t), mode);

        var leveling = D(MissionTraits.None, mode: RunMode.Leveling);
        Assert.Equal(Enum.GetValues<CosmicGatherSkill>().Length - 1, leveling.Count);
        Assert.DoesNotContain(CosmicGatherSkill.BountifulII, leveling);

        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.AgelessWords },
            D(MissionTraits.GreaterReachBoonChain));
        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.AgelessWords },
            D(MissionTraits.GreaterReachBoon));
        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.AgelessWords }, D(MissionTraits.GreaterReachChain));
        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.YieldII, CosmicGatherSkill.AgelessWords },
            D(MissionTraits.GreaterReachQuantity));
        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.YieldII, CosmicGatherSkill.BountifulII },
            D(MissionTraits.QuantityScored));
        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.YieldII },
            D(MissionTraits.BoonScored, jobs: [Min, 8]));
        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.AgelessWords },
            D(MissionTraits.BoonScored));
        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.AgelessWords }, D(MissionTraits.ChainScored));
        Assert.Equal(new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.AgelessWords, CosmicGatherSkill.YieldII }, D(MissionTraits.None));
    }

    [Fact]
    public void IsEnabled_GeneratedSetWinsOverProfile()
    {
        var profile = new GatherProfile();
        Assert.True(GatherPlanner.IsEnabled(CosmicGatherSkill.WiseToTheWorld, profile, null));
        Assert.False(GatherPlanner.IsEnabled(CosmicGatherSkill.GiftII, profile, null));
        Assert.True(GatherPlanner.IsEnabled(CosmicGatherSkill.GiftII, profile, [CosmicGatherSkill.GiftII]));
        Assert.False(GatherPlanner.IsEnabled(CosmicGatherSkill.WiseToTheWorld, profile, [CosmicGatherSkill.GiftII]));
    }

    // ------------------------------------------------------------ slot choice

    private static NodeState Node(int integrity = 6, int max = 6, params NodeSlot[] slots) => new(slots, integrity, max);

    [Fact]
    public void ChooseSlot_LargestShortfallElseFirstNonCollectable()
    {
        var node = Node(6, 6,
            new NodeSlot(0, 3, 100, 0, true, true),
            new NodeSlot(1, 1, 100, 0, false, true),
            new NodeSlot(2, 2, 100, 0, false, true),
            new NodeSlot(3, 4, 100, 0, false, false));
        ItemAmount[] mins = [new(1, 5), new(2, 10), new(4, 50)];

        Assert.Equal(2, GatherPlanner.ChooseSlot(node, mins, Held((1, 4), (2, 3))));
        Assert.Equal(1, GatherPlanner.ChooseSlot(node, mins, Held((1, 0), (2, 8))));
        Assert.Equal(1, GatherPlanner.ChooseSlot(node, mins, Held((1, 5), (2, 10))));
        Assert.Equal(1, GatherPlanner.ChooseSlot(node, mins, Held((2, 3)), firstNonEmpty: true));
        Assert.Equal(-1, GatherPlanner.ChooseSlot(Node(6, 6, new NodeSlot(0, 3, 100, 0, true, true)), [], _ => 0));
    }

    // ------------------------------------------------------------ normal node rotation

    private static SkillContext Ctx(int gp, byte job = Min, int maxGp = 1000, uint[]? statuses = null)
        => new()
        {
            Job = job,
            Gp = gp,
            MaxGp = maxGp,
            Level = 100,
            HasStatus = s => statuses != null && statuses.Contains(s),
            ActionReady = _ => true,
            ActionInfo = _ => (1, 0),
        };

    private static GatherStep Normal(NodeState node, SkillContext sk, HashSet<CosmicGatherSkill> enabled, SkillUseCounter? uses = null,
        bool grReady = false, GatherProfile? profile = null, int slot = 0)
        => GatherPlanner.NextNormal(Mission(1, [Min]), node, slot, sk, profile ?? new GatherProfile(), enabled, uses ?? new SkillUseCounter(), grReady);

    private static uint A(CosmicGatherSkill s, byte job = Min) => CosmicGatherActions.For(s, job);

    private static readonly HashSet<CosmicGatherSkill> FieldMastery = [CosmicGatherSkill.FieldMasteryI, CosmicGatherSkill.FieldMasteryII, CosmicGatherSkill.FieldMasteryIII];

    [Theory]
    [InlineData(96, 1000, CosmicGatherSkill.FieldMasteryI)]
    [InlineData(90, 1000, CosmicGatherSkill.FieldMasteryII)]
    [InlineData(60, 1000, CosmicGatherSkill.FieldMasteryIII)]
    [InlineData(40, 1000, CosmicGatherSkill.FieldMasteryIII)]
    [InlineData(40, 120, CosmicGatherSkill.FieldMasteryII)]
    [InlineData(60, 60, CosmicGatherSkill.FieldMasteryI)]
    public void NextNormal_FieldMasteryTier(int chance, int gp, CosmicGatherSkill expected)
    {
        var node = Node(6, 6, new NodeSlot(0, 1, chance, 100, false, true));
        var step = Normal(node, Ctx(gp), FieldMastery);
        Assert.Equal(GatherStepKind.UseAction, step.Kind);
        Assert.Equal(expected, step.Skill);
        Assert.Equal(A(expected), step.ActionId);
    }

    [Fact]
    public void NextNormal_NoFieldMasteryWhenBuffActiveOrChanceFull()
    {
        var node = Node(6, 6, new NodeSlot(0, 1, 90, 100, false, true));
        Assert.Equal(GatherStepKind.GatherSlot, Normal(node, Ctx(1000, statuses: [GatherStatus.GatherChanceUp]), FieldMastery).Kind);
        Assert.Equal(GatherStepKind.GatherSlot, Normal(Node(6, 6, new NodeSlot(0, 1, 100, 100, false, true)), Ctx(1000), FieldMastery).Kind);
        Assert.Equal(CosmicGatherSkill.ClearVision, Normal(node, Ctx(1000, statuses: [GatherStatus.GatherChanceUp]), [CosmicGatherSkill.ClearVision]).Skill);
    }

    [Fact]
    public void NextNormal_GreaterReachAtIntegrityOneOrMaxMinusFour()
    {
        var sk = Ctx(500, statuses: [GatherStatus.GreaterReachReady]);
        var step = Normal(Node(6, 10, new NodeSlot(0, 1, 100, 100, false, true)), sk, [], grReady: true);
        Assert.Equal(new GatherStep(GatherStepKind.UseDutyAction, CosmicGatherActions.DutyActionSlot2, 0), step);
        Assert.Equal(GatherStepKind.UseDutyAction, Normal(Node(1, 10, new NodeSlot(0, 1, 100, 100, false, true)), sk, [], grReady: true).Kind);
        Assert.Equal(GatherStepKind.GatherSlot, Normal(Node(5, 10, new NodeSlot(0, 1, 100, 100, false, true)), sk, [], grReady: true).Kind);
        Assert.Equal(GatherStepKind.GatherSlot, Normal(Node(6, 10, new NodeSlot(0, 1, 100, 100, false, true)), sk, [], grReady: false).Kind);
        Assert.Equal(GatherStepKind.GatherSlot, Normal(Node(6, 10, new NodeSlot(0, 1, 100, 100, false, true)), Ctx(1000, maxGp: 1000, statuses: [GatherStatus.GreaterReachReady]), [], grReady: true).Kind);
    }

    [Fact]
    public void NextNormal_GiftTidingsYieldOrderOnUntouchedNode()
    {
        HashSet<CosmicGatherSkill> set = [CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.Tidings, CosmicGatherSkill.YieldII];
        var node = Node(6, 6, new NodeSlot(0, 1, 100, 50, false, true));
        Assert.Equal(CosmicGatherSkill.GiftII, Normal(node, Ctx(1000), set).Skill);
        Assert.Equal(CosmicGatherSkill.GiftI, Normal(node, Ctx(80), set).Skill);
        Assert.Equal(CosmicGatherSkill.Tidings, Normal(node, Ctx(1000, statuses: [GatherStatus.GiftII]), set).Skill);
        Assert.Equal(CosmicGatherSkill.YieldII, Normal(node, Ctx(1000, statuses: [GatherStatus.GiftII, GatherStatus.Tidings]), set).Skill);
        Assert.Equal(GatherStepKind.GatherSlot, Normal(node, Ctx(1000, statuses: [GatherStatus.GiftI, GatherStatus.Tidings, GatherStatus.YieldUp]), set).Kind);
        // Touched node: no opener buffs.
        Assert.Equal(GatherStepKind.GatherSlot, Normal(Node(5, 6, new NodeSlot(0, 1, 100, 50, false, true)), Ctx(1000), set).Kind);
        // Boon already guaranteed: skip gifts.
        Assert.Equal(CosmicGatherSkill.Tidings, Normal(Node(6, 6, new NodeSlot(0, 1, 100, 100, false, true)), Ctx(1000), set).Skill);
    }

    [Fact]
    public void NextNormal_YieldRespectsMinIntegrity()
    {
        var profile = new GatherProfile();
        profile.Skill(CosmicGatherSkill.YieldII).MinIntegrity = 8;
        var node = Node(6, 6, new NodeSlot(0, 1, 100, 100, false, true));
        Assert.Equal(CosmicGatherSkill.YieldI, Normal(node, Ctx(1000), [CosmicGatherSkill.YieldII, CosmicGatherSkill.YieldI], profile: profile).Skill);
    }

    [Fact]
    public void NextNormal_WiseAndAgelessAtLastIntegrity()
    {
        HashSet<CosmicGatherSkill> set = [CosmicGatherSkill.WiseToTheWorld, CosmicGatherSkill.AgelessWords];
        var last = Node(1, 6, new NodeSlot(0, 1, 100, 100, false, true));
        Assert.Equal(CosmicGatherSkill.WiseToTheWorld, Normal(last, Ctx(0, statuses: [GatherStatus.EurekaMoment]), set).Skill);
        Assert.Equal(26521u, A(CosmicGatherSkill.WiseToTheWorld));

        var uses = new SkillUseCounter { GreaterReachUses = 3 };
        Assert.Equal(CosmicGatherSkill.AgelessWords, Normal(last, Ctx(400), set, uses).Skill);
        uses.GreaterReachUses = 4;
        Assert.Equal(GatherStepKind.GatherSlot, Normal(last, Ctx(400), set, uses).Kind);
        Assert.Equal(GatherStepKind.GatherSlot, Normal(last, Ctx(299), set).Kind);
        Assert.Equal(GatherStepKind.GatherSlot, Normal(Node(2, 6, new NodeSlot(0, 1, 100, 100, false, true)), Ctx(400), set).Kind);
    }

    [Fact]
    public void NextNormal_MaxUsesPerMission()
    {
        var profile = new GatherProfile();
        profile.Skill(CosmicGatherSkill.GiftII).MaxUses = 1;
        var uses = new SkillUseCounter();
        HashSet<CosmicGatherSkill> set = [CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI];
        var node = Node(6, 6, new NodeSlot(0, 1, 100, 50, false, true));

        Assert.Equal(CosmicGatherSkill.GiftII, Normal(node, Ctx(1000), set, uses, profile: profile).Skill);
        uses.Add(CosmicGatherSkill.GiftII);
        Assert.Equal(1, uses.Get(CosmicGatherSkill.GiftII));
        Assert.Equal(CosmicGatherSkill.GiftI, Normal(node, Ctx(1000), set, uses, profile: profile).Skill);
        uses.Reset();
        Assert.Equal(CosmicGatherSkill.GiftII, Normal(node, Ctx(1000), set, uses, profile: profile).Skill);
    }

    [Fact]
    public void NextNormal_BotanistIdsAndInvalidSlot()
    {
        var node = Node(6, 6, new NodeSlot(0, 1, 96, 100, false, true));
        Assert.Equal(218u, Normal(node, Ctx(1000, job: Btn), FieldMastery).ActionId);
        Assert.Equal(GatherStep.Wait, Normal(node, Ctx(1000), FieldMastery, slot: -1));
        Assert.Equal(new GatherStep(GatherStepKind.GatherSlot, 0, 0), Normal(node, Ctx(1000), []));
    }

    // ------------------------------------------------------------ collectables

    private static GatherStep Collectable(GatherPlanner.CollectableState s, SkillContext sk, int charges = 0, int entry = 0, bool always = false, bool stalled = false)
        => GatherPlanner.NextCollectable(s, sk, charges, entry, always, stalled);

    [Fact]
    public void NextCollectable_HighStandardOncePerNode()
    {
        var s = new GatherPlanner.CollectableState(0, 1000, 6, 6, 800, 100);
        Assert.Equal(new GatherStep(GatherStepKind.UseDutyAction, CosmicGatherActions.DutyActionSlot2), Collectable(s, Ctx(1000), charges: 2, entry: 2));
        Assert.Equal(CosmicGatherActions.ScrutinyMiner, Collectable(s, Ctx(1000), charges: 1, entry: 2).ActionId);
        Assert.Equal(GatherStepKind.UseDutyAction, Collectable(s, Ctx(1000), charges: 1, entry: 2, always: true).Kind);
        Assert.Equal(CosmicGatherActions.MeticulousMiner, Collectable(s, Ctx(100), charges: 0, entry: 2).ActionId);
    }

    [Fact]
    public void NextCollectable_RaisePhaseWithHighStandard()
    {
        var sk = Ctx(1000, statuses: [GatherStatus.CollectorsHighStandard]);
        var s = new GatherPlanner.CollectableState(500, 1000, 6, 6, 800, 100);
        Assert.Equal(CosmicGatherActions.ScrutinyMiner, Collectable(s, sk).ActionId);

        var scrutinized = Ctx(1000, statuses: [GatherStatus.CollectorsHighStandard, GatherStatus.Scrutiny]);
        Assert.Equal(CosmicGatherActions.BrazenMiner, Collectable(s, scrutinized).ActionId);
        Assert.Equal(CosmicGatherActions.MeticulousMiner, Collectable(s with { Collectability = 700 }, scrutinized).ActionId);
        Assert.Equal(CosmicGatherActions.BrazenBotanist, Collectable(s, new SkillContext
        {
            Job = Btn, Gp = 1000, MaxGp = 1000, Level = 100,
            HasStatus = x => x is GatherStatus.CollectorsHighStandard or GatherStatus.Scrutiny,
            ActionReady = _ => true, ActionInfo = _ => (1, 0),
        }).ActionId);
    }

    [Fact]
    public void NextCollectable_CollectPhase()
    {
        var done = new GatherPlanner.CollectableState(800, 1000, 3, 6, 800, 100);
        Assert.Equal(new GatherStep(GatherStepKind.Collect, CosmicGatherActions.CollectMiner), Collectable(done, Ctx(1000)));

        var last = done with { Integrity = 1 };
        Assert.Equal(A(CosmicGatherSkill.WiseToTheWorld), Collectable(last, Ctx(0, statuses: [GatherStatus.EurekaMoment])).ActionId);
        Assert.Equal(A(CosmicGatherSkill.AgelessWords), Collectable(last, Ctx(300)).ActionId);
        Assert.Equal(GatherStepKind.Collect, Collectable(last, Ctx(299)).Kind);

        // Stalled raise goes straight to collecting; integrity 1 never raises.
        var low = new GatherPlanner.CollectableState(100, 1000, 6, 6, 800, 100);
        Assert.Equal(GatherStepKind.Collect, Collectable(low, Ctx(100), stalled: true).Kind);
        Assert.Equal(GatherStepKind.Collect, Collectable(low with { Integrity = 1, MaxIntegrity = 1 }, Ctx(100)).Kind);
    }

    [Fact]
    public void CollectableStallTracker_TwoUnchangedOrFiveSeconds()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var tracker = new GatherPlanner.CollectableStallTracker();
        Assert.False(tracker.IsStalled(t0));
        tracker.ActionCompleted(10, t0);
        tracker.ActionCompleted(10, t0.AddSeconds(1));
        Assert.False(tracker.IsStalled(t0.AddSeconds(1)));
        tracker.ActionCompleted(10, t0.AddSeconds(2));
        Assert.True(tracker.IsStalled(t0.AddSeconds(2)));
        tracker.ActionCompleted(20, t0.AddSeconds(3));
        Assert.False(tracker.IsStalled(t0.AddSeconds(4)));
        Assert.True(tracker.IsStalled(t0.AddSeconds(8.5)));
        tracker.Reset();
        Assert.False(tracker.IsStalled(t0.AddSeconds(100)));
    }

    [Fact]
    public void ChooseCordial_OrderReverseAndOvercap()
    {
        Func<uint, bool, bool> all = (_, _) => true;
        Assert.Equal((12669u, false), GatherPlanner.ChooseCordial(0, 1000, false, false, all));
        Assert.Equal((16911u, false), GatherPlanner.ChooseCordial(0, 1000, true, false, all));
        Assert.Equal((6141u, false), GatherPlanner.ChooseCordial(700, 1000, false, true, all));
        Assert.Equal((16911u, false), GatherPlanner.ChooseCordial(840, 1000, false, true, all));
        Assert.Null(GatherPlanner.ChooseCordial(900, 1000, false, true, all));
        Assert.Equal((6141u, true), GatherPlanner.ChooseCordial(0, 1000, false, false, (id, hq) => id == 6141 && hq));
        Assert.Null(GatherPlanner.ChooseCordial(0, 1000, false, false, (_, _) => false));
    }

    // ------------------------------------------------------------ lottery / shop

    [Fact]
    public void Lottery_EmptyWheelIsPicked()
    {
        var w = new Dictionary<uint, int> { [1] = 10 };
        Assert.Equal(0, LotteryPicker.Choose([], [new(1, 1)], w, false, new Random(1)));
        Assert.Equal(1, LotteryPicker.Choose([new(1, 1)], [], w, false, new Random(1)));
    }

    [Fact]
    public void Lottery_SumsAndAverages()
    {
        var w = new Dictionary<uint, int> { [1] = 10, [2] = 5 };
        Assert.Equal(0, LotteryPicker.Choose([new(1, 1)], [new(2, 1)], w, false, new Random(1)));
        Assert.Equal(1, LotteryPicker.Choose([new(1, 1)], [new(2, 1), new(2, 1), new(2, 1)], w, false, new Random(1)));
        // Average: left 7.5 vs right 10/3.
        Assert.Equal(0, LotteryPicker.Choose([new(1, 1), new(2, 1)], [new(1, 1), new(3, 1), new(3, 1)], w, true, new Random(1)));
        // Equal averages: the smaller wheel gets the bigger bonus.
        Assert.Equal(0, LotteryPicker.Choose([new(1, 1)], [new(1, 1), new(1, 1)], w, true, new Random(1)));
        Assert.Equal(1, LotteryPicker.Choose([new(2, 1), new(2, 1), new(2, 1)], [new(2, 1)], w, true, new Random(1)));
    }

    [Fact]
    public void Lottery_TieIsRandom()
    {
        var w = new Dictionary<uint, int> { [1] = 10, [2] = 5 };
        var picks = Enumerable.Range(0, 40)
            .Select(seed => LotteryPicker.Choose([new(2, 1), new(2, 1)], [new(1, 1)], w, false, new Random(seed)))
            .ToHashSet();
        Assert.Equal(new HashSet<int> { 0, 1 }, picks);
        Assert.True(LotteryPicker.ContinueSpinning(1500, 500));
        Assert.False(LotteryPicker.ContinueSpinning(1499, 500));
        Assert.True(LotteryPicker.ContinueSpinning(1000, -300));
        Assert.Single(LotteryPicker.ValidPrizes([new(0, 1), new(5, 1)]));
    }

    [Fact]
    public void Shop_AvailableNeverNegative()
    {
        Assert.Equal(0, ShopPlanner.Available(100, 500));
        Assert.Equal(1000, ShopPlanner.Available(1000, -5));
        Assert.Equal(700, ShopPlanner.Available(1000, 300));
    }

    [Fact]
    public void Shop_UnifiedPriorityBuyCountKeepStockContinuous()
    {
        var keep = new ShopEntry { ItemId = 1, KeepStock = 2 };
        var buy = new ShopEntry { ItemId = 2, BuyCount = 3 };
        var cont = new ShopEntry { ItemId = 3, Continuous = true };
        var list = new[] { keep, cont, buy };
        Func<uint, int> price = id => id switch { 1 => 1000, 2 => 200, 3 => 100, _ => 0 };

        Assert.Equal(new ShopPurchase(buy, ShopRound.BuyCount, 3, 200), ShopPlanner.Next(list, price, _ => 0, 10000, 0, 99));
        buy.BuyCount = 0;
        Assert.Equal(new ShopPurchase(keep, ShopRound.KeepStock, 2, 1000), ShopPlanner.Next(list, price, _ => 0, 10000, 0, 99));
        Assert.Equal(new ShopPurchase(keep, ShopRound.KeepStock, 1, 1000), ShopPlanner.Next(list, price, Held((1, 1)), 10000, 0, 99));
        Assert.Equal(new ShopPurchase(cont, ShopRound.Continuous, 50, 100), ShopPlanner.Next(list, price, Held((1, 2)), 10000, 5000, 99));
        Assert.Equal(new ShopPurchase(cont, ShopRound.Continuous, 20, 100), ShopPlanner.Next(list, price, Held((1, 2)), 10000, 0, 20));
        Assert.Equal(new ShopPurchase(cont, ShopRound.Continuous, 9, 100), ShopPlanner.Next(list, price, _ => 0, 1900, 1000, 99)); // keep-stock unaffordable
        Assert.Null(ShopPlanner.Next(list, price, Held((1, 2)), 99, 0, 99));
        Assert.False(ShopPlanner.HasWork(list, price, Held((1, 2)), 1000, 1000));
    }

    [Fact]
    public void Shop_SetContinuousKeepsOnlyOne()
    {
        var shop = new ShopSettings();
        var g = new ShopEntry { ItemId = 1, Continuous = true };
        var m1 = new ShopEntry { ItemId = 2, Continuous = true };
        var m2 = new ShopEntry { ItemId = 3 };
        shop.GearList.Add(g);
        shop.MaterialList.AddRange([m1, m2]);

        ShopPlanner.SetContinuous(shop, m2, true);
        Assert.Equal([false, false, true], new[] { g, m1, m2 }.Select(e => e.Continuous));
        ShopPlanner.SetContinuous(shop, m2, false);
        Assert.All(new[] { g, m1, m2 }, e => Assert.False(e.Continuous));
    }

    [Fact]
    public void Shop_BookletAndMountExchange()
    {
        var s = new ShopSettings { TokenToBooklet = true, TokenThreshold = 900, BookletToMount = true, BookletThreshold = 60 };
        Assert.True(ShopPlanner.CanExchangeBooklet(s, MoonRegistry.Phaenna, 900));
        Assert.False(ShopPlanner.CanExchangeBooklet(s, MoonRegistry.Phaenna, 899));
        Assert.False(ShopPlanner.CanExchangeBooklet(s, MoonRegistry.Sinus, 5000));
        Assert.True(ShopPlanner.CanExchangeMount(s, MoonRegistry.Oizys, 60, false, 0));
        Assert.False(ShopPlanner.CanExchangeMount(s, MoonRegistry.Oizys, 60, true, 0));
        Assert.False(ShopPlanner.CanExchangeMount(s, MoonRegistry.Oizys, 60, false, 1));
        Assert.Equal(9, ShopPlanner.BookletQuantity(5000, 100));
        Assert.Equal(3, ShopPlanner.BookletQuantity(350, 100));
        Assert.Equal(0, ShopPlanner.BookletQuantity(350, 0));
    }

    // ------------------------------------------------------------ hub

    private static HubFacts Hub(CosmicConfiguration cfg, byte job = Min, MoonInfo? moon = null, bool redAlert = false, int equipped = 100, int any = 100,
        int dronebits = 0, int planet = 0, ulong contentId = 0, bool spiritbond = false)
        => new()
        {
            CurrentJob = job,
            Moon = moon ?? MoonRegistry.Sinus,
            Effective = cfg.Effective(contentId),
            RedAlertActive = redAlert,
            LowestEquippedCondition = equipped,
            LowestAnyCondition = any,
            SpiritbondReady = spiritbond,
            MateriaUnlocked = true,
            Dronebits = dronebits,
            PlanetCredits = planet,
        };

    [Fact]
    public void HubEvaluate_RedAlertSuppressesEverything()
    {
        var cfg = new CosmicConfiguration { NoHubDuringRedAlert = true };
        cfg.Maintenance.NpcRepair = true;
        var needs = HubPlanner.Evaluate(cfg, Hub(cfg, redAlert: true, any: 10), false);
        Assert.Equal(new HubNeeds(false, false, false, false, false, false, false), needs);
        Assert.True(HubPlanner.Evaluate(cfg, Hub(cfg, redAlert: false, any: 10), false).NpcRepair);
        cfg.NoHubDuringRedAlert = false;
        Assert.True(HubPlanner.Evaluate(cfg, Hub(cfg, redAlert: true, any: 10), false).NpcRepair);
    }

    [Fact]
    public void HubEvaluate_NpcVersusSelfRepairByJob()
    {
        var cfg = new CosmicConfiguration();
        cfg.Maintenance.NpcRepair = true;
        var npc = HubPlanner.Evaluate(cfg, Hub(cfg, any: 50), false);
        Assert.True(npc.NpcRepair);
        Assert.False(npc.SelfRepair);
        Assert.True(npc.AnyHubTrip);

        cfg.Maintenance.NpcRepair = false;
        Assert.True(HubPlanner.Evaluate(cfg, Hub(cfg, job: Min, any: 50), false).SelfRepair);   // gatherer default on
        Assert.False(HubPlanner.Evaluate(cfg, Hub(cfg, job: 8, any: 50), false).SelfRepair);    // crafter default off
        Assert.False(HubPlanner.Evaluate(cfg, Hub(cfg, job: Min, any: 51), false).SelfRepair);

        cfg.Characters[7] = new CharacterOverrides { SelfRepairCrafter = true, RepairThreshold = 80 };
        Assert.True(HubPlanner.Evaluate(cfg, Hub(cfg, job: 8, any: 70, contentId: 7), false).SelfRepair);
        Assert.False(HubPlanner.Evaluate(cfg, Hub(cfg, job: 8, any: 70, contentId: 8), false).SelfRepair);
    }

    [Fact]
    public void HubEvaluate_RepairAllGearChoosesCondition()
    {
        var cfg = new CosmicConfiguration();
        Assert.True(HubPlanner.Evaluate(cfg, Hub(cfg, equipped: 100, any: 10), false).SelfRepair);
        cfg.Maintenance.RepairAllGear = false;
        Assert.False(HubPlanner.Evaluate(cfg, Hub(cfg, equipped: 100, any: 10), false).SelfRepair);
        Assert.True(HubPlanner.Evaluate(cfg, Hub(cfg, equipped: 10, any: 100), false).SelfRepair);
    }

    [Fact]
    public void HubEvaluate_ReentrySuppressesLotteryAndDrones()
    {
        var cfg = new CosmicConfiguration();
        cfg.Lottery.BetweenRuns = true;
        var f = Hub(cfg, moon: MoonRegistry.Oizys, dronebits: 5000, planet: 5000);
        var needs = HubPlanner.Evaluate(cfg, f, false);
        Assert.True(needs.Lottery);
        Assert.True(needs.BuyDrones);
        var suppressed = HubPlanner.Evaluate(cfg, f, true);
        Assert.False(suppressed.Lottery);
        Assert.False(suppressed.BuyDrones);
        Assert.False(HubPlanner.Evaluate(cfg, Hub(cfg, moon: MoonRegistry.Sinus, dronebits: 5000), false).BuyDrones);
    }

    [Fact]
    public void HubEvaluate_ExtractOnlyForGatherers()
    {
        var cfg = new CosmicConfiguration();
        Assert.True(HubPlanner.Evaluate(cfg, Hub(cfg, job: Min, spiritbond: true), false).Extract);
        Assert.False(HubPlanner.Evaluate(cfg, Hub(cfg, job: 8, spiritbond: true), false).Extract);
        Assert.False(HubPlanner.Evaluate(cfg, Hub(cfg, job: Min, spiritbond: false), false).Extract);
    }

    [Fact]
    public void HubHelpers_DronesMenuIndexAndHubReturn()
    {
        var d = new DroneSettings { BuyThreshold = 4000, BoxCap = 5 };
        Assert.True(HubPlanner.CanBuyDroneBoxes(d, 4000, 4));
        Assert.False(HubPlanner.CanBuyDroneBoxes(d, 4000, 5));
        Assert.False(HubPlanner.CanBuyDroneBoxes(d, 3999, 0));
        Assert.Equal(2, HubPlanner.DroneBoxQuantity(10000, 1000, 5, 3));
        Assert.Equal(10, HubPlanner.DroneBoxQuantity(10000, 1000, 0, 3));
        Assert.Equal(0, HubPlanner.DroneBoxQuantity(10000, 1000, 5, 9));

        Assert.Equal(1, HubPlanner.ResearchMenuIndex(10, j => j == 9 ? 0 : 50));
        Assert.Equal(0, HubPlanner.ResearchMenuIndex(8, _ => 50));
        Assert.Equal(10, HubPlanner.ResearchMenuIndex(18, _ => 50));

        Assert.True(HubPlanner.HubReturnAllowed(new MovementSettings()));
        Assert.False(HubPlanner.HubReturnAllowed(new MovementSettings { AvoidHubReturn = true }));
        Assert.True(HubPlanner.HubReturnAllowed(new MovementSettings { AvoidHubReturn = true, HubActivityExempt = true }));
        Assert.False(HubPlanner.HubReturnAllowed(new MovementSettings { UseHubReturn = false, HubActivityExempt = true }));
    }

    [Fact]
    public void PathPlanner_RespectsMovementSettings()
    {
        PathOption[] options =
        [
            new(PathKind.Direct, 100),
            new(PathKind.HubThenDirect, 50),
            new(PathKind.Aethernet, 30),
            new(PathKind.RedAlertNpc, 10),
            new(PathKind.HubThenAethernet, 0),
        ];
        Assert.Equal(PathKind.Aethernet, PathPlanner.Best(options, new MovementSettings())!.Value.Kind);
        Assert.Equal(PathKind.HubThenDirect, PathPlanner.Best(options, new MovementSettings { UseAethernet = false })!.Value.Kind);
        Assert.Equal(PathKind.Direct, PathPlanner.Best(options, new MovementSettings { UseAethernet = false, AvoidHubReturn = true })!.Value.Kind);
        Assert.Equal(PathKind.Direct, PathPlanner.Best(options, new MovementSettings { UseAethernet = false, UseHubReturn = false })!.Value.Kind);
        Assert.Equal(PathKind.RedAlertNpc, PathPlanner.Best(options, new MovementSettings { UseRedAlertNpc = true })!.Value.Kind);
        Assert.Null(PathPlanner.Best([new(PathKind.Direct, 0)], new MovementSettings()));
    }
}
