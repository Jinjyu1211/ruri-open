using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Ruri.Core.Island;
using Xunit;

namespace Ruri.Tests;

public sealed class IslandDemandTests
{
    [Theory]
    [InlineData(-9, 160)]
    [InlineData(-8, 130)]
    [InlineData(-1, 130)]
    [InlineData(0, 100)]
    [InlineData(7, 100)]
    [InlineData(8, 80)]
    [InlineData(15, 80)]
    [InlineData(16, 60)]
    [InlineData(200, 60)]
    public void SupplyRatioFollowsTheSheet(int supply, int ratio)
    {
        Assert.Equal(ratio, IslandRates.Default.SupplyRatio(supply));
        Assert.Equal(ratio, new[] { 160, 130, 100, 80, 60 }[(int)IslandDemand.Level(supply)]);
    }

    [Theory]
    [InlineData(IslandDemandCycle.Day2Strong, 1, -15)]
    [InlineData(IslandDemandCycle.Day2Weak, 1, -8)]
    [InlineData(IslandDemandCycle.Day5Strong, 4, -15)]
    [InlineData(IslandDemandCycle.Day6Weak, 5, -8)]
    [InlineData(IslandDemandCycle.Day6Strong, 5, -15)]
    [InlineData(IslandDemandCycle.Day7Weak, 6, -8)]
    [InlineData(IslandDemandCycle.Day7Strong, 6, -15)]
    public void EveryCyclePeaksOnItsDay(IslandDemandCycle cycle, int day, int supply)
    {
        Assert.Equal(supply, IslandDemand.SupplyAt(cycle, day));
        Assert.Equal(day, Enumerable.Range(0, 7).MinBy(d => IslandDemand.SupplyAt(cycle, d)));
    }

    [Fact]
    public void FourBoardsTellAllCyclesApart()
    {
        foreach (var cycle in IslandDemand.Cycles)
        {
            var seen = Enumerable.Range(0, 5).Select(d => Seen(cycle, d)).ToArray();
            Assert.Equal([cycle], IslandDemand.Candidates(seen));
        }
    }

    [Fact]
    public void TheFirstTwoBoardsSplitTheEarlyPeaksOnly()
    {
        Assert.Equal(
            [IslandDemandCycle.Day2Strong],
            IslandDemand.Candidates([Seen(IslandDemandCycle.Day2Strong, 0), Seen(IslandDemandCycle.Day2Strong, 1)]));
        Assert.Equal(
            [IslandDemandCycle.Day6Weak, IslandDemandCycle.Day6Strong, IslandDemandCycle.Day7Weak, IslandDemandCycle.Day7Strong],
            IslandDemand.Candidates([Seen(IslandDemandCycle.Day7Weak, 0), Seen(IslandDemandCycle.Day7Weak, 1)]));
        Assert.Equal(
            [IslandDemandCycle.Day4Weak, IslandDemandCycle.Day4Strong, IslandDemandCycle.Day5Weak, IslandDemandCycle.Day5Strong],
            IslandDemand.Candidates([Seen(IslandDemandCycle.Day4Weak, 0), Seen(IslandDemandCycle.Day4Weak, 1)]));
    }

    [Fact]
    public void TheShiftOfDayOneIsLastSeasonsAndIsIgnored()
        => Assert.True(IslandDemand.Matches(
            IslandDemandCycle.Day3Strong,
            new IslandDemandObservation(0, IslandSupply.Sufficient, IslandDemandShift.Plummeting)));

    [Fact]
    public void KnownExportsMoveTheLevelUnknownOnesOnlyUp()
    {
        // Day 4 weak, 9 exported before day 3: -4 + 9 = 5 is 充足 while the shift still says 增加.
        var seen = new IslandDemandObservation(2, IslandSupply.Sufficient, IslandDemandShift.Increasing, 9);
        Assert.True(IslandDemand.Matches(IslandDemandCycle.Day4Weak, seen));
        Assert.False(IslandDemand.Matches(IslandDemandCycle.Day4Weak, seen with { Crafted = 0 }));
        Assert.True(IslandDemand.Matches(IslandDemandCycle.Day4Weak, seen with { Crafted = null }));
        Assert.False(IslandDemand.Matches(
            IslandDemandCycle.Day4Weak, new IslandDemandObservation(2, IslandSupply.Nonexistent, IslandDemandShift.Increasing, null)));
    }

