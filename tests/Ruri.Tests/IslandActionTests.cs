using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Ruri.Core.Island;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class IslandActionTests
{
    private static readonly IslandActionOptions All = new()
    {
        Enabled = true,
        Schedule = true,
        ScheduleDays = 1,
        CollectGranary = true,
        CollectPasture = true,
        CollectFarm = true,
        ManualFarm = true,
        SpendCowries = true,
        CowryReserve = 1000,
        Expeditions = true,
        FarmCare = true,
        Export = true,
        ExportReserve = 100,
        ExportProduce = true,
        ExportLeavings = true,
    };

    [Fact]
    public void NothingIsAllowedByDefault()
    {
        var actions = IslandActionPlanner.Build(Catalog(), State(), Plan(), new IslandActionOptions(), 9999);
        Assert.True(actions.IsEmpty);
        Assert.Equal(0, actions.Cost);
        var saved = new PluginConfiguration();
        Assert.False(saved.IslandActions);
        Assert.False(saved.IslandSpendCowries);
        Assert.False(saved.IslandExpeditions);
        Assert.False(saved.IslandFarmCare);
        Assert.False(saved.IslandManualFarm);
        Assert.False(saved.IslandExport);
    }

    [Theory]
    [InlineData(0, 17)]
    [InlineData(6, 23)]
    [InlineData(7, 0)]
    [InlineData(23, 16)]
    public void TheGameCountsHoursFromFifteen(int slot, byte hour) => Assert.Equal(hour, IslandSchedule.StartHour(slot));

    [Fact]
    public void CraftsFollowEachOther()
    {
        var crafts = IslandActionPlanner.Build(Catalog(), State(), Plan(), All, null).Crafts;
        Assert.Equal(
            [new IslandCraft(3, 0, 0, 1, 6), new IslandCraft(3, 0, 6, 2, 8), new IslandCraft(3, 0, 14, 1, 6), new IslandCraft(3, 1, 0, 2, 8)],
            crafts);
    }

    [Fact]
    public void MoreDaysOnlyWhenAsked()
    {
        var actions = IslandActionPlanner.Build(Catalog(), State() with { Pouch = Pouch(500) }, Plan(), All with { ScheduleDays = 2 }, null);
        Assert.Equal([3, 4], actions.Crafts.Select(static c => c.Day).Distinct());
    }

    [Fact]
    public void ADayWithoutMaterialsIsLeftOut()
    {
        var actions = IslandActionPlanner.Build(Catalog(), State() with { Pouch = Pouch(5) }, Plan(), All, null);
        Assert.Empty(actions.Crafts);
        Assert.Contains(actions.Skipped, static s => s.Contains("材料不够", StringComparison.Ordinal));
    }

    [Fact]
    public void UnknownRestDaysOrDaysThatBeganAreNeverScheduled()
    {
        Assert.Empty(IslandActionPlanner.Build(Catalog(), State() with { RestDays = null }, Plan(), All, null).Crafts);
        Assert.Empty(IslandActionPlanner.Build(Catalog(), State() with { Day = null }, Plan(), All, null).Crafts);
        Assert.Empty(IslandActionPlanner.Build(Catalog(), State() with { Day = 3 }, Plan(), All, null).Crafts);
        Assert.Empty(IslandActionPlanner.Build(Catalog(), State() with { RestDays = [0, 3, 7, 13] }, Plan(), All, null).Crafts);
        Assert.Empty(IslandActionPlanner.Build(Catalog(), State() with { Pouch = null }, Plan(), All, null).Crafts);
    }

    [Fact]
    public void WorkshopRowsAreOnlyUsedWhenTheyAreSure()
    {
        var state = State();
        Assert.Equal([0, 1], IslandPlanner.WorkshopRows(Catalog(), state));
        // The better workshop comes first in the plan, but keeps its row.
        Assert.Equal([1, 0], IslandPlanner.WorkshopRows(Catalog(), state with { Workshops = [new(0, 1, 2, false, 0), new(1, 2, 5, false, 0)] }));
        var gap = state with { Workshops = [new(0, 1, 0, true, 4), new(1, 2, 3, false, 0)] };
        Assert.Null(IslandPlanner.WorkshopRows(Catalog(), gap));
        Assert.Empty(IslandActionPlanner.Build(Catalog(), gap, Plan(), All, null).Crafts);
    }

    [Fact]
    public void AnAgendaIsOnlyAddedTo()
    {
        var wanted = new[] { new IslandCraft(3, 0, 0, 1, 6), new IslandCraft(3, 0, 6, 2, 8) };
        var (missing, conflict) = IslandSchedule.Compare(wanted, new IslandAgenda(3, 2, [new(0, 0, 1, 6, false)]));
        Assert.Null(conflict);
        Assert.Equal([wanted[1]], missing);
        (missing, conflict) = IslandSchedule.Compare(wanted, new IslandAgenda(3, 2, [new(0, 0, 2, 8, false)]));
        Assert.Empty(missing);
        Assert.NotNull(conflict);
        // The same craft on another day is something else.
        Assert.NotNull(IslandSchedule.Compare(wanted, new IslandAgenda(4, 2, [new(0, 0, 1, 6, false)])).Conflict);
        (missing, conflict) = IslandSchedule.Compare(wanted, new IslandAgenda(3, 2, [new(0, 0, 1, 6, false), new(0, 6, 2, 8, false)]));
        Assert.Empty(missing);
        Assert.Null(conflict);
    }

    [Fact]
    public void WhatTheAgendaAlreadyClaimsIsNotCountedTwice()
    {
        var catalog = Catalog();
        var crafts = new[] { new IslandCraft(3, 0, 0, 1, 6) };
        var claimed = IslandSchedule.Materials(catalog, [1, 2]);
        Assert.Empty(IslandSchedule.Shortage(catalog, crafts, Pouch(30), new Dictionary<int, int>()));
        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, IslandSchedule.Shortage(catalog, crafts, Pouch(5), claimed));
    }

    [Fact]
    public void ExpeditionsKeepTheReserveAndRunsThatFit()
    {
        var state = State() with
        {
            GranaryRuns = [new(0, 1, 4, 28, 0, new Dictionary<int, int>()), new(1, 0, 0, 0, 0, new Dictionary<int, int>())],
        };
        var actions = IslandActionPlanner.Build(Catalog(), state, Plan(), All, 3000);
        Assert.Equal([(0, 1, 150), (1, 0, 350)], actions.Expeditions.Select(static e => (e.Granary, e.Area.Id, e.Cost)));
        // 1200 - 1000 pays the first one only.
        actions = IslandActionPlanner.Build(Catalog(), state, Plan(), All with { FarmCare = false }, 1200);
        Assert.Equal([0], actions.Expeditions.Select(static e => e.Granary));
        Assert.Equal(150, actions.Cost);
        Assert.Empty(IslandActionPlanner.Build(Catalog(), state, Plan(), All, null).Expeditions);
        Assert.Empty(IslandActionPlanner.Build(Catalog(), state, Plan(), All with { SpendCowries = false }, 9999).Expeditions);
    }

    [Fact]
    public void AGranaryWithResourcesIsCollectedFirstOrNotSent()
    {
        var full = new IslandGranaryState(0, 0, 0, 27, 3, new Dictionary<int, int> { [1] = 20 });
        var state = State() with { GranaryRuns = [full] };
        Assert.Equal([0], IslandActionPlanner.Build(Catalog(), state, Plan(), All, 9000).CollectGranaries);
        Assert.Single(IslandActionPlanner.Build(Catalog(), state, Plan(), All, 9000).Expeditions);
        Assert.Empty(IslandActionPlanner.Build(Catalog(), state, Plan(), All with { CollectGranary = false }, 9000).Expeditions);
        Assert.Equal(new Dictionary<int, int> { [1] = 20, [27] = 3 }, IslandActionPlanner.Resources(full));
    }

    [Fact]
    public void PlotsAreCaredForWithinTheBudgetAndSownByHandOtherwise()
    {
        var state = State() with { Farm = [new(0, 0, 0, 0, 0, false), new(1, 0, 0, 0, 0, false), new(2, 43, 3, 0, 4, true), new(3, 43, 3, 0, 0, false)] };
        var plan = Plan() with { Crops = new IslandCropPlan(new Dictionary<int, int>(), [new(0, 0, 70), new(1, 0, 70), new(2, 43, 70)]) };
        var actions = IslandActionPlanner.Build(Catalog(), state, plan, All with { Expeditions = false }, 1005);
        Assert.Equal([new IslandPlanting(0, 70, true), new IslandPlanting(1, 70, false)], actions.Plantings);
        Assert.Equal([3], actions.Harvest);
        Assert.Equal(4, actions.CareYield);
        Assert.Equal(5, actions.Cost);
        // A plot that holds something is never replanted, and without permission nothing is spent.
        Assert.DoesNotContain(IslandActionPlanner.Build(Catalog(), state, plan, All with { SpendCowries = false }, 9999).Plantings, static p => p.Care);
        Assert.Empty(IslandActionPlanner.Build(Catalog(), state, plan, All with { SpendCowries = false, ManualFarm = false }, 9999).Plantings);
    }

    [Fact]
    public void ExportsKeepTheReserveAndWhatThePlanNeeds()
    {
        var state = State() with { Pouch = new Dictionary<int, int> { [1] = 400, [27] = 500, [43] = 300, [52] = 120, [70] = 600 } };
        var plan = Plan();
        plan = plan with { Workshop = plan.Workshop with { MaterialUse = new Dictionary<int, int> { [1] = 50 } } };
        var exports = IslandActionPlanner.Build(Catalog(), state, plan, All, null).Exports;
        // 400 - 100 - 50; rare materials (27) and seeds (70) never.
        Assert.Equal([(1, 250, true), (43, 200, false), (52, 20, false)], exports.Select(static e => (e.PouchId, e.Amount, e.Islander)));
        exports = IslandActionPlanner.Build(Catalog(), state, plan, All with { ExportProduce = false, ExportLeavings = false }, null).Exports;
        Assert.Equal([1], exports.Select(static e => e.PouchId));
    }

    [Fact]
    public void AnExportStopsAtTheCurrencyCap()
    {
        var export = new IslandExport(1, 250, 3, true);
        Assert.Equal(250, IslandActionPlanner.Fitting(export, 0, 30000));
        Assert.Equal(33, IslandActionPlanner.Fitting(export, 29900, 30000));
        Assert.Equal(0, IslandActionPlanner.Fitting(export, 29998, 30000));
        Assert.Equal(0, IslandActionPlanner.Fitting(export, 30000, 30000));
    }

    [Fact]
    public void WhatWouldOverflowIsNamed()
    {
        Assert.Equal([1], IslandActionPlanner.Overflow(new Dictionary<int, int> { [1] = 990, [2] = 10 }, new Dictionary<int, int> { [1] = 10, [2] = 900 }));
        Assert.Empty(IslandActionPlanner.Overflow(new Dictionary<int, int> { [1] = 989 }, new Dictionary<int, int> { [1] = 10 }));
        var animal = new IslandAnimalState(0, 1, 10, 4, true, 3, 2, false);
        Assert.Equal(new Dictionary<int, int> { [52] = 6, [60] = 4 }, IslandActionPlanner.Leavings(Catalog(), [animal, animal with { Slot = 1 }]));
        Assert.Null(IslandActionPlanner.Leavings(Catalog(), [animal with { KindId = 99 }]));
    }

    [Fact]
    public void AMenuRowIsPickedOnlyWhenItIsTheOnlyOne()
    {
        Assert.Equal(0, IslandPlaces.Row(["前往自己的小岛", "前往熟人的小岛", "听取说明", "取消"], IslandPlaces.GoRow));
        Assert.Equal(-1, IslandPlaces.Row(["前往熟人的小岛", "取消"], IslandPlaces.GoRow));
        Assert.Equal(-1, IslandPlaces.Row(["前往自己的小岛", "前往自己的小岛"], IslandPlaces.GoRow));
        Assert.Equal(0, IslandPlaces.Row(["派遣探索队/领取开拓素材", "关于屯货仓库", "取消"], IslandPlaces.Granary.MenuRow));
    }

    [Theory]
    [InlineData(true, true, false, null)]
    [InlineData(false, true, false, "任务")]
    [InlineData(true, false, false, "服务器")]
    [InlineData(true, true, true, "正忙")]
    public void ATripSaysWhatIsInTheWay(bool quest, bool home, bool busy, string? word)
    {
        var obstacle = IslandPlaces.Obstacle(quest, home, busy);
        if (word is null)
            Assert.Null(obstacle);
        else
            Assert.Contains(word, obstacle, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStepsReadInPlainChinese()
    {
        var actions = IslandActionPlanner.Build(Catalog(), State() with { GranaryRuns = [new(0, 0, 0, 27, 3, new Dictionary<int, int>())] }, Plan(), All, 5000);
        var text = string.Join("\n", IslandReport.Actions(Catalog(), actions));
        Assert.Contains("排第 4 天：工房1 产品1 → 产品2 → 产品1；工房2 产品2", text, StringComparison.Ordinal);
        Assert.Contains("收仓库：仓库 1", text, StringComparison.Ordinal);
        Assert.Contains("350 青船币", text, StringComparison.Ordinal);
        Assert.Contains("没有要做的事", string.Join("\n", IslandReport.Actions(Catalog(), IslandActionPlan.Empty)), StringComparison.Ordinal);
        Assert.Equal("明天（第 4 天）", IslandReport.DayName(3, 2));
        Assert.Equal([("1", "产品1 → 产品2 → 产品1"), ("2", "产品2")], IslandReport.Rows(Catalog(), Plan().Workshop.Days[0]));
    }

    [Theory]
    [InlineData(1, 34500)]
    [InlineData(3, 32700)]
    public void AWeekWithUnknownDemandStaysGood(int seed, int atLeast)
    {
        var watch = Stopwatch.StartNew();
        var plan = WorkshopSolver.Solve(IslandFixtures.Problem(seed, known: false));
        Assert.True(plan.Net >= atLeast, $"{plan.Net}");
        // Measured 0.7-1.9 s in Release on a busy machine (74 %).
        Assert.True(watch.ElapsedMilliseconds < 90000, $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void TheSamePlanComesOutEveryTime()
    {
        var first = WorkshopSolver.Solve(IslandFixtures.Problem(5, known: false, days: [2, 3, 4]));
        var second = WorkshopSolver.Solve(IslandFixtures.Problem(5, known: false, days: [2, 3, 4]));
        Assert.Equal(first.Net, second.Net);
        Assert.Equal(
            first.Days.SelectMany(static d => d.Workshops).SelectMany(static w => w),
            second.Days.SelectMany(static d => d.Workshops).SelectMany(static w => w));
    }

    [Theory]
    [InlineData(0, 0, false, 0, 0, false)] // nothing there
    [InlineData(2, 0, false, 0, 1, false)] // workshop I
    [InlineData(2, 2, false, 0, 3, false)] // workshop III
    [InlineData(2, 0, true, 5, 0, false)] // being built
    [InlineData(2, 0, true, 0, 0, true)] // built, waits for the player
    [InlineData(2, 1, true, 5, 1, false)] // I is being upgraded to II and still works
    public void BuildingsCountOnlyWhenTheClientCallsThemUsable(byte place, byte level, bool construction, byte hours, int usable, bool awaits)
    {
        var building = IslandBuilding.FromClient(0, place, level, construction, hours);
        Assert.Equal(usable, building.Level);
        Assert.Equal(awaits, building.AwaitsConfirmation);
    }

    [Fact]
    public void AnUnconfirmedWorkshopIsNotPlannedAndSaid()
    {
        var notes = new List<string>();
        var state = State() with { Workshops = [IslandBuilding.FromClient(0, 2, 0, true, 0)], Day = null };
        Assert.Null(IslandPlanner.Problem(Catalog(), state, new IslandDemandLog(), 1, notes));
        Assert.Contains(notes, static n => n.Contains("确认", StringComparison.Ordinal));
        Assert.Null(IslandPlanner.WorkshopRows(Catalog(), state));
    }

    [Fact]
    public void RestDaysComeInPairsInAnyOrder()
    {
        // Seen live: 0,0,0,0 before the workshop window was opened, 5,4,12,13 after.
        Assert.Null(IslandStateChecks.RestDays([0, 0, 0, 0]));
        Assert.Equal([4, 5, 12, 13], IslandStateChecks.RestDays([5, 4, 12, 13]));
        Assert.Equal([0, 6, 7, 13], IslandStateChecks.RestDays([6, 0, 13, 7]));
        Assert.Null(IslandStateChecks.RestDays([4, 4, 12, 13]));
        Assert.Null(IslandStateChecks.RestDays([4, 5, 6, 13]));
        Assert.Null(IslandStateChecks.RestDays([4, 5, 12, 14]));
    }

    private static Dictionary<int, int> Pouch(int each) => new() { [1] = each, [2] = each };

    private static IslandPlan Plan() => new(
        new WorkshopPlan(
            [
                new WorkshopDayPlan(3, [[1, 2, 1], [2]], 0, 2, 900, 0),
                new WorkshopDayPlan(4, [[2, 1], [2]], 2, 3, 800, 0),
            ],
            1700, 0, 0, new Dictionary<int, int>(), new Dictionary<int, int>()),
        0,
        new Dictionary<int, int>(),
        new IslandGranaryChoice([Expeditions[0], Expeditions[1]], 1),
        new IslandCropPlan(new Dictionary<int, int>(), []),
        [],
        [],
        [],
        TimeSpan.Zero);

    private static readonly IslandExpedition[] Expeditions = [new(0, "草原", 27, [1]), new(1, "溪流", 28, [2])];

    private static IslandState State() => new(
        true, 10, 0, 43, 3, 3,
        [new(0, 1, 3, false, 0), new(1, 2, 3, false, 0), new(2, 0, 0, false, 0), new(3, 0, 0, false, 0)],
        [new(0, 4, 2, false, 0), new(1, 5, 2, false, 0)],
        2, 5, [0, 6, 7, 13], 1, 2, null,
        Pouch(100),
        3, 3, 20, 20,
        [],
        [],
        [],
        (0, 0),
        []);

    private static IslandCatalog Catalog()
    {
        IslandPouchItem Item(int id, IslandPouchCategory category, int value, bool islander)
            => new(id, (uint)(37000 + id), $"材料{id}", category, value, islander, 0);
        var pouch = new[]
        {
            Item(1, IslandPouchCategory.Material, 3, true),
            Item(2, IslandPouchCategory.Material, 3, true),
            Item(27, IslandPouchCategory.Material, 25, false),
            Item(28, IslandPouchCategory.Material, 25, false),
            Item(43, IslandPouchCategory.Produce, 4, false),
            Item(52, IslandPouchCategory.Leavings, 12, false),
            Item(60, IslandPouchCategory.Leavings, 12, false),
            Item(70, IslandPouchCategory.Seed, 0, false),
        };
        return new IslandCatalog(
            [
                new(1, 0, "产品1", [1], [new(1, 3)], 1, 6, 40),
                new(2, 0, "产品2", [1, 2], [new(1, 0), new(2, 2)], 1, 8, 60),
            ],
            pouch.ToDictionary(static p => p.Id),
            Expeditions,
            [new IslandAnimalKind(1, 52, 60, 1, 1)],
            [],
            [],
            IslandRates.Default);
    }
}
