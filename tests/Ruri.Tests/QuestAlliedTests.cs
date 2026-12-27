using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests;
using Ruri.Quests.Allied;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestAlliedTests
{
    private const uint Omicrons = 16;
    private const uint Ixal = 5;

    [Fact]
    public void FactsFitTheLibrary()
    {
        var names = QuestNameTable.Load();
        var library = QuestPathLibrary.Load();
        Assert.All(AlliedSocieties.Mounts.Values, mount => Assert.NotNull(names.Aetheryte(mount.Aetheryte)));
        // Every aether current quest is picked up by some path, and nothing else is in the table.
        var pickedUp = library.AllSteps().Select(static entry => entry.Step.PickUpQuestId).OfType<uint>().ToHashSet();
        var listed = AetherCurrentQuests.ByTerritory.Values.SelectMany(static quests => quests).ToArray();
        Assert.Equal(116, listed.Length);
        Assert.Equal(listed.Length, listed.Distinct().Count());
        Assert.All(listed, quest => Assert.Contains(quest, pickedUp));
    }

    [Theory]
    [InlineData(4607, 16u)]
    [InlineData(4634, 16u)]
    [InlineData(1364, 3u)]
    [InlineData(2171, 6u)]
    [InlineData(4601, null)]
    [InlineData(1500, null)]
    [InlineData(1257, null)]
    public void Batches(int quest, uint? tribe) => Assert.Equal(tribe, AlliedSocieties.BatchOf(QuestElementId.Quest((ushort)quest)));

    [Fact]
    public async Task DailiesAreAcceptedThenDoneThenHandedInTogether()
    {
        var game = new Society(Omicrons) { Offered = [4607, 4608, 4609] };
        var result = await game.RunAsync();

        Assert.True(result.Success, result.Detail);
        Assert.Equal(3, result.HandedIn);
        Assert.Equal(
            [
                "Accept 4607", "Accept 4608", "Accept 4609",
                "LeaveSequence 4607", "LeaveSequence 4608", "LeaveSequence 4609",
                "Complete 4607", "Complete 4608", "Complete 4609",
            ],
            game.Log);
    }

    [Fact]
    public async Task HighestRankFirstWithinTheLimits()
    {
        var game = new Society(Omicrons) { Offered = [4607, 4608, 4609], Ranks = { [4609] = 5 }, Allowance = 2 };
        await game.RunAsync(request => request with { Include = static daily => daily.Quest.Value != 4607 });
        Assert.Equal(["Accept 4609", "Accept 4608"], game.Log.Where(static entry => entry.StartsWith("Accept", StringComparison.Ordinal)));

        game = new Society(Omicrons) { Offered = [4607, 4608], JournalRoom = 1 };
        Assert.Equal(1, (await game.RunAsync()).HandedIn);
        game = new Society(Omicrons) { Offered = [4607, 4608] };
        Assert.Equal(1, (await game.RunAsync(static request => request with { Maximum = 1 })).HandedIn);
    }

    [Fact]
    public async Task DailiesInTheJournalAreDoneWithoutAllowance()
    {
        var game = new Society(Omicrons) { Accepted = [4610, 4611], Allowance = 0, Offered = [4607] };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
        Assert.DoesNotContain("Accept 4607", game.Log);
    }

    [Fact]
    public async Task SequentialSocietiesAreDoneOneByOne()
    {
        var game = new Society(Ixal) { Offered = [1494, 1495] };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
        Assert.Equal(["Accept 1494", "Accept 1495", "Complete 1494", "Complete 1495"], game.Log);
    }

    [Fact]
    public async Task NearStopsOfDifferentDailiesAreDoneInOneTour()
    {
        var game = new Society(Dwarves)
        {
            Accepted = [3902, 3903],
            Paths =
            {
                [3902] = Daily([At(0)], [At(500)]),
                [3903] = Daily([At(520)], [At(10)]),
            },
        };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
        Assert.Equal(
            ["LeaveSequence 3902", "LeaveSequence 3902", "LeaveSequence 3903", "LeaveSequence 3903", "Complete 3902", "Complete 3903"], game.Log);
    }

    [Fact]
    public async Task ItemsOfSeveralDailiesAreMadeInOneOrder()
    {
        // Materials come from the same npc; one delivers on the way, the other makes its items for the hand-in.
        var game = new Society(Dwarves)
        {
            Offered = [3904, 3906],
            Paths =
            {
                [3904] = Daily([At(0)], [], hand: [Make(31151, 4)]),
                [3906] = Daily([At(0)], [Make(31153, 3), At(300)]),
            },
        };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
        Assert.Equal(
            [
                "Accept 3904", "Accept 3906", "LeaveSequence 3904", "LeaveSequence 3904", "LeaveSequence 3906",
                "Craft 3904 31151x4 3906 31153x3", "PrepareHandIn 3904", "LeaveSequence 3906", "Complete 3904", "Complete 3906",
            ],
            game.Log);
    }

    [Fact]
    public async Task ItemsOfOneDailyAreLeftToIt()
    {
        var game = new Society(Dwarves)
        {
            Accepted = [3904, 3906],
            Paths = { [3904] = Daily([At(0)], [At(5)]), [3906] = Daily([Make(31153, 3), At(300)], [At(0)]) },
        };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
        Assert.DoesNotContain(game.Log, static entry => entry.StartsWith("Craft", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenTheSharedCraftFailsEachDailyMakesItsOwn()
    {
        var game = new Society(Dwarves)
        {
            Accepted = [3904, 3906],
            CraftFails = "没有材料",
            Paths = { [3904] = Daily([Make(1, 1), At(0)], [At(5)]), [3906] = Daily([Make(2, 1), At(30)], [Make(3, 1), At(40)]) },
        };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
        Assert.Single(game.Log, static entry => entry.StartsWith("Craft", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GatheringForTheHandInComesBeforeAllHandIns()
    {
        var game = new Society(Omicrons)
        {
            Accepted = [4609, 4612],
            Sequence = { [4609] = 255, [4612] = 255 },
            Paths = { [4609] = Daily([], [], hand: [Gather(38282, 700)]), [4612] = Daily([], [], hand: [Gather(38283, 200)]) },
        };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
        Assert.Equal(["PrepareHandIn 4609", "PrepareHandIn 4612", "Complete 4609", "Complete 4612"], game.Log);
    }

    [Fact]
    public async Task DoneDailiesOfAnEarlierRunAreOnlyHandedIn()
    {
        var game = new Society(Omicrons) { Accepted = [4607, 4608], Sequence = { [4607] = 255, [4608] = 255 }, Allowance = 0 };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
        Assert.Equal(["Complete 4607", "Complete 4608"], game.Log);
    }

    [Fact]
    public async Task CarriedThingsAreBroughtFirst()
    {
        var game = new Society(Dwarves)
        {
            Accepted = [3902, 3903],
            Carrying = true,
            Paths = { [3902] = Daily([At(0)], [At(900)]), [3903] = Daily([At(5)], [At(10)]) },
        };
        await game.RunAsync();
        Assert.Equal(["LeaveSequence 3902", "LeaveSequence 3902"], game.Log.Take(2));
    }

    [Fact]
    public async Task EveryPartIsDoneWithTheClassOfTheDaily()
    {
        var game = new Society(Omicrons) { Offered = [4607, 4608], NoJob = { 4608 } };
        var result = await game.RunAsync();
        Assert.Equal(1, result.HandedIn);
        Assert.Contains("换不了职业", result.Detail);
        Assert.Equal(["Accept 4607", "Complete 4607"], game.Log);
    }

    [Fact]
    public async Task ReadsThatFailInALoadingScreenAreTriedAgain()
    {
        var game = new Society(Omicrons) { Accepted = [4607, 4608], LoadingReads = 3 };
        Assert.Equal(2, (await game.RunAsync()).HandedIn);
    }

    // ---------------- order of a tour ----------------

    private static float Distance(TourPlace from, TourPlace to) => Vector3.Distance(from.Position, to.Position);

    private static TourStop Stop(float x, bool crafts = false) => new([new TourPlace(1, new Vector3(x, 0, 0))], crafts);

    [Fact]
    public void TourKeepsTheOrderOfATaskAndEndsNearTheEnd()
    {
        var start = new TourPlace(1, default);
        // The nearer one lies towards the end, so it waits.
        Assert.Equal([0, 1], AlliedTour.Order(start, [[Stop(-30)], [Stop(20)]], new TourPlace(1, new Vector3(100, 0, 0)), Distance));
        Assert.Equal([0, 0, 1], AlliedTour.Order(start, [[Stop(10), Stop(100)], [Stop(200)]], null, Distance));
        Assert.Empty(AlliedTour.Order(start, [[], []], start, Distance));
        Assert.Equal([0, 1], AlliedTour.Order(null, [[Stop(5)], [Stop(6)]], null, Distance));
    }

    [Fact]
    public void TourSharesOneCraftUnlessThatCostsMoreTravel()
    {
        var start = new TourPlace(1, default);
        // Materials for the second are near: fetched first, then one craft for both.
        Assert.Equal(1, AlliedTour.Order(start, [[Stop(0, true)], [Stop(20), Stop(0, true)]], start, Distance)[0]);
        // They are far off: the first is made and delivered at once.
        Assert.Equal(0, AlliedTour.Order(start, [[Stop(0, true)], [Stop(2000), Stop(2000, true)]], null, Distance)[0]);
    }

    [Fact]
    public void ManyTasksAreOrderedByTheNearest()
    {
        IReadOnlyList<TourStop>[] chains = Enumerable.Range(0, 18).Select(static i => (IReadOnlyList<TourStop>)[Stop(i * 10), Stop(i * 10)]).ToArray();
        Assert.Equal(Enumerable.Range(0, 18).SelectMany(static i => new[] { i, i }), AlliedTour.Order(new TourPlace(1, default), chains, null, Distance));
    }

    [Fact]
    public void TravelIsFlownOrTeleportedWhicheverIsLess()
    {
        var cost = new AlliedTravelCost(new Dictionary<uint, IReadOnlyList<Vector3>> { [1] = [new Vector3(1000, 0, 0)], [2] = [default] });
        TourPlace P(uint territory, float x) => new(territory, new Vector3(x, 0, 0));
        Assert.Equal(100, cost.Between(P(1, 0), P(1, 100)));
        Assert.Equal(190, cost.Between(P(1, 0), P(1, 990)));
        Assert.Equal(230, cost.Between(P(1, 0), P(2, 50)));
        // No aetheryte there: only worse than any known way.
        Assert.True(cost.Between(P(1, 0), P(3, 0)) > 500);
        // Already behind the way in.
        var inside = new TourPlace(3, new Vector3(5, 0, 0));
        var entered = new TourStop([P(1, 900), P(3, 6), P(1, 950)]);
        Assert.Equal([1, 0], AlliedTour.Order(inside, [[Stop(1000)], [entered]], null, cost.Between));
    }

    [Fact]
    public void EveryCraftAndGatherOfTheRealDailiesIsSeen()
    {
        var library = QuestPathLibrary.Load();
        // Dwarf dailies: the items for the hand-in can be made anywhere before it.
        Assert.Equal(1, QuestRunner.WorkBeforeHandIn(library.StepsOf(QuestElementId.Quest(3907), 255)));
        Assert.Equal(0, QuestRunner.WorkBeforeHandIn(library.StepsOf(QuestElementId.Quest(3902), 255)));
        // Omicron dailies: gathered before the way up to the café.
        Assert.Equal(2, QuestRunner.WorkBeforeHandIn(library.StepsOf(QuestElementId.Quest(4612), 255)));
    }

    // ---------------- runs ----------------

    [Fact]
    public async Task OneFailureDoesNotStopTheOthers()
    {
        var game = new Society(Omicrons) { Accepted = [4607, 4608, 4609], Failing = { [4608] = QuestRunOutcome.NeedsPlayer } };
        var result = await game.RunAsync();
        Assert.False(result.Success);
        Assert.Equal(2, result.HandedIn);
        Assert.Contains("4608 不行", result.Detail);
        Assert.DoesNotContain("Complete 4608", game.Log);
    }

    [Fact]
    public async Task TwoFailuresInARowStopTheRun()
    {
        var game = new Society(Omicrons)
        {
            Accepted = [4607, 4608, 4609],
            Failing = { [4607] = QuestRunOutcome.Failed, [4608] = QuestRunOutcome.Failed },
        };
        Assert.Equal(0, (await game.RunAsync()).HandedIn);
        Assert.Equal(["LeaveSequence 4607", "LeaveSequence 4608"], game.Log);
    }

    [Fact]
    public async Task DoneDailiesAreHandedInAllTheSame()
    {
        var game = new Society(Omicrons)
        {
            Accepted = [4607, 4608, 4609, 4610],
            Failing = { [4608] = QuestRunOutcome.Failed, [4609] = QuestRunOutcome.Failed },
        };
        Assert.Equal(1, (await game.RunAsync()).HandedIn);
        Assert.Equal(["LeaveSequence 4607", "LeaveSequence 4608", "LeaveSequence 4609", "Complete 4607"], game.Log);
    }

    [Fact]
    public async Task DailyThatIsNotOfferedAfterAllIsLeftOut()
    {
        var game = new Society(Omicrons) { Offered = [4607, 4608], Failing = { [4607] = QuestRunOutcome.Blocked } };
        Assert.Equal(1, (await game.RunAsync()).HandedIn);
        Assert.Equal(["Accept 4607", "Accept 4608", "Complete 4608"], game.Log);
    }

    [Fact]
    public async Task NothingToDoIsSaid()
    {
        Assert.Contains("没有解锁", (await new Society(Omicrons) { Rank = 0 }.RunAsync()).Detail);
        Assert.Contains("没有能自动做", (await new Society(Omicrons).RunAsync()).Detail);
        Assert.Contains("读不到", (await new Society(Omicrons) { Unreadable = true }.RunAsync()).Detail);
        // No path: neither accepted nor done.
        var game = new Society(Omicrons) { Offered = [4607], Accepted = [4608], WithoutPath = { 4607, 4608 } };
        Assert.Contains("没有能自动做", (await game.RunAsync()).Detail);
        Assert.Empty(game.Log);
    }

    [Fact]
    public async Task CancellationGoesThrough()
    {
        using var source = new CancellationTokenSource();
        var game = new Society(Omicrons) { Offered = [4607, 4608] };
        game.OnRun = source.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => game.RunAsync(ct: source.Token));
        Assert.Single(game.Log);
    }

    private const uint Dwarves = 14;

    private static QuestStep At(float x) => new() { Type = QuestStepType.Interact, Territory = 1, Target = 9, Position = new Vector3(x, 0, 0) };

    private static QuestStep Make(uint item, int count) => new() { Type = QuestStepType.Craft, Territory = 1, ItemId = item, ItemCount = count };

    private static QuestStep Gather(uint item, float x) => new()
    {
        Type = QuestStepType.Gather, Territory = 1, Position = new Vector3(x, 0, 0), ItemsToGather = [new QuestGatherItem { ItemId = item, ItemCount = 3 }],
    };

    /// <summary>A path with two sequences and the hand-in at x = 0.</summary>
    private static IReadOnlyList<QuestSequence> Daily(QuestStep[] first, QuestStep[] second, QuestStep[]? hand = null) =>
    [
        new(1, first, true), new(2, second, true),
        new(255, [.. hand ?? [], new QuestStep { Type = QuestStepType.CompleteQuest, Territory = 1, Target = 9, Position = default(Vector3) }], true),
    ];

    private sealed class Society(uint tribe) : IAlliedDailyGame
    {
        public List<ushort> Offered { get; init; } = [];

        public List<ushort> Accepted { get; init; } = [];

        public Dictionary<ushort, int> Ranks { get; } = [];

        public Dictionary<ushort, QuestRunOutcome> Failing { get; } = [];

        /// <summary>Others have a single sequence before the hand-in.</summary>
        public Dictionary<ushort, IReadOnlyList<QuestSequence>> Paths { get; } = [];

        /// <summary>Others begin with the first.</summary>
        public Dictionary<ushort, byte> Sequence { get; } = [];

        public HashSet<ushort> WithoutPath { get; } = [];

        public HashSet<ushort> NoJob { get; } = [];

        public string? CraftFails { get; init; }

        public bool Carrying { get; init; }

        public int LoadingReads { get; set; }

        public int Rank { get; init; } = 4;

        public int Allowance { get; init; } = 12;

        public int JournalRoom { get; init; } = 10;

        public bool Unreadable { get; init; }

        public Action OnRun { get; set; } = static () => { };

        public List<string> Log { get; } = [];

        private readonly Dictionary<uint, int> _bag = [];

        private Vector3 _position;

        public Task<AlliedDailyState?> ReadAsync(uint society, CancellationToken ct)
        {
            Assert.Equal(tribe, society);
            AlliedDaily Daily(ushort id) => new(QuestElementId.Quest(id), $"日常{id}", 1, Ranks.GetValueOrDefault(id, 1));
            return Task.FromResult(Unreadable
                ? null
                : new AlliedDailyState(tribe, "部族", Rank, Allowance, JournalRoom, Offered.Select(Daily).ToArray(), Accepted.Select(Daily).ToArray()));
        }

        public Task<AlliedDailyResult> RunAsync(Func<AlliedDailyRequest, AlliedDailyRequest>? change = null, CancellationToken ct = default)
        {
            var quests = QuestRunnerTests.DefaultProxy<IQuestGame>.Create((method, args) => method switch
            {
                nameof(IQuestGame.ProgressAsync) => Progress(((QuestElementId)args[0]!).Value),
                nameof(IQuestGame.PositionAsync) => Task.FromResult<Vector3?>(_position),
                nameof(IQuestGame.TerritoryAsync) => Task.FromResult(1u),
                nameof(IQuestGame.HasStatusAsync) => Task.FromResult(Carrying),
                nameof(IQuestGame.ItemStockAsync) => Task.FromResult(new QuestItemStock(_bag.GetValueOrDefault((uint)args[0]!))),
                _ => null,
            });
            var request = new AlliedDailyRequest
            {
                Tribe = tribe,
                UseJob = (daily, _) => Task.FromResult(NoJob.Contains(daily.Quest.Value) ? "换不了职业" : null),
                Craft = Craft,
            };
            var runner = new AlliedDailyRunner(this, quests, Path, One) { Delay = static (_, _) => Task.CompletedTask };
            return runner.RunAsync(change?.Invoke(request) ?? request, static _ => { }, ct);
        }

        private Task<QuestProgress> Progress(ushort quest)
        {
            if (LoadingReads-- > 0)
                throw new InvalidOperationException("loading");
            return Task.FromResult(new QuestProgress(Accepted.Contains(quest), false, SequenceOf(quest), new byte[6], 0));
        }

        private byte SequenceOf(ushort quest) => Sequence.GetValueOrDefault(quest, (byte)1);

        private QuestPath? Path(QuestElementId quest) => WithoutPath.Contains(quest.Value)
            ? null
            : new QuestPath
            {
                Id = quest,
                NameEn = "x",
                Group = "x",
                Sequences = Paths.GetValueOrDefault(quest.Value)
                    ?? [new QuestSequence(1, [At(0)], true), new QuestSequence(255, [At(0) with { Type = QuestStepType.CompleteQuest }], true)],
            };

        private Task<string?> Craft(IReadOnlyList<AlliedCraft> crafts, CancellationToken ct)
        {
            Log.Add("Craft " + string.Join(' ', crafts.Select(static craft => $"{craft.Daily.Quest.Value} {craft.ItemId}x{craft.Count}")));
            foreach (var craft in crafts.Where(_ => CraftFails is null))
                _bag[craft.ItemId] = craft.Count;
            return Task.FromResult(CraftFails);
        }

        private Task<QuestRunResult> One(QuestElementId quest, QuestRunGoal goal, CancellationToken ct)
        {
            Log.Add($"{goal} {quest.Value}");
            OnRun();
            if (Failing.TryGetValue(quest.Value, out var failure))
                return Task.FromResult(new QuestRunResult(quest, failure, $"{quest.Value} 不行"));
            var path = Path(quest)!;
            var sequence = SequenceOf(quest.Value);
            var outcome = QuestRunOutcome.Advanced;
            switch (goal)
            {
                case QuestRunGoal.Accept:
                    Offered.Remove(quest.Value);
                    Accepted.Add(quest.Value);
                    outcome = QuestRunOutcome.Accepted;
                    break;
                case QuestRunGoal.LeaveSequence:
                    Assert.NotEqual(byte.MaxValue, sequence);
                    _position = path.StepsOf(sequence).LastOrDefault(static step => step.Position is not null)?.Position ?? _position;
                    Sequence[quest.Value] = (byte)path.Sequences.First(next => next.Sequence > sequence).Sequence;
                    break;
                case QuestRunGoal.PrepareHandIn:
                    Assert.Equal(byte.MaxValue, sequence);
                    outcome = QuestRunOutcome.ReadyToHandIn;
                    break;
                default:
                    Accepted.Remove(quest.Value);
                    outcome = QuestRunOutcome.Completed;
                    break;
            }

            return Task.FromResult(new QuestRunResult(quest, outcome, string.Empty));
        }
    }
}
