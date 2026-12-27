using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Ruri.Quests.Offers;
using Ruri.Quests.Work;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestGameAdapterTests
{
    private static readonly Lazy<QuestPathLibrary> Library = new(QuestPathLibrary.Load);
    private static readonly QuestNameTable Names = QuestNameTable.Load();
    private static readonly QuestOfferBook Book = QuestOfferBook.Load();

    // ---------------- names ----------------

    [Fact]
    public void EveryNameOfTheLibraryResolves()
    {
        var names = Library.Value.CollectNames();
        Assert.DoesNotContain(names.Aetherytes, static name => Names.Aetheryte(name) is null);
        Assert.DoesNotContain(names.AethernetShards, static name => Names.AethernetShard(name) is null || Names.AethernetTerritory(name) is null);
        Assert.DoesNotContain(names.Emotes, static name => Names.Emote(name) is null);
        Assert.DoesNotContain(names.Actions, static name => Names.Action(name) is null);
        Assert.DoesNotContain(names.Statuses, static name => Names.Status(name) is null);
        Assert.Equal(
            QuestNameTable.PlaceholderClasses.Order(),
            names.ClassJobs.Where(static name => Names.ClassJobs(name).Count == 0).Order());
    }

    [Theory]
    [InlineData("Ultima Thule - Base Omicron", 181u, 960u)]
    [InlineData("Gridania", 2u, 132u)]
    [InlineData("Western Thanalan - Horizon", 17u, 140u)]
    public void AetheryteRows(string name, uint id, uint territory)
        => Assert.Equal(new QuestNamedAetheryte(id, territory), Names.FindAetheryte(name));

    [Theory]
    [InlineData("[Ul'dah] Weavers' Guild", 47u, 131u)]
    [InlineData("[Firmament] The Mattock", 2011374u, 886u)]
    [InlineData("[Ishgard] Firmament", QuestNameTable.FirmamentEntrance, 886u)]
    public void ShardRows(string name, uint id, uint territory)
        => Assert.Equal(new QuestNamedAetheryte(id, territory), Names.FindShard(name));

    [Fact]
    public void TeleportsStandWhereTheirStepsUseThem()
    {
        // Most steps of a teleport are in its own territory, so a wrong row shows as a name whose steps never are.
        // The exceptions are cities left at once for a neighbouring territory.
        var uses = Library.Value.AllSteps()
            .Where(static entry => entry.Step.AetheryteShortcut is not null)
            .GroupBy(static entry => entry.Step.AetheryteShortcut!)
            .Where(group => group.All(entry => entry.Step.Territory != Names.FindAetheryte(group.Key)!.Value.Territory))
            .Select(static group => group.Key)
            .ToArray();
        Assert.Empty(uses);
    }

    [Fact]
    public void FirmamentCrystalsAreMarked()
    {
        Assert.True(Names.IsFirmament(2011373));
        Assert.True(Names.IsFirmament(QuestNameTable.FirmamentEntrance));
        Assert.False(Names.IsFirmament(70));
        Assert.Equal(8, Names.FirmamentPlaces.Count);
    }

    [Fact]
    public void DutyActionIsAGeneralAction()
    {
        Assert.Equal((26u, true), QuestActionId.Decode(Names.Action("Duty Action I")!.Value));
        Assert.Equal((97u, false), QuestActionId.Decode(Names.Action("Heavy Shot")!.Value));
    }

    [Fact]
    public void ClassCategories()
    {
        Assert.Equal(Enumerable.Range(8, 8).Select(static id => (uint)id), Names.ClassJobs("DoH"));
        Assert.Contains(19u, Names.ClassJobs("DoW"));
        Assert.Contains(6u, Names.ClassJobs("DoM"));
        Assert.Empty(Names.ClassJobs("DoW").Intersect(Names.ClassJobs("DoM")));
        Assert.Empty(Names.ClassJobs("no such class"));
    }

    // ---------------- texts ----------------

    [Theory]
    [InlineData("  你好\n世界 ", "你好 世界")]
    [InlineData("文字", "文字")]
    [InlineData("/shout x", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void ChatTextIsOneSafeLine(string? message, string? expected) => Assert.Equal(expected, QuestChatText.Clean(message));

    [Fact]
    public void ChatTextThatIsTooLongIsNotSent() => Assert.Null(QuestChatText.Clean(new string('长', 200)));

    [Theory]
    [InlineData("陷入无法战斗状态。\n要传送到返回点吗？\n当前返回点：乌尔达哈来生回廊", true)]
    [InlineData("接受复活吗？", false)]
    [InlineData("要将这里设置为返回点吗？", false)]
    [InlineData("", false)]
    public void OnlyTheReturnQuestionIsAnsweredWhenDead(string prompt, bool expected)
        => Assert.Equal(expected, QuestPrompts.IsReturnToHomePoint(prompt));

    // ---------------- offers ----------------

    private sealed class OfferState : IQuestOfferState
    {
        public HashSet<ushort> Accepted { get; } = [];

        public HashSet<ushort> Completed { get; } = [];

        public Dictionary<ushort, byte> Sequences { get; } = [];

        public int Level { get; set; } = 100;

        public bool DailyDone { get; set; }

        public bool DailyOffered { get; set; } = true;

        public bool RepeatDone { get; set; }

        public TribeStanding Standing { get; set; } = new(8, 0, 0);

        public HashSet<uint> Mounts { get; } = [];

        public bool? Achievement { get; set; }

        public bool IsAccepted(ushort quest) => Accepted.Contains(quest);

        public bool IsCompleted(ushort quest) => Completed.Contains(quest);

        public byte Sequence(ushort quest) => Sequences.GetValueOrDefault(quest);

        public bool IsDailyCompleted(ushort quest) => DailyDone;

        public bool IsDailyOffered(QuestOffer quest) => DailyOffered;

        public bool IsRepeatFlagSet(byte flag) => RepeatDone;

        public byte MaxExpansion { get; set; } = 5;

        public int MaxLevel => 100;

        public int BestLevel(IReadOnlyList<uint> classes) => Level;

        public uint FirstClass { get; set; } = 5;

        public byte StartTown { get; set; } = 2;

        public byte GrandCompany { get; set; } = 2;

        public byte GrandCompanyRank { get; set; } = 5;

        public TribeStanding Tribe(uint tribe) => Standing;

        public byte DeliveryLevel { get; set; }

        public IReadOnlySet<ushort>? OpenCrystariumQuests { get; set; }

        public bool HasRetainers { get; set; }

        public bool? IsAchievementComplete(int achievement) => Achievement;

        public bool IsMountUnlocked(uint mount) => Mounts.Contains(mount);

        public bool IsUnlockLinkUnlocked(uint link) => false;

        public bool DutyDone { get; set; }

        public bool IsDutyCompleted(uint instanceContent) => DutyDone;

        public int Satisfaction { get; set; }

        public int SatisfactionRank(uint npc) => Satisfaction;

        public bool FestivalOn { get; set; }

        public bool IsFestivalActive(uint festival) => FestivalOn;

        public int ChocoboRank => 0;

        public int? DomanEnclaveMilestone { get; set; }

        public int EorzeaTime { get; set; } = 1200;

        public string QuestName(ushort quest) => $"#{quest}";

        public string ClassNames(IReadOnlyList<uint> classes) => "采矿工";
    }

    private static QuestOffer Offer(ushort id) => new() { Id = id, Name = "x" };

    private static string? WhyNot(QuestOffer offer, OfferState state) => QuestOfferRules.WhyNot(Book.Complete(offer), state, Book);

    [Fact]
    public void PlainQuestCanBeAccepted() => Assert.Null(WhyNot(Offer(4000), new OfferState()));

    [Fact]
    public void AcceptedAndCompletedQuestsCannot()
    {
        Assert.Equal("已经接了", WhyNot(Offer(4000), new OfferState { Accepted = { 4000 } }));
        Assert.Equal("已经完成", WhyNot(Offer(4000), new OfferState { Completed = { 4000 } }));
    }

    [Fact]
    public void CrystariumStoriesWaitForTheirRank()
    {
        Assert.Contains("交到 4 级", WhyNot(Offer(3231), new OfferState { OpenCrystariumQuests = new HashSet<ushort> { 3230 } }));
        Assert.Null(WhyNot(Offer(3231), new OfferState { OpenCrystariumQuests = new HashSet<ushort> { 3231 } }));
        Assert.Null(WhyNot(Offer(3231), new OfferState()));
        Assert.Contains("前置任务", WhyNot(Offer(3242), new OfferState { Completed = { 3229, 3232, 3235, 3238, 3654 } }));
        Assert.Null(WhyNot(Offer(3242), new OfferState { Completed = { 3229, 3232, 3235, 3238, 3241, 3654 } }));
    }

    [Fact]
    public void RepeatableQuestsFollowTheirPeriod()
    {
        var weekly = Offer(2380) with { Repeatable = true, RepeatFlag = 7 };
        Assert.Null(WhyNot(weekly, new OfferState { Completed = { 2380 } }));
        Assert.Contains("这一期", WhyNot(weekly, new OfferState { RepeatDone = true }));
        var daily = Offer(4607) with { Repeatable = true, Tribe = 16 };
        Assert.Null(WhyNot(daily, new OfferState { Completed = { 4607 } }));
        Assert.Equal("今天已经做过", WhyNot(daily, new OfferState { DailyDone = true }));
        Assert.Contains("没有给出", WhyNot(daily, new OfferState { DailyOffered = false }));
    }

    [Fact]
    public void PrerequisitesByJoinAndSequence()
    {
        var both = Offer(4000) with { Previous = [new(1), new(2, 3)], PreviousJoin = QuestJoin.All };
        Assert.Contains("「#1」、「#2」", WhyNot(both, new OfferState()));
        Assert.Contains("#2", WhyNot(both, new OfferState { Completed = { 1 } }));
        Assert.Null(WhyNot(both, new OfferState { Completed = { 1 }, Accepted = { 2 }, Sequences = { [2] = 3 } }));
        Assert.NotNull(WhyNot(both, new OfferState { Completed = { 1 }, Accepted = { 2 }, Sequences = { [2] = 2 } }));
        var either = both with { PreviousJoin = QuestJoin.AtLeastOne };
        Assert.Null(WhyNot(either, new OfferState { Completed = { 1 } }));
        Assert.Contains("之一", WhyNot(either, new OfferState()));
    }

    [Fact]
    public void ExtraPrerequisitesAreAddedOnce()
    {
        var completed = Book.Complete(Offer(803) with { Previous = [new(802)] });
        Assert.Equal([new QuestPrerequisite(802)], completed.Previous);
        Assert.Contains("#1221", WhyNot(Offer(1465), new OfferState()));
    }

    [Fact]
    public void LevelDutyTribeAndCompany()
    {
        Assert.Contains("50 级", WhyNot(Offer(4000) with { Level = 50, Classes = [16] }, new OfferState { Level = 49 }));
        var duty = Offer(4000) with { Duties = [1] };
        Assert.Contains("副本", WhyNot(duty, new OfferState()));
        Assert.Null(WhyNot(duty, new OfferState { DutyDone = true }));
        var story = Offer(4000) with { Tribe = 16, TribeRank = 3 };
        Assert.Contains("友好度", WhyNot(story, new OfferState { Standing = new(3, 10, 20) }));
        Assert.Contains("友好度", WhyNot(story, new OfferState { Standing = new(2, 30, 20) }));
        Assert.Null(WhyNot(story, new OfferState { Standing = new(3, 20, 20) }));
        Assert.Null(WhyNot(story, new OfferState { Standing = new(4, 0, 20) }));
        Assert.Contains("军衔", WhyNot(Offer(4000) with { GrandCompany = 2, GrandCompanyRank = 6 }, new OfferState()));
        Assert.Contains("别的大国防联军", WhyNot(Offer(4000) with { GrandCompany = 1 }, new OfferState()));
    }

    [Fact]
    public void LocksAndStartsRuleOut()
    {
        Assert.Contains("互斥", WhyNot(Offer(4000) with { Locks = [7], LocksJoin = QuestJoin.AtLeastOne }, new OfferState { Completed = { 7 } }));
        Assert.Null(WhyNot(Offer(4000) with { Locks = [7, 8], LocksJoin = QuestJoin.All }, new OfferState { Completed = { 7 } }));
        Assert.Contains("互斥", WhyNot(Offer(683), new OfferState { Completed = { 684 } }));
        Assert.Contains("起始城市", WhyNot(Offer(107), new OfferState()));
        Assert.Null(WhyNot(Offer(107), new OfferState { StartTown = 1 }));
        // 181 is closed to characters that started as archers, 21 to everybody else.
        Assert.Contains("起始职业", WhyNot(Offer(181), new OfferState { FirstClass = 5 }));
        Assert.Contains("起始职业", WhyNot(Offer(21), new OfferState { FirstClass = 4 }));
        Assert.Null(WhyNot(Offer(21), new OfferState { FirstClass = 5 }));
        Assert.Contains("移除", WhyNot(Offer(487), new OfferState()));
        Assert.Contains("资料片", WhyNot(Offer(4000) with { Expansion = 5 }, new OfferState { MaxExpansion = 4 }));
    }

    [Fact]
    public void UnknownStatesRefuse()
    {
        Assert.Contains("没有加载", WhyNot(Offer(4081), new OfferState()));
        Assert.Contains("没完成", WhyNot(Offer(4081), new OfferState { Achievement = false }));
        Assert.Null(WhyNot(Offer(4081), new OfferState { Achievement = true }));
        Assert.Contains("没有加载", WhyNot(Offer(3153), new OfferState { Completed = { 3141 } }));
    }

    [Fact]
    public void FestivalTimeMountAndDelivery()
    {
        Assert.Contains("季节活动", WhyNot(Offer(4000) with { Festival = 11 }, new OfferState()));
        Assert.Null(WhyNot(Offer(4000) with { Festival = 11 }, new OfferState { FestivalOn = true }));
        var night = Offer(4000) with { BellStart = 1800, BellEnd = 600 };
        Assert.Contains("18:00", WhyNot(night, new OfferState()));
        Assert.Null(WhyNot(night, new OfferState { EorzeaTime = 559 }));
        Assert.Null(WhyNot(night, new OfferState { EorzeaTime = 1800 }));
        Assert.Contains("坐骑", WhyNot(Offer(4000) with { Mount = 1 }, new OfferState()));
        Assert.Null(WhyNot(Offer(4000) with { Mount = 1 }, new OfferState { Mounts = { 1 } }));
        Assert.Contains("满意度", WhyNot(Offer(4000) with { SatisfactionNpc = 2, SatisfactionLevel = 4 }, new OfferState { Satisfaction = 3 }));
        Assert.Contains("送信", WhyNot(Offer(1481) with { DeliveryLevel = 3 }, new OfferState { DeliveryLevel = 2 }));
    }

    [Fact]
    public void DailiesAreThreeDifferentOnesPerNpc()
    {
        var quests = Enumerable.Range(1, 10).Select(static id => Offer((ushort)id) with { Issuer = 1, TribeRank = 1 })
            .Concat(Enumerable.Range(11, 4).Select(static id => Offer((ushort)id) with { Issuer = 2, TribeRank = 1 }))
            .ToArray();
        for (var seed = 0; seed < 256; seed++)
        {
            var offered = AlliedDailyDraw.Offered(quests, (byte)seed, 5, false);
            Assert.Equal(6, offered.Distinct().Count());
            Assert.Equal(3, offered.Count(static id => id <= 10));
            Assert.Equal(offered.Order(), AlliedDailyDraw.Offered(quests.Reverse(), (byte)seed, 5, false).Order());
        }
    }

    [Fact]
    public void DailiesOfTheRankHaveOneExclusive()
    {
        var quests = Enumerable.Range(1, 9).Select(static id => Offer((ushort)id) with { Issuer = 1, TribeRank = 3, DailyPool = id > 6 ? (byte)3 : (byte)1 }).ToArray();
        for (var seed = 0; seed < 256; seed++)
        {
            var offered = AlliedDailyDraw.Offered(quests, (byte)seed, 3, false);
            Assert.Equal(3, offered.Distinct().Count());
            Assert.Single(offered, static id => id > 6);
        }

        Assert.Empty(AlliedDailyDraw.Offered(quests, 1, 0, false));
        Assert.Empty(AlliedDailyDraw.Offered(quests, 1, 2, false));
        Assert.Empty(AlliedDailyDraw.Offered(quests, 1, 4, true));
    }

    [Fact]
    public void CrystalsThePathAttunesItselfAreNotNeeded()
    {
        QuestStep Step(QuestStepType type) => new() { Type = type, Territory = 1 };
        var needed = QuestCrystalNeeds.Of(
            [
                Step(QuestStepType.WalkTo) with { AetheryteShortcut = "Gridania" },
                Step(QuestStepType.AttuneAetheryte) with { Aetheryte = "Kugane" },
                Step(QuestStepType.WalkTo) with { AetheryteShortcut = "Kugane" },
                Step(QuestStepType.WalkTo) with
                {
                    AetheryteShortcut = "Ishgard",
                    SkipConditions = new() { AetheryteShortcutIf = new() { AetheryteLocked = "Ishgard" } },
                },
                Step(QuestStepType.WalkTo) with { AethernetShortcut = new("[Ul'dah] Aetheryte Plaza", "[Ul'dah] Weavers' Guild") },
            ],
            Names);
        Assert.Equal([2u, 9u, 47u], needed);
    }

    // ---------------- nodes ----------------

    private static QuestGatheringLocation Place(float x, int? minimum = null, int? maximum = null) => new(new Vector3(x, 0, 0), minimum, maximum, null, null);

    private static QuestObject Node(uint id, float x, bool up = true)
        => new((ulong)(id * 1000 + x), id, QuestObjectKind.GatheringPoint, new Vector3(x, 0, 0), 0.5f, up, 0, string.Empty);

    private static QuestGatheringPoint Point(params QuestGatheringNode[] nodes) => new()
    {
        Id = 1,
        NameEn = "x_MIN",
        Group = "x",
        Steps = [new QuestStep { Type = QuestStepType.None, Territory = 5 }],
        Groups = [new QuestGatheringGroup(nodes)],
    };

    [Fact]
    public void NodesWithFewerPlacesComeFirst()
    {
        var nodes = QuestNodeRoute.Nodes(Point(new(1, null, [Place(0), Place(5)]), new(2, null, [Place(9)]), new(3, null, [])));
        Assert.Equal([2u, 1u], nodes.Select(static node => node.Target));
    }

    [Fact]
    public void NextNodeIsOneThatIsUpOrNotLoadedYet()
    {
        QuestGatheringNode[] nodes = [new(1, null, [Place(0)]), new(2, null, [Place(10)]), new(3, null, [Place(200)])];
        Assert.Equal(1, QuestNodeRoute.Next(nodes, 0, Vector3.Zero, [Node(2, 10)]));
        Assert.Equal(2, QuestNodeRoute.Next(nodes, 0, Vector3.Zero, []));
        Assert.Equal(0, QuestNodeRoute.Next(nodes[..2], 1, Vector3.Zero, [Node(1, 0)]));
        Assert.Equal(-1, QuestNodeRoute.Next(nodes[..2], 0, Vector3.Zero, []));
        // An object of the same id elsewhere belongs to another point.
        Assert.Equal(-1, QuestNodeRoute.Next(nodes[..1], 0, Vector3.Zero, [Node(1, 30)]));
    }

    [Fact]
    public void StandPointIsInTheAllowedPart()
    {
        var location = new QuestGatheringLocation(new Vector3(10, 2, 10), -90, 90, 2f, 4f);
        for (var step = 0; step <= 10; step++)
        {
            var offset = QuestNodeRoute.StandPoint(location, step / 10f, step / 10f) - location.Position;
            Assert.InRange(offset.Length(), 1.99f, 4.01f);
            Assert.True(offset.Z >= -0.01f);
            Assert.Equal(0, offset.Y);
        }

        Assert.InRange((QuestNodeRoute.StandPoint(Place(0), 0.3f, 0.5f) - Vector3.Zero).Length(), 1f, 3f);
    }

    private sealed class Field : IQuestTravel, IQuestNodeWindow
    {
        public List<QuestObject> Objects { get; } = [];

        public Vector3 Player { get; set; }

        public Dictionary<uint, int> Bag { get; } = [];

        public int FreeSlots { get; set; } = 10;

        public uint Offered { get; set; } = 2_001_388;

        public int NodeUses { get; set; } = 3;

        public bool Misses { get; set; }

        public string? MoveFails { get; set; }

        public bool Open { get; private set; }

        public int Closed { get; private set; }

        public int Moves { get; private set; }

        private int _left;
        private QuestObject? _node;

        public bool Interact(QuestObject target)
        {
            if (Open || !target.Targetable || Vector3.Distance(Player, target.Position) > 4)
                return false;
            Open = true;
            _left = NodeUses;
            _node = target;
            return true;
        }

        public Task<string?> MoveToAsync(QuestStep step, Vector3 position, uint? target, float stopDistance, bool fly, CancellationToken ct)
        {
            Moves++;
            if (MoveFails is null)
                Player = position;
            return Task.FromResult(MoveFails);
        }

        public Task<string?> DirectAsync(IReadOnlyList<Vector3> waypoints, bool fly, float stopDistance, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<bool> LandAsync(CancellationToken ct) => Task.FromResult(true);

        public Task StopAsync() => Task.CompletedTask;

        public Task<bool> IsOpenAsync(CancellationToken ct) => Task.FromResult(Open);

        public Task<IReadOnlyList<uint>> SlotsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<uint>>(Open ? [0, Offered] : []);

        public Task<bool> GatherAsync(int slot, CancellationToken ct)
        {
            Assert.Equal(1, slot);
            if (!Misses)
                Bag[Offered] = Bag.GetValueOrDefault(Offered) + 1;
            if (--_left <= 0)
            {
                Open = false;
                Objects.Remove(_node!);
            }

            return Task.FromResult(true);
        }

        public Task CloseAsync(CancellationToken ct)
        {
            Open = false;
            Closed++;
            return Task.CompletedTask;
        }
    }

    private static async Task<string?> GatherAsync(Field field, QuestGatheringPoint point, int count, uint item = 2_001_388)
    {
        var game = new FieldGame(field);
        var gatherer = new QuestNodeGatherer(
            game, field, field, static _ => { }, static id => $"物品{id}", new QuestNodeLimits { Respawn = TimeSpan.FromSeconds(2) },
            static (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }, static () => 0.5f);
        return await gatherer.GatherAsync(new QuestGatherItem { ItemId = item, ItemCount = count }, point, CancellationToken.None);
    }

    [Fact]
    public async Task GathersAcrossNodesUntilTheCountIsOwned()
    {
        var field = new Field { Objects = { Node(1, 10), Node(2, 60) } };
        Assert.Null(await GatherAsync(field, Point(new(1, null, [Place(10)]), new(2, null, [Place(60)])), 5));
        Assert.Equal(5, field.Bag[2_001_388]);
        Assert.False(field.Open);
        Assert.Equal(1, field.Closed);
    }

    [Fact]
    public async Task NothingToDoWhenOwned()
    {
        var field = new Field { Bag = { [2_001_388] = 5 } };
        Assert.Null(await GatherAsync(field, Point(new QuestGatheringNode(1, null, [Place(10)])), 5));
        Assert.Equal(0, field.Moves);
    }

    [Fact]
    public async Task NodeWithSeveralPlacesIsFoundFromItsMiddle()
    {
        var field = new Field { Objects = { Node(1, 120) } };
        Assert.Null(await GatherAsync(field, Point(new QuestGatheringNode(1, null, [Place(100), Place(120)])), 1));
    }

    [Fact]
    public async Task StopsWithAReason()
    {
        var nodes = Point(new QuestGatheringNode(1, null, [Place(10)]));
        Assert.Contains("没有刷新", await GatherAsync(new Field(), nodes, 1));
        Assert.Contains("没有物品", await GatherAsync(new Field { Objects = { Node(1, 10) }, Offered = 7 }, nodes, 1));
        var field = new Field { Objects = { Node(1, 10) }, MoveFails = "路不通" };
        Assert.Contains("路不通", await GatherAsync(field, nodes, 1));
        // Six tries at the node: one place beside it, then the node itself.
        Assert.Equal(12, field.Moves);
        Assert.Contains("持有数量到上限", await GatherAsync(new Field { Objects = { Node(1, 10) }, Misses = true, NodeUses = 50 }, nodes, 1));
        Assert.Contains("背包满了", await GatherAsync(new Field { Objects = { Node(1, 10) }, FreeSlots = 0, Offered = 5106 }, nodes, 1, 5106));
        Assert.Contains("位置数据", await GatherAsync(new Field(), Point(), 1));
    }

    [Fact]
    public async Task WindowIsClosedWhenItDoesNotOfferTheItem()
    {
        var field = new Field { Objects = { Node(1, 10) }, Offered = 7 };
        await GatherAsync(field, Point(new QuestGatheringNode(1, null, [Place(10)])), 1);
        Assert.False(field.Open);
        Assert.True(field.Closed > 0);
    }

    private sealed class FieldGame(Field field) : IQuestGame
    {
        public Task<QuestPlayerState> StateAsync(CancellationToken ct) => Task.FromResult(QuestPlayerState.None);

        public Task<Vector3?> PositionAsync(CancellationToken ct) => Task.FromResult<Vector3?>(field.Player);

        public Task<uint> TerritoryAsync(CancellationToken ct) => Task.FromResult(5u);

        public Task<(uint ClassJob, int Level)> JobAsync(CancellationToken ct) => Task.FromResult((16u, 100));

        public Task<QuestItemStock> ItemStockAsync(uint itemId, CancellationToken ct) => Task.FromResult(new QuestItemStock(field.Bag.GetValueOrDefault(itemId)));

        public Task<IReadOnlyList<QuestObject>> ObjectsAsync(float range, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<QuestObject>>(field.Objects.Where(entry => Vector3.Distance(entry.Position, field.Player) <= range).ToArray());

        public Task<bool> InteractAsync(QuestObject target, CancellationToken ct) => Task.FromResult(field.Interact(target));

        public Task<bool> MountAsync(bool mount, CancellationToken ct) => Task.FromResult(true);

        public Task<int> FreeBagSlotsAsync(CancellationToken ct) => Task.FromResult(field.FreeSlots);

        public Task<QuestProgress> ProgressAsync(QuestElementId quest, CancellationToken ct) => throw new NotSupportedException();

        public Task<QuestWorld> WorldAsync(QuestElementId quest, IReadOnlyCollection<uint> itemIds, IReadOnlyCollection<uint> objectIds, CancellationToken ct) => throw new NotSupportedException();

        public Task<QuestObject?> FindObjectAsync(uint baseId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> SetTargetAsync(QuestObject? target, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> UseItemAsync(uint itemId, QuestObject? target, Vector3? ground, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> UseActionAsync(uint actionId, bool generalAction, QuestObject? target, Vector3? ground, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> HasStatusAsync(uint statusId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> RemoveStatusAsync(uint statusId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> EmoteAsync(uint emoteId, QuestObject? target, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> SayAsync(string message, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> TeleportAsync(uint aetheryteId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> AethernetAsync(uint fromShard, uint toShard, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<uint, Vector3>> AetherytePositionsAsync(uint territory, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsAetheryteAttunedAsync(uint aetheryteId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsAetherCurrentUnlockedAsync(uint aetherCurrentId, CancellationToken ct) => throw new NotSupportedException();

        public Task<uint> MainAetheryteAsync(uint territory, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> SwitchJobAsync(uint classJob, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> EquipItemAsync(uint itemId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> EquipRecommendedAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> SaveGearsetAsync(bool createNew, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> JumpAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> AcceptReviveAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> WhyNotAcceptableAsync(QuestElementId quest, CancellationToken ct) => throw new NotSupportedException();

        public Task<string> QuestNameAsync(QuestElementId quest, CancellationToken ct) => throw new NotSupportedException();
    }
}
