using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Fishing;
using Xunit;

namespace Ruri.Tests;

public sealed class InPlaceFishPlannerTests
{
    private static readonly FishingActionSettings Settings = new();

    private static FishingPlan Build(InPlaceFish fish, uint bait, FishProfile? profile = null, params FishProfile[] others)
        => InPlaceFishPlanner.Build(fish, bait, profile, id => Array.Find(others, other => other.ItemId == id), Settings);

    [Fact]
    public void KeyItem_IsHookedByTheBitesTheQuestNames()
    {
        var plan = Build(new InPlaceFish(2001410, "鱼") { BaitId = 2586, Bites = [FishTug.Strong] }, 2586);

        var rule = Assert.Single(plan.Normal.RulesFor(2586)!);
        Assert.Equal(FishTug.Strong, rule.Tug);
        Assert.False(plan.Normal.HookAnything);
        Assert.False(plan.Collectable);
    }

    [Fact]
    public void NothingKnown_HooksEveryBite()
    {
        var plan = Build(new InPlaceFish(0, "任意"), 29717);

        Assert.True(plan.Normal.HookAnything);
        Assert.Equal(29717u, plan.Normal.BaitId);
        Assert.Empty(plan.Normal.PlannedFish);
    }

    [Fact]
    public void CollectableQuestFish_TurnsTheGloveOnAndKeepsWhatTheQuestTakes()
    {
        var plan = Build(new InPlaceFish(35604, "特级以太虱") { BaitId = 36588, Bites = [FishTug.Weak], MinimumCollectability = 70 }, 36588,
            new FishProfile(35604, "特级以太虱") { Tug = FishTug.Weak, Hookset = FishHookset.Precise, InitialBaitId = 36588 });

        Assert.True(plan.Collectable);
        Assert.True(plan.AnswersCollectablePrompt);
        Assert.Equal(70, plan.MinimumCollectability);
        Assert.True(plan.Normal.WantsPatience);
        Assert.Equal(FishHookset.Precise, Assert.Single(plan.Normal.RulesFor(36588)!).Hookset);
        Assert.False(plan.Normal.MultiHookEligible);
    }

    [Fact]
    public void MoochedFish_FollowsItsChainFromTheBaitAtHand()
    {
        var small = new FishProfile(4874, "小") { Tug = FishTug.Weak };
        var marlin = new FishProfile(4917, "大") { Tug = FishTug.Legendary, InitialBaitId = 2587, MoochChain = [4874] };
        var fish = new InPlaceFish(4917, "大") { BaitId = 2586 };

        Assert.Equal(new uint[] { 2587, 2586, FishingItems.VersatileLure }, InPlaceFishPlanner.Baits(fish, marlin));
        var plan = Build(fish, FishingItems.VersatileLure, marlin, small);

        Assert.True(plan.Normal.ShouldMooch(4874));
        Assert.Equal(FishTug.Weak, Assert.Single(plan.Normal.RulesFor(FishingItems.VersatileLure)!).Tug);
        Assert.False(plan.Collectable);
    }

    [Fact]
    public void Bait_FollowsTheQuestThenTheGuideThenTheLure()
    {
        var fish = new InPlaceFish(4882, "海神刀") { BaitId = 2591 };
        var baits = InPlaceFishPlanner.Baits(fish, new FishProfile(4882, "海神刀") { InitialBaitId = 2628 });
        Assert.Equal(new uint[] { 2591, 2628, FishingItems.VersatileLure }, baits);

        Assert.Equal(2628u, InPlaceFishPlanner.ChooseBait(baits, id => id == 2628 ? 3 : 0).Use);
        Assert.Equal(FishingItems.VersatileLure, InPlaceFishPlanner.ChooseBait(baits, id => id == FishingItems.VersatileLure ? 1 : 0).Use);
        var none = InPlaceFishPlanner.ChooseBait(baits, static _ => 0);
        Assert.Equal(0u, none.Use);
        Assert.Equal(baits, none.Buy);
    }