    [Fact]
    public void AnUncertainProductLeansToCyclesThatAreStillFree()
    {
        // 24 products: two per cycle. Both 4-weak are known, so an open one is more likely 4-strong.
        var seen = new Dictionary<int, IReadOnlyList<IslandDemandObservation>>();
        for (var i = 0; i < 24; i++)
        {
            var cycle = (IslandDemandCycle)(i % 12);
            seen[i] = Enumerable.Range(0, i < 12 || cycle == IslandDemandCycle.Day4Weak ? 5 : 2).Select(d => Seen(cycle, d)).ToArray();
        }

        var tracks = IslandDemand.Tracks(seen);
        Assert.Single(tracks[4]);
        var open = tracks[12 + (int)IslandDemandCycle.Day4Strong];
        Assert.Equal(4, open.Count);
        Assert.Equal(1, open.Sum(static t => t.Weight), 6);
        Assert.True(open.First(t => t.Cycle == IslandDemandCycle.Day4Strong).Weight
            > open.First(t => t.Cycle == IslandDemandCycle.Day4Weak).Weight);
    }

    [Fact]
    public void AProductThatFitsNothingKeepsTheWorstEndOfItsLevel()
    {
        var tracks = IslandDemand.Tracks(new Dictionary<int, IReadOnlyList<IslandDemandObservation>>
        {
            [1] = [new IslandDemandObservation(1, IslandSupply.Overflowing, IslandDemandShift.Skyrocketing, 0)],
            [2] = [new IslandDemandObservation(1, IslandSupply.Nonexistent, IslandDemandShift.Decreasing, 0)],
        });
        Assert.Null(tracks[1][0].Cycle);
        Assert.All(tracks[1][0].Supply, static s => Assert.Equal(16, s));
        Assert.All(tracks[2][0].Supply, static s => Assert.Equal(-9, s));
    }

    [Fact]
    public void TheLogKeepsOneSeasonAndSurvivesText()
    {
        var log = new IslandDemandLog();
        log.Add(10, 0, new Dictionary<int, (IslandSupply, IslandDemandShift)> { [1] = (IslandSupply.Insufficient, IslandDemandShift.None) });
        log.Add(10, 1, new Dictionary<int, (IslandSupply, IslandDemandShift)> { [1] = (IslandSupply.Nonexistent, IslandDemandShift.Skyrocketing) });
        log.Add(10, 1, new Dictionary<int, (IslandSupply, IslandDemandShift)> { [1] = (IslandSupply.Surplus, IslandDemandShift.None) });
        log.Add(9, 3, new Dictionary<int, (IslandSupply, IslandDemandShift)> { [1] = (IslandSupply.Surplus, IslandDemandShift.None) });
        var read = IslandDemandLog.Parse(log.Serialize() + "\nbroken line\n1 9 9 9").Read(10, static (_, d) => d == 0 ? 0 : 3);
        Assert.Equal(2, read[1].Count);
        Assert.Equal(IslandSupply.Nonexistent, read[1][1].Supply);
        Assert.Equal(0, read[1][0].Crafted);
        Assert.Equal(3, read[1][1].Crafted);
        Assert.Empty(log.Read(11));
        log.Add(11, 0, new Dictionary<int, (IslandSupply, IslandDemandShift)> { [2] = (IslandSupply.Sufficient, IslandDemandShift.None) });
        Assert.Equal([2], log.Read(11).Keys);
        Assert.Empty(IslandDemandLog.Parse(null).Read(0));
    }

    [Theory]
    [InlineData("2026-11-24T07:59:59Z", 6)]
    [InlineData("2026-11-24T08:00:00Z", 0)]
    [InlineData("2026-11-27T12:00:00Z", 3)]
    public void SeasonsStartTuesdayEightUtc(string time, int day)
    {
        var at = DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(day, IslandDemandLog.DayOf(at));
        Assert.Equal(IslandDemandLog.SeasonOf(at) + 1, IslandDemandLog.SeasonOf(at.AddDays(7)));
    }

    private static IslandDemandObservation Seen(IslandDemandCycle cycle, int day)
        => new(day, IslandDemand.Level(IslandDemand.SupplyAt(cycle, day)), IslandDemand.Shift(IslandDemand.Step(cycle, day)));
}

public sealed class IslandWorkshopTests
{
    private static readonly IslandProduct A = new(1, 1, "A", [1], [new(0, 2)], 1, 4, 100);
    private static readonly IslandProduct B = new(2, 2, "B", [1, 2], [new(1, 1)], 1, 4, 100);
    private static readonly IslandProduct C = new(3, 3, "C", [2], [], 1, 8, 200);
    private static readonly IslandProduct D = new(4, 4, "D", [3], [], 1, 6, 130);

    [Fact]
    public void ChainsNeedASharedThemeAndAnotherProduct()
    {
        Assert.True(A.ChainsInto(B));
        Assert.True(B.ChainsInto(C));
        Assert.False(A.ChainsInto(C));
        Assert.False(A.ChainsInto(A));
    }

    [Fact]
    public void AnEfficientCraftMakesTwoAndItsGrooveCountsAtOnce()
    {
        var plan = WorkshopSimulator.Run(Simple([A, B], days: [0], groove: 10), [[[1, 2, 1]]]);
        // 100 → 110 at groove 10, then 111 × 2 (groove 11), then A again: 112 × 2.
        Assert.Equal(110 + 222 + 224, plan.Cowries);
        Assert.Equal(12, plan.Days[0].GrooveAfter);
        Assert.Equal(3, plan.Produced[1]);
        Assert.Equal(4, plan.MaterialUse[0]);
    }