    [Fact]
    public void Facings_GoAllAroundNearestFirst()
    {
        var all = FishingFacings.Around(1f).ToArray();

        Assert.Equal(8, all.Length);
        Assert.Equal(1f, all[0], 3);
        Assert.Equal(1f + (MathF.PI / 4), all[1], 3);
        Assert.Equal(1f - (MathF.PI / 4), all[2], 3);
        Assert.Equal(8, all.Select(static a => MathF.Round(a, 2)).Distinct().Count());
        Assert.All(all, static a => Assert.InRange(a, -MathF.PI - 0.01f, MathF.PI + 0.01f));
    }

    [Theory]
    [InlineData("确定要将下列道具收为收藏品吗？\n收藏价值：583\n\n收藏品无法交易,也无法在市场上出售。每次只会采集到1个。", 583)]
    [InlineData("确定要将下列道具收为收藏品吗？收藏价值 : 1,204", 1204)]
    [InlineData("确定要将下列道具收为收藏品吗？", null)]
    [InlineData("确定要将下列道具制作成收藏品吗？收藏价值：300", null)]
    [InlineData("确定要舍弃收藏价值为300的鱼吗？", null)]
    [InlineData(null, null)]
    public void CollectablePrompt_ReadsOnlyTheCatchQuestion(string? text, int? expected)
        => Assert.Equal(expected, CollectablePrompt.Parse(text));
}

public sealed class CollectablePromptAutomatonTests
{
    private sealed class PromptGame : IFishingGame
    {
        private readonly FakeGame _inner = new() { State = LineState.Ready };

        public int? Prompt { get; set; }
        public List<bool> Answers { get; } = [];
        public bool Stuck { get; init; }
        public List<uint> Actions => _inner.Actions;
        public LineState State { set => _inner.State = value; }

        public bool TryRead(out FishingSnapshot snapshot) => _inner.TryRead(out snapshot);
        public bool UseAction(uint actionId) => Prompt is null && _inner.UseAction(actionId);
        public bool UseItem(uint itemId) => _inner.UseItem(itemId);
        public bool ChangeBait(uint baitId) => _inner.ChangeBait(baitId);
        public bool IsActionReady(uint actionId) => Prompt is null && _inner.IsActionReady(actionId);
        public bool IsItemReady(uint itemId) => true;
        public int ItemCount(uint itemId) => 10;
        public int? ReadCollectablePrompt() => Prompt;

        public bool AnswerCollectablePrompt(bool keep)
        {
            Answers.Add(keep);
            if (!Stuck)
                Prompt = null;
            return true;
        }
    }

    private static FishingPlan Plan(int minimum, bool answers = true)
        => new(1, "鱼", new FishingPhase(100, [], [], false, true), null, collectable: true, new FishingActionSettings())
        {
            AnswersCollectablePrompt = answers,
            MinimumCollectability = minimum,
        };

    private static void Run(FishingAutomaton automaton, long from, long to)
    {
        for (var now = from; now <= to; now += 50)
            automaton.Tick(now);
    }

    [Theory]
    [InlineData(500, true, 0)]
    [InlineData(499, false, 1)]
    public void Question_IsAnsweredByTheMinimum(int value, bool keep, int declined)
    {
        var game = new PromptGame { Prompt = value };
        var automaton = new FishingAutomaton(game, new Random(1));
        automaton.Start(Plan(500), 0);

        Run(automaton, 0, 1000);

        Assert.Equal([keep], game.Answers);
        Assert.Equal(declined, automaton.Declined);
        Assert.Null(automaton.Fault);
    }

    [Fact]
    public void Question_IsLeftAloneWhenSomebodyElseAnswers()
    {
        var game = new PromptGame { Prompt = 100 };
        var automaton = new FishingAutomaton(game, new Random(1));
        automaton.Start(Plan(0, answers: false), 0);

        Run(automaton, 0, 2000);

        Assert.Empty(game.Answers);
    }

    [Fact]
    public void Question_ThatStaysOpenEndsTheRun()
    {
        var game = new PromptGame { Prompt = 100, Stuck = true };
        var automaton = new FishingAutomaton(game, new Random(1));
        automaton.Start(Plan(0), 0);

        Run(automaton, 0, 30_000);

        Assert.False(automaton.IsRunning);
        Assert.Contains("收藏品确认窗口", automaton.Fault);
        Assert.Equal(6, game.Answers.Count);
    }

    [Fact]
    public void Question_IsAnsweredWhileStoppingToo()
    {
        var game = new PromptGame { Prompt = 800 };
        var automaton = new FishingAutomaton(game, new Random(1));
        automaton.Start(Plan(500), 0);
        automaton.RequestStop(0);

        Run(automaton, 0, 600);
        Assert.Equal([true], game.Answers);
        game.State = LineState.Off;
        Run(automaton, 650, 2000);

        Assert.False(automaton.IsRunning);
        Assert.Null(automaton.Fault);
    }
}

public sealed class FishingInPlaceTests
{
    private static readonly InPlaceFish Fish = new(2001410, "鱼") { BaitId = 2586, Bites = [FishTug.Strong] };

    private static FishingAutomationService Service(Provider provider, Bag bag, IExternalPurchaseService? purchase = null, FishLocationSnapshot? guide = null)
        => new(new Guide(guide), new Navigator(), provider, bag, purchase, null, new Quiet(), new Switcher())
        {
            SpotAlertSettleDelay = TimeSpan.Zero,
        };