    [Fact]
    public void WhatFinishesTogetherSharesPriceAndSupplyMovesAfter()
    {
        // Supply starts at -1 (130%); four workshops sell A together, then the next A sees +4.
        var problem = Simple([A, D], days: [0], workshops: 4, start: -1);
        var same = WorkshopSimulator.Run(problem, [[[1], [1], [1], [1]]]);
        Assert.Equal(4 * 130, same.Cowries);
        var again = WorkshopSimulator.Run(problem, [[[1, 1], [1], [1], [1]]]);
        Assert.Equal((4 * 130) + 100, again.Cowries);
    }

    [Fact]
    public void PricesFloorTwice()
    {
        var odd = new IslandProduct(9, 9, "odd", [1], [], 1, 4, 27);
        var problem = Simple([odd], days: [0], groove: 7) with { WorkshopRatios = [130] };
        // floor(27 × 1.3 × 1.07 = 37.557) = 37; popularity 100 and 130% supply is floor(48.1) = 48.
        problem = problem with { Products = [problem.Products[0] with { Tracks = [Flat(-1)] }] };
        Assert.Equal(48, WorkshopSimulator.Run(problem, [[[9]]]).Cowries);
    }

    [Fact]
    public void GrooveStopsAtItsCap()
    {
        var plan = WorkshopSimulator.Run(Simple([A, B], days: [0], groove: 9, cap: 10), [[[1, 2, 1, 2]]]);
        Assert.Equal(10, plan.Days[0].GrooveAfter);
        Assert.Equal(109 + 220 + 220 + 220, plan.Cowries);
    }

    [Fact]
    public void SupplyCarriesOverToLaterDays()
    {
        var problem = Simple([A, D], days: [0, 2], workshops: 4, start: 5);
        var plan = WorkshopSimulator.Run(problem, [[[1], [1], [1], [1]], [[1], [], [], []]]);
        Assert.Equal((4 * 100) + 80, plan.Cowries);
    }

    [Fact]
    public void RejectsImpossibleInput()
    {
        Assert.Throws<ArgumentException>(() => WorkshopSolver.Solve(Simple([A], days: [2, 1])));
        Assert.Throws<ArgumentException>(() => WorkshopSolver.Solve(Simple([A], days: [0]) with { WorkshopRatios = [0] }));
        Assert.Throws<ArgumentException>(() => WorkshopSimulator.Run(Simple([C], days: [0]), [[[3, 3, 3, 3]]]));
    }