    [Fact]
    public async Task FishesWithTheBaitInTheBagUntilThereIsEnough()
    {
        var provider = new Provider();
        var bag = new Bag { [2586] = 20 };
        var caught = 0;
        using var service = Service(provider, bag);

        var run = service.FishInPlaceAsync(new InPlaceFishingRequest(Fish, 2) { IsEnough = _ => Task.FromResult(Volatile.Read(ref caught) >= 2) });
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref caught, 2);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2586u, provider.Plan!.Normal.BaitId);
        Assert.Equal(1, provider.Stops);
    }

    [Fact]
    public async Task ItemZero_FishesUntilCancelled()
    {
        var provider = new Provider();
        using var service = Service(provider, new Bag { [FishingItems.VersatileLure] = 1 });
        using var stop = new CancellationTokenSource();

        var run = service.FishInPlaceAsync(new InPlaceFishingRequest(new InPlaceFish(0, "任意"), 1), stop.Token);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(provider.Plan!.Normal.HookAnything);
        await stop.CancelAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ExternalRunDisposition.Cancelled, result.Disposition);
        Assert.Equal(1, provider.Stops);
    }

    [Fact]
    public async Task WithoutBait_BuysTheQuestsBaitAndComesBack()
    {
        var provider = new Provider();
        var bag = new Bag();
        var shop = new Shop(bag);
        var back = 0;
        using var service = Service(provider, bag, shop);

        var run = service.FishInPlaceAsync(new InPlaceFishingRequest(Fish, 2)
        {
            IsEnough = _ => Task.FromResult(true),
            GoBack = _ =>
            {
                back++;
                return Task.FromResult<string?>(null);
            },
        });
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal([(2586u, 20)], shop.Bought);
        Assert.Equal(1, back);
    }

    [Fact]
    public async Task WithoutBaitOrShop_SaysSoAndDoesNotFish()
    {
        var provider = new Provider();
        using var service = Service(provider, new Bag());

        var result = await service.FishInPlaceAsync(new InPlaceFishingRequest(Fish, 2));

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("鱼饵", result.Detail);
        Assert.Null(provider.Plan);
    }

    [Fact]
    public async Task NoWater_IsReported()
    {
        var provider = new Provider { Water = "这里抛不了竿" };
        using var service = Service(provider, new Bag { [2586] = 1 });

        var result = await service.FishInPlaceAsync(new InPlaceFishingRequest(Fish, 2));

        Assert.Contains("抛不了竿", result.Detail);
        Assert.Null(provider.Plan);
    }

    [Fact]
    public async Task SpotAlert_MovesAndGoesOn()
    {
        var provider = new Provider { Faults = new Queue<string>(["无法抛竿：鱼群警惕，换个位置"]) };
        var enough = false;
        using var service = Service(provider, new Bag { [2586] = 20 });

        var run = service.FishInPlaceAsync(new InPlaceFishingRequest(Fish, 1) { IsEnough = _ => Task.FromResult(Volatile.Read(ref enough)) });
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref enough, true);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2, provider.Runs);
    }

    [Fact]
    public async Task FullBag_IsNotFishedInto()
    {
        var provider = new Provider();
        using var service = Service(provider, new Bag { [2586] = 1, Free = 0 });

        var result = await service.FishInPlaceAsync(new InPlaceFishingRequest(Fish, 1));

        Assert.Contains("背包满了", result.Detail);
        Assert.Null(provider.Plan);
    }

    [Fact]
    public void Spots_AreTheOnesAroundThePlayer()
    {
        FishSpotSnapshot Spot(uint id, uint territory, float x, FishingPositionKind kind) => new(id, $"{id}", territory, 0, 0, 0, 5, 0, "",
            [new FishingWorldPosition(x, 0, 0, 1, "t") { Kind = kind }, new FishingWorldPosition(x + 30, 0, 0, 1, "t") { Kind = kind }], null);
        var fish = new FishLocationSnapshot(1, "鱼", 0, "", null,
            [Spot(1, 10, 100, FishingPositionKind.Stand), Spot(2, 10, 20, FishingPositionKind.Stand), Spot(3, 11, 0, FishingPositionKind.Stand)]);

        var spot = InPlaceSpots.At(fish, 10, Vector3.Zero);
        Assert.Equal(2u, spot!.SpotId);
        Assert.Equal([20f, 50f], InPlaceSpots.Stands(spot, Vector3.Zero).Select(static at => at.X).ToArray());
        Assert.Equal([50f], InPlaceSpots.Stands(spot, Vector3.Zero, 25f).Select(static at => at.X).ToArray());
        Assert.Null(InPlaceSpots.At(fish, 12, Vector3.Zero));
        Assert.Null(InPlaceSpots.At(null, 10, Vector3.Zero));
    }

    [Fact]
    public void Window_IsWaitedForOnlyWhenItIsNear()
    {
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var limit = TimeSpan.FromMinutes(30);

        Assert.Null(InPlaceSpots.WindowProblem(null, now, limit, out var wait));
        Assert.Equal(TimeSpan.Zero, wait);
        Assert.Null(InPlaceSpots.WindowProblem(new FishingWindowSnapshot(now.AddMinutes(-5), now.AddMinutes(5), true), now, limit, out wait));
        Assert.Equal(TimeSpan.Zero, wait);
        Assert.Null(InPlaceSpots.WindowProblem(new FishingWindowSnapshot(now.AddMinutes(10), now.AddMinutes(30), false), now, limit, out wait));
        Assert.Equal(TimeSpan.FromMinutes(10), wait);
        Assert.Contains("现在钓不到", InPlaceSpots.WindowProblem(new FishingWindowSnapshot(now.AddHours(2), now.AddHours(3), false), now, limit, out _));
        Assert.Contains("近期没有", InPlaceSpots.WindowProblem(new FishingWindowSnapshot(null, null, false), now, limit, out _));
    }

    private sealed class Provider : IExternalFishingService, IFishingPositionService, IInPlaceFishingService
    {
        private TaskCompletionSource? _stopped;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FishingPlan? Plan { get; private set; }
        public int Runs { get; private set; }
        public int Stops { get; private set; }
        public string? Water { get; init; }
        public Queue<string> Faults { get; init; } = new();

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetStatus());
        public IntegrationStatus GetStatus() => IntegrationStatus.Available("fisher", false);
        public Task<ExternalRunResult> ExecuteFishingAsync(uint itemId, int quantity, FishingExecutionOptions options, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
        {
            Stops++;
            _stopped?.TrySetResult();
            return Task.FromResult(ExternalRunResult.Cancelled());
        }

        public Task<FishProfile?> GetProfileAsync(uint itemId, CancellationToken cancellationToken = default) => Task.FromResult<FishProfile?>(null);
        public Task<string?> FaceWaterAsync(CancellationToken cancellationToken = default) => Task.FromResult(Water);

        public async Task<ExternalRunResult> FishPlanAsync(
            Func<FishingActionSettings, Func<uint, FishProfile?>, FishingPlan> plan, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Runs++;
            Plan = plan(new FishingActionSettings(), static _ => null);
            if (Faults.TryDequeue(out var fault))
                return ExternalRunResult.Indeterminate($"钓鱼停止：{fault}");
            _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Started.TrySetResult();
            await _stopped.Task.WaitAsync(cancellationToken);
            return ExternalRunResult.Completed("停了");
        }

        public Task<Vector3?> ResolveStandPointAsync(Vector3 marker, float radius, CancellationToken cancellationToken = default) => Task.FromResult<Vector3?>(marker);
        public Task<Vector3?> GetPlayerPositionAsync(CancellationToken cancellationToken = default) => Task.FromResult<Vector3?>(Vector3.Zero);
        public Task<string?> PrepareToFishAsync(uint itemId, float? rotation, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task RememberStandPointAsync(uint spotId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyList<uint> PlanBaits(uint itemId) => [];
        public Task<bool> MoveToAsync(Vector3 target, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void Dispose() { }
    }

    private sealed class Bag : Dictionary<uint, int>, IInventoryProvider
    {
        public int Free { get; init; } = 50;

        public InventorySnapshot GetSnapshot() => new() { Items = this.ToDictionary(static p => p.Key, static p => (p.Value, 0)), EmptySlots = Free };
    }

    private sealed class Shop(Bag bag) : IExternalPurchaseService
    {
        public List<(uint Item, int Count)> Bought { get; } = [];

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetStatus());
        public IntegrationStatus GetStatus() => IntegrationStatus.Available("shop", false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId, int quantity, MaterialSourceType source, bool isHq, int maxUnitPrice, CancellationToken cancellationToken = default)
        {
            Bought.Add((itemId, quantity));
            bag[itemId] = bag.GetValueOrDefault(itemId) + quantity;
            return Task.FromResult(ExternalRunResult.Completed());
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default) => Task.FromResult(ExternalRunResult.Cancelled());
        public void Dispose() { }
    }

    private sealed class Guide(FishLocationSnapshot? fish) : IFishingDataProvider
    {
        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetStatus());
        public IntegrationStatus GetStatus() => IntegrationStatus.Available("data", false);
        public Task<FishLocationResult> GetFishLocationAsync(FishLocationQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(fish is null ? FishLocationResult.Unavailable("没有") : FishLocationResult.Available(fish));
        public void Dispose() { }
    }

    private sealed class Navigator : INavigator
    {
        public bool IsNavigating => false;
        public Task<bool> TravelTo(Vector3 position, bool skipLanding = false, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> TravelToArea(string areaName, Vector3 position, bool skipLanding = false, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> TravelViaAetheryte(
            uint aetheryteId, string aetheryteName, uint territoryId, Vector3 position, bool skipLanding = false, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
        public void Stop() { }
    }

    private sealed class Switcher : IClassJobSwitcher
    {
        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken cancellationToken = default) => Task.FromResult(classJobId == 18);
    }

    private sealed class Quiet : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }
}