    [Fact]
    public void NothingToDoGivesAnEmptyPlan()
    {
        Assert.Empty(WorkshopSolver.Solve(Simple([], days: [0])).Days);
        Assert.Empty(WorkshopSolver.Solve(Simple([A], days: [])).Days);
        Assert.Empty(WorkshopSolver.Solve(Simple([A], days: [0]) with { WorkshopRatios = [] }).Days);
        Assert.Empty(WorkshopSolver.Solve(Simple([A], days: [0]) with
        {
            Products = [new WorkshopProduct(A, 0, [Flat(0)])],
        }).Days);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void ADayIsAsGoodAsTryingEverything(int seed)
    {
        var problem = Small(seed, days: [(seed % 5) + 1], workshops: 2, hours: 12, products: 9);
        Assert.Equal(BruteForce(problem), WorkshopSolver.Solve(problem).Net, 3);
    }

    [Theory]
    [InlineData(41)]
    [InlineData(42)]
    [InlineData(43)]
    [InlineData(44)]
    [InlineData(45)]
    [InlineData(46)]
    [InlineData(47)]
    [InlineData(48)]
    [InlineData(49)]
    [InlineData(50)]
    [InlineData(51)]
    [InlineData(52)]
    [InlineData(53)]
    [InlineData(54)]
    [InlineData(55)]
    [InlineData(56)]
    public void FourWorkshopsAreAsGoodAsTryingEverything(int seed)
    {
        var problem = Small(seed, days: [(seed % 5) + 1], workshops: 4, hours: 12, products: 4);
        Assert.Equal(BruteForce(problem), WorkshopSolver.Solve(problem).Net, 3);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public void AFullDayOfOneWorkshopIsAsGoodAsTryingEverything(int seed)
    {
        var problem = Small(seed, days: [seed % 5], workshops: 1, hours: 24, products: 7);
        Assert.Equal(BruteForce(problem), WorkshopSolver.Solve(problem).Net, 3);
    }

    [Theory]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    public void TwoDaysAreAsGoodAsTryingEverything(int seed)
    {
        var problem = Small(seed, days: [1, 3], workshops: 2, hours: 10, products: 5);
        Assert.Equal(BruteForce(problem), WorkshopSolver.Solve(problem).Net, 3);
    }

    [Theory]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(34)]
    public void ScarceMaterialsAreNeverExceededAndStillUsedBest(int seed)
    {
        var problem = Small(seed, days: [2], workshops: 2, hours: 12, products: 8);
        var random = new Random(seed);
        var stock = problem.Products.SelectMany(static p => p.Product.Materials).Select(static m => m.PouchId).Distinct()
            .ToDictionary(static id => id, _ => random.Next(2, 9));
        problem = problem with { Stock = stock };
        var plan = WorkshopSolver.Solve(problem);
        Assert.All(plan.MaterialUse, use => Assert.True(use.Value <= stock[use.Key]));
        Assert.Equal(BruteForce(problem), plan.Net, 3);
    }

    [Fact]
    public void MaterialsWorthMoreThanTheProductAreLeftAlone()
    {
        var problem = Simple([A, D], days: [0]) with { MaterialValue = new Dictionary<int, double> { [0] = 1000 } };
        var plan = WorkshopSolver.Solve(problem);
        Assert.DoesNotContain(1, plan.Produced.Keys);
        Assert.Contains(4, plan.Produced.Keys);
    }

    [Fact]
    public void AFavorIsFilledOnceAndNotMore()
    {
        var problem = Simple([A, B, D], days: [0, 1], workshops: 1);
        problem = problem with
        {
            Products = problem.Products.Select(p => p.Product.Id == 4 ? p with { Favor = new WorkshopFavor(2, 5000) } : p).ToArray(),
        };
        var plan = WorkshopSolver.Solve(problem);
        Assert.Equal(2, plan.Produced[4]);
        Assert.Equal(10000, plan.FavorValue);
    }

    [Fact]
    public void ARankedWorkshopMixIsPricedPerWorkshop()
    {
        var problem = Simple([A, B], days: [0], workshops: 1) with { WorkshopRatios = [140, 100] };
        var plan = WorkshopSimulator.Run(problem, [[[1], [1]]]);
        Assert.Equal(240, plan.Cowries);
        Assert.True(WorkshopSolver.Solve(problem).Net >= plan.Net);
    }

    [Fact]
    public void ThePlanIsWhatTheSimulatorSays()
    {
        var problem = IslandFixtures.Problem(3, days: [1, 3, 4]);
        var plan = WorkshopSolver.Solve(problem);
        var again = WorkshopSimulator.Run(problem, plan.Days.Select(static d => d.Workshops).ToArray());
        Assert.Equal(plan.Net, again.Net, 6);
        Assert.All(plan.Days, d => Assert.All(d.Workshops, w =>
            Assert.True(w.Sum(id => IslandFixtures.Products.First(p => p.Id == id).Hours) <= 24)));
    }

    [Fact]
    public void RankKeepsLockedProductsOut()
    {
        var plan = WorkshopSolver.Solve(IslandFixtures.Problem(1, rank: 5, workshops: 2, days: [2, 3], cap: 10));
        Assert.All(plan.Produced.Keys, id => Assert.True(IslandFixtures.Products.First(p => p.Id == id).RankRequired <= 5));
        Assert.NotEmpty(plan.Produced);
    }

    [Fact]
    public void PlanningTheWeekTogetherBeatsDayByDay()
    {
        var problem = IslandFixtures.Problem(2);
        var week = WorkshopSolver.Solve(problem);
        var crafted = new Dictionary<int, int>();
        var groove = 0;
        double greedy = 0;
        foreach (var day in problem.Days)
        {
            var one = WorkshopSolver.Solve(problem with
            {
                Days = [day],
                Groove = groove,
                Products = problem.Products.Select(p => p with { Crafted = crafted.GetValueOrDefault(p.Product.Id) }).ToArray(),
            });
            greedy += one.Net;
            groove = one.Days[0].GrooveAfter;
            foreach (var (id, count) in one.Produced)
                crafted[id] = crafted.GetValueOrDefault(id) + count;
        }

        Assert.True(week.Net >= greedy, $"{week.Net} < {greedy}");
    }

    [Fact]
    public void ChoosingRestDaysPicksTheBestPair()
    {
        // Demand peaks on days 3 and 4 only, so one of the two weak days rests.
        var hot = new IslandSupplyTrack(null, [10, 10, -12, -12, 10, 10, 10], 1);
        var problem = Simple([A, B, C, D], days: [1, 2, 3], workshops: 2);
        problem = problem with { Products = problem.Products.Select(p => p with { Tracks = [hot] }).ToArray() };
        var (plan, rest) = WorkshopSolver.SolveWithRest(problem, 1);
        Assert.Equal([1], rest);
        Assert.Equal([2, 3], plan.Days.Select(static d => d.Day));
        Assert.Empty(WorkshopSolver.SolveWithRest(problem, 0).RestDays);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    [InlineData(3, 4)]
    [InlineData(4, 5)]
    [InlineData(5, 2)]
    public void ADayIsFast(int seed, int day)
    {
        WorkshopSolver.Solve(IslandFixtures.Problem(9, rank: 8, days: [1]));
        var watch = Stopwatch.StartNew();
        Assert.NotEmpty(WorkshopSolver.Solve(IslandFixtures.Problem(seed, days: [day], groove: 20)).Produced);
        // Measured 20-40 ms in Release; the margin is for a busy test machine and a debug build.
        Assert.True(watch.ElapsedMilliseconds < 2000, $"{watch.ElapsedMilliseconds} ms");
    }

    [Theory]
    [InlineData(1, 41400)]
    [InlineData(2, 41900)]
    [InlineData(3, 38250)]
    [InlineData(4, 39400)]
    [InlineData(5, 41100)]
    public void AWeekStaysGood(int seed, int atLeast)
    {
        var watch = Stopwatch.StartNew();
        var plan = WorkshopSolver.Solve(IslandFixtures.Problem(seed));
        Assert.True(plan.Net >= atLeast, $"{plan.Net}");
        Assert.True(watch.ElapsedMilliseconds < 15000, $"{watch.ElapsedMilliseconds} ms");
    }

    private static IslandSupplyTrack Flat(int supply) => new(null, Enumerable.Repeat(supply, 7).ToArray(), 1);

    private static WorkshopProblem Simple(IReadOnlyList<IslandProduct> products, IReadOnlyList<int> days, int workshops = 1, int groove = 0, int cap = 45, int start = 0)
        => new(
            products.Select(p => new WorkshopProduct(p, 100, [Flat(start)])).ToArray(),
            Enumerable.Repeat(100, workshops).ToArray(),
            days,
            groove,
            cap,
            IslandRates.Default);

    private static WorkshopProblem Small(int seed, IReadOnlyList<int> days, int workshops, int hours, int products)
    {
        var random = new Random(seed);
        var picked = IslandFixtures.Products.Where(p => p.Hours <= hours).OrderBy(_ => random.Next()).Take(products).Select(static p => p.Id).ToHashSet();
        return IslandFixtures.Problem(seed, workshops: workshops, days: days, groove: random.Next(0, 20), cap: 25, only: p => picked.Contains(p.Id))
            with { HoursPerDay = hours };
    }

    private static double BruteForce(WorkshopProblem problem)
    {
        var sequences = new List<int[]> { Array.Empty<int>() };
        for (var at = 0; at < sequences.Count; at++)
        {
            var hours = sequences[at].Sum(id => problem.Products.First(p => p.Product.Id == id).Product.Hours);
            foreach (var p in problem.Products)
            {
                if (hours + p.Product.Hours <= problem.HoursPerDay)
                    sequences.Add([.. sequences[at], p.Product.Id]);
            }
        }

        // Only full sequences and the prefixes materials may force; workshops are alike, so ordered picks suffice.
        var days = new List<int[][]>();
        void Pick(int[][] chosen, int from, int depth)
        {
            if (depth == problem.WorkshopRatios.Count)
            {
                days.Add(chosen.ToArray());
                return;
            }

            for (var i = from; i < sequences.Count; i++)
            {
                chosen[depth] = sequences[i];
                Pick(chosen, i, depth + 1);
            }
        }

        Pick(new int[problem.WorkshopRatios.Count][], 0, 0);
        var model = new Evaluator(problem);
        var best = 0.0;
        if (problem.Days.Count == 1)
        {
            foreach (var day in days)
                best = Math.Max(best, model.Net([day]));
        }
        else
        {
            foreach (var first in days)
            {
                foreach (var second in days)
                    best = Math.Max(best, model.Net([first, second]));
            }
        }

        return best;
    }

    /// <summary>A second, plain implementation of the price rules, so the model is checked against other code.</summary>
    private sealed class Evaluator(WorkshopProblem problem)
    {
        private readonly Dictionary<int, WorkshopProduct> _products = problem.Products.ToDictionary(static p => p.Product.Id);

        public double Net(int[][][] days)
        {
            var made = _products.Keys.ToDictionary(static id => id, _ => 0);
            var used = new Dictionary<int, int>();
            var groove = Math.Min(problem.Groove, problem.GrooveCap);
            double total = 0;
            for (var d = 0; d < days.Length; d++)
            {
                var events = new List<(int Hour, int Start, int Id, bool Efficient, int Ratio)>();
                for (var w = 0; w < days[d].Length; w++)
                {
                    var hour = 0;
                    var last = 0;
                    foreach (var id in days[d][w])
                    {
                        var product = _products[id].Product;
                        events.Add((hour + product.Hours, hour, id, last != 0 && _products[last].Product.ChainsInto(product), problem.WorkshopRatios[w]));
                        hour += product.Hours;
                        last = id;
                        foreach (var m in product.Materials)
                        {
                            used[m.PouchId] = used.GetValueOrDefault(m.PouchId) + m.Amount;
                            total -= m.Amount * (problem.MaterialValue?.GetValueOrDefault(m.PouchId) ?? 0);
                        }
                    }
                }

                foreach (var hour in events.Select(static e => e.Hour).Distinct().OrderBy(static h => h))
                {
                    var g = Math.Min(problem.GrooveCap, groove + events.Count(e => e.Efficient && e.Start < hour));
                    foreach (var e in events.Where(e => e.Hour == hour))
                    {
                        var p = _products[e.Id];
                        var unit = p.Product.BaseValue * e.Ratio * (100 + g) / 10000;
                        var supply = p.Tracks[0].Supply[problem.Days[d]] + p.Crafted + made[e.Id];
                        total += unit * p.PopularityRatio * problem.Rates.SupplyRatio(supply) / 10000 * (e.Efficient ? 2 : 1);
                    }

                    foreach (var e in events.Where(e => e.Hour == hour))
                        made[e.Id] += e.Efficient ? 2 : 1;
                }

                groove = Math.Min(problem.GrooveCap, groove + events.Count(static e => e.Efficient));
            }

            return problem.Stock is { } stock && used.Any(u => stock.TryGetValue(u.Key, out var have) && u.Value > have)
                ? double.NegativeInfinity
                : total;
        }
    }
}

public sealed class IslandLogisticsTests
{
    private static readonly IslandExpedition[] Areas =
    [
        new(0, "草原", 27, [1, 3]),
        new(1, "溪流", 28, [2, 4]),
        new(2, "森林", 29, [1, 4]),
    ];

    [Fact]
    public void GranariesSplitWhenOneMaterialIsEnough()
    {
        var worth = new Dictionary<int, IslandMaterialWorth>
        {
            [27] = new(10, 30, 1),
            [28] = new(10, 25, 1),
            [29] = new(0, 0, 1),
        };
        var pick = IslandGranaryPlanner.Choose(Areas, 2, 5, new IslandGranaryYield(0, 2), worth);
        Assert.Equal([0, 1], pick.Areas.Select(static a => a.Id));
        Assert.Equal(550, pick.Worth, 6);
        Assert.Empty(IslandGranaryPlanner.Choose(Areas, 0, 5, new IslandGranaryYield(1, 1), worth).Areas);
    }

    [Fact]
    public void CropsFillTheGapFirstAndKeepWhatGrows()
    {
        var crops = new Dictionary<int, int> { [32] = 42, [33] = 43 };
        var worth = new Dictionary<int, IslandMaterialWorth>
        {
            [42] = new(20, 10, 5),
            [43] = new(0, 0, 6),
        };
        IslandCropSlot[] slots = [new(0, 33, true), new(1, 33, false), new(2, 0, false), new(3, 0, false), new(4, 0, false)];
        var plan = IslandCropPlanner.Choose(slots, crops, new Dictionary<int, int> { [32] = 9, [33] = 9 }, 10, worth);
        Assert.Equal(2, plan.SeedCounts[32]);
        Assert.Equal(3, plan.SeedCounts[33]);
        // Slot 0 grows on and slot 1 already holds a chosen seed.
        Assert.Equal([2, 3, 4], plan.Changes.Select(static c => c.Slot).OrderBy(static s => s));
        var poor = IslandCropPlanner.Choose(slots, crops, new Dictionary<int, int> { [32] = 1 }, 10, worth);
        Assert.Equal(1, poor.SeedCounts[32]);
        Assert.Equal(2, poor.SeedCounts[33]);
    }

    [Fact]
    public void PastureFillsEmptySlotsThenSwapsTheLeastUseful()
    {
        IslandAnimalKind sheep = new(1, 52, 60, 1, 1);
        IslandAnimalKind goat = new(2, 59, 60, 1, 1);
        var worth = new Dictionary<int, IslandMaterialWorth>
        {
            [52] = new(0, 0, 1),
            [59] = new(10, 20, 1),
            [60] = new(0, 0, 1),
        };
        var swaps = IslandPasturePlanner.Swaps([sheep, sheep], 3, [sheep, goat], 5, worth);
        Assert.Equal((0, 2), (swaps[0].ReleaseKind, swaps[0].CatchKind));
        Assert.Equal((1, 2), (swaps[1].ReleaseKind, swaps[1].CatchKind));
        Assert.Equal(2, swaps.Count);
        Assert.Equal(95, swaps[1].Gain, 6);
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(2, 8)]
    [InlineData(3, 8)]
    public void TheRouteIsTheShortest(int seed, int count)
    {
        var random = new Random(seed);
        var areas = Enumerable.Range(1, count)
            .Select(i => new IslandGatherArea(i, i, $"{i}", random.Next(-400, 800), random.Next(-700, 300), 100, 0, false)).ToArray();
        var route = IslandGatherRoute.Plan(areas, areas.ToDictionary(static a => a.PouchId, static _ => 5), 0, 0);
        Assert.Equal(count, route.Count);
        var best = Permutations(route).Min(p => IslandGatherRoute.Length(p, 0, 0));
        Assert.Equal(best, IslandGatherRoute.Length(route, 0, 0), 3);
    }

    [Fact]
    public void ALongRouteVisitsEverythingOnce()
    {
        var random = new Random(7);
        var areas = Enumerable.Range(1, 40)
            .Select(i => new IslandGatherArea(i, i, $"{i}", random.Next(-400, 800), random.Next(-700, 300), 100, 0, false)).ToArray();
        var route = IslandGatherRoute.Plan(areas, areas.ToDictionary(static a => a.PouchId, static _ => 5), 0, 0);
        Assert.Equal(40, route.SelectMany(static s => s.Wanted.Keys).Distinct().Count());
        Assert.True(IslandGatherRoute.Length(route, 0, 0) < IslandGatherRoute.Length(
            areas.Select(a => new IslandGatherStop(a.X, a.Z, [a], new Dictionary<int, int>(), false)), 0, 0) / 2);
    }

    [Fact]
    public void AreasInOnePlaceAreOneStopAndUnwantedOnesAreLeftOut()
    {
        IslandGatherArea[] areas =
        [
            new(1, 5, "海藻", 765, 16, 100, 0, false),
            new(2, 6, "珊瑚", 765, 16, 100, 0, false),
            new(3, 7, "草叶", -248, -592, 100, 0, false),
            new(4, 76, "石炭", 405, -238, 80, 2, true),
        ];
        var route = IslandGatherRoute.Plan(areas, new Dictionary<int, int> { [5] = 3, [6] = 1, [76] = 2 }, 0, 0);
        Assert.Equal(2, route.Count);
        Assert.True(route[0].Underground);
        Assert.Equal([5, 6], route[1].Wanted.Keys.OrderBy(static k => k));
    }

    private static IEnumerable<IReadOnlyList<T>> Permutations<T>(IReadOnlyList<T> items)
    {
        if (items.Count <= 1)
        {
            yield return items;
            yield break;
        }

        for (var i = 0; i < items.Count; i++)
        {
            foreach (var rest in Permutations(items.Where((_, k) => k != i).ToArray()))
                yield return [items[i], .. rest];
        }
    }
}

public sealed class IslandStateTests
{
    [Fact]
    public void TheBoardIsRefusedWhenAnythingIsOutOfRange()
    {
        var raw = new byte[91];
        Assert.Null(IslandStateChecks.Board(raw, [1, 2, 3]));
        raw[1] = 0x23;
        var board = IslandStateChecks.Board(raw, [1, 2]);
        Assert.Equal((IslandSupply.Sufficient, IslandDemandShift.Decreasing), board![1]);
        Assert.Equal((IslandSupply.Nonexistent, IslandDemandShift.Skyrocketing), board[2]);
        raw[2] = 0x53;
        Assert.Null(IslandStateChecks.Board(raw, [1, 2]));
        raw[2] = 0x25;
        Assert.Null(IslandStateChecks.Board(raw, [1, 2]));
        Assert.Null(IslandStateChecks.Board(raw, [1, 91]));
    }

    [Theory]
    [InlineData(new byte[] { 0, 6, 7, 13 }, true)]
    [InlineData(new byte[] { 0, 1, 10, 12 }, true)]
    [InlineData(new byte[] { 0, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 0, 7, 8, 9 }, false)]
    [InlineData(new byte[] { 0, 1, 2, 9 }, false)]
    [InlineData(new byte[] { 0, 1, 8, 14 }, false)]
    [InlineData(new byte[] { 0, 1 }, false)]
    public void RestDays(byte[] raw, bool ok) => Assert.Equal(ok, IslandStateChecks.RestDays(raw) is not null);

    [Fact]
    public void APlanNeedsTheWorkshopData()
    {
        var plan = IslandPlanner.Plan(Catalog(), IslandState.Unavailable("没有数据"), new IslandDemandLog(), 1);
        Assert.Empty(plan.Workshop.Days);
        Assert.NotEmpty(plan.Notes);
        Assert.Null(plan.Granary);
        Assert.NotEmpty(IslandReport.Plan(Catalog(), plan));
        Assert.Contains(IslandReport.State(Catalog(), IslandState.Unavailable("没有数据")), static l => l.Contains("没有数据", StringComparison.Ordinal));
    }

    [Fact]
    public void APlanForTheRestOfTheWeek()
    {
        var catalog = Catalog();
        var log = Boards(through: 2);
        var plan = IslandPlanner.Plan(catalog, State(day: 2), log, 1);
        // Days 4-7 (index 3-6) without the rest day 6.
        Assert.Equal([3, 4, 5], plan.Workshop.Days.Select(static d => d.Day));
        Assert.True(plan.UncertainProducts > 0);
        Assert.Equal(2, plan.Granary!.Areas.Count);
        Assert.NotEmpty(plan.Missing);
        Assert.NotEmpty(plan.Route);
        var text = string.Join("\n", IslandReport.Plan(catalog, plan));
        Assert.Contains("第 4 天", text, StringComparison.Ordinal);
        Assert.Contains("没有执行任何操作", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ScarceMaterialsBoundThePlan()
    {
        var catalog = Catalog();
        var plan = IslandPlanner.Plan(catalog, State(day: 2) with { Pouch = new Dictionary<int, int>() }, Boards(through: 2), 1);
        var scarce = IslandPlanner.Scarce(catalog);
        Assert.All(plan.Workshop.MaterialUse.Keys, id => Assert.DoesNotContain(id, scarce));
        // What the unbounded plan would use is asked for.
        Assert.Contains(plan.Missing.Keys, scarce.Contains);
    }

    [Fact]
    public void TodaysOutputCountsAgainstTomorrow()
    {
        var notes = new List<string>();
        var problem = IslandPlanner.Problem(
            Catalog(),
            State(day: 2) with { Today = new IslandToday(new Dictionary<int, int> { [5] = 8 }, 6) },
            Boards(through: 2),
            1,
            notes)!;
        Assert.Equal(8, problem.Products.First(static p => p.Product.Id == 5).Crafted);
        Assert.Equal(11, problem.Groove);
        Assert.Equal(25, problem.GrooveCap);
    }

    [Fact]
    public void ExportsAreReadBackFromTheBoard()
    {
        // Day 4 weak stands at -4 on day 3; 充足 there means at least 4 went out.
        var track = new[] { IslandDemand.Track(IslandDemandCycle.Day4Weak) };
        Assert.Equal(4, IslandPlanner.Exported(track, [new IslandDemandObservation(2, IslandSupply.Sufficient, IslandDemandShift.Increasing, null)]));
        Assert.Equal(0, IslandPlanner.Exported(track, [new IslandDemandObservation(2, IslandSupply.Insufficient, IslandDemandShift.Increasing, null)]));
    }

    private static IslandDemandLog Boards(int through)
    {
        var log = new IslandDemandLog();
        for (var day = 0; day <= through; day++)
        {
            log.Add(1, day, IslandFixtures.Products.ToDictionary(static p => p.Id, p =>
            {
                var cycle = (IslandDemandCycle)(p.Id % 12);
                return (IslandDemand.Level(IslandDemand.SupplyAt(cycle, day)), IslandDemand.Shift(IslandDemand.Step(cycle, day)));
            }));
        }

        return log;
    }

    private static IslandState State(int day) => new(
        true, 10, 0, 43, 3, 3,
        [new IslandBuilding(0, 1, 3, false, 0), new IslandBuilding(1, 2, 3, false, 0), new IslandBuilding(2, 3, 0, true, 4), new IslandBuilding(3, 0, 0, false, 0)],
        [new IslandBuilding(0, 4, 2, false, 0), new IslandBuilding(1, 5, 2, false, 0)],
        day, 5, [0, 6, 7, 13], 1, 2,
        null,
        new Dictionary<int, int> { [43] = 50, [52] = 50, [53] = 50 },
        3, 3, 20, 20,
        [new IslandFarmSlot(0, 0, 0, 0, 0, false)],
        [],
        null,
        (0, 0),
        []);

    private static IslandCatalog Catalog()
    {
        var pouch = IslandFixtures.Products.SelectMany(static p => p.Materials).Select(static m => m.PouchId).Distinct().ToDictionary(
            static id => id,
            static id => new IslandPouchItem(
                id, 0, $"材料{id}",
                id is >= 42 and <= 51 or 74 or 75 or (>= 88 and <= 91) or (>= 101 and <= 104) ? IslandPouchCategory.Produce
                    : id is >= 52 and <= 60 ? IslandPouchCategory.Leavings : IslandPouchCategory.Material,
                id is >= 42 and <= 60 ? 6 : 3,
                id is < 27 or (>= 67 and <= 71),
                0));
        return new IslandCatalog(
            IslandFixtures.Products,
            pouch,
            [new IslandExpedition(0, "草原", 27, [1, 3, 7]), new IslandExpedition(1, "溪流", 28, [0, 8])],
            [new IslandAnimalKind(1, 52, 60, 1, 1)],
            pouch.Keys.Where(static id => id < 27).Select(id => new IslandGatherArea(id, id, $"材料{id}", id * 10, -id * 7, 100, 0, false)).ToArray(),
            IslandFixtures.Popularity,
            IslandRates.Default);
    }
}
