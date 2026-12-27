using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Island;
using Ruri.Ui.Host;

namespace Ruri.UiPreview.Fakes;

/// <summary>无人岛 page data for screenshots.</summary>
internal sealed class FakeIslandBoard : IIslandBoard
{
    public IslandPageView? View { get; private set; }

    public void Seed()
    {
        IslandProduct[] products =
        [
            new(1, 0, "海岛园艺镰", [5, 11], [new(1, 3)], 9, 6, 90),
            new(2, 0, "海岛铁斧", [7, 11], [new(2, 3)], 8, 8, 72),
            new(3, 0, "海岛骨拳", [7, 14], [new(3, 2)], 1, 6, 72),
            new(4, 0, "开拓工房甜新薯", [4], [new(4, 2)], 5, 6, 72),
        ];
        var pouch = new Dictionary<int, IslandPouchItem>
        {
            [1] = new(1, 0, "海岛野兽爪", IslandPouchCategory.Leavings, 12, false, 0),
            [2] = new(2, 0, "无人岛铁矿", IslandPouchCategory.Material, 3, true, 0),
            [3] = new(3, 0, "无人岛骨片", IslandPouchCategory.Leavings, 12, false, 0),
            [4] = new(4, 0, "无人岛卷心菜", IslandPouchCategory.Produce, 4, false, 0),
            [5] = new(5, 0, "无人岛卷心菜种子", IslandPouchCategory.Seed, 0, false, 4),
            [27] = new(27, 0, "无人岛鹰眼石", IslandPouchCategory.Material, 25, false, 0),
        };
        var expeditions = new[] { new IslandExpedition(0, "草原", 27, [2]), new IslandExpedition(1, "溪流", 27, [2]) };
        var catalog = new IslandCatalog(products, pouch, expeditions, [new IslandAnimalKind(1, 1, 3, 1, 1)], [], [], IslandRates.Default);
        var state = new IslandState(
            true, 16, 1200, 43, 5, 4,
            [new(0, 1, 5, false, 0), new(1, 2, 5, false, 0), new(2, 3, 4, false, 0), new(3, 4, 3, true, 5)],
            [new(0, 5, 3, false, 0), new(1, 6, 3, false, 0)],
            3, 18, [0, 6, 7, 13], 12, 40, null,
            new Dictionary<int, int> { [1] = 40, [2] = 812 },
            3, 3, 20, 20,
            [new(0, 5, 3, 1, 12, true), new(1, 0, 0, 0, 0, false)],
            [new(0, 1, 30, 4, true, 3, 2, false)],
            [new(0, 0, 0, 27, 6, new Dictionary<int, int> { [2] = 41 }), new(1, 1, 4, 27, 0, new Dictionary<int, int>())],
            null,
            [])
        {
            Today = new IslandToday(new Dictionary<int, int> { [1] = 8, [2] = 6 }, 2),
        };
        var days = new[]
        {
            new WorkshopDayPlan(4, [[1, 2, 1], [1, 2, 1], [1, 2, 1], [3, 2, 3]], 18, 29, 5120, 340),
            new WorkshopDayPlan(5, [[2, 3, 2], [2, 3, 2], [2, 3, 2], [2, 3, 2]], 29, 37, 6240, 410),
        };
        var plan = new IslandPlan(
            new WorkshopPlan(days, 11360, 750, 0, new Dictionary<int, int> { [1] = 60 }, new Dictionary<int, int>()),
            5,
            new Dictionary<int, int> { [1] = 20, [3] = 14 },
            new IslandGranaryChoice(expeditions, 100),
            new IslandCropPlan(new Dictionary<int, int>(), [new IslandCropChange(1, 0, 5)]),
            [new IslandAnimalSwap(0, 1, 10)],
            [],
            ["干劲没有读到，按 0 计算。"],
            TimeSpan.FromMilliseconds(640));
        var actions = new IslandActionPlan(
            [new(4, 0, 0, 1, 6), new(4, 0, 6, 2, 8), new(4, 0, 14, 1, 6)],
            [0], [], 5, 12, [], [], [],
            ["探索要花青船币，没有开「允许花青船币」。"]);
        View = new IslandPageView(catalog, state, plan, actions, 8420, 15300, 3, null, new DateTimeOffset(2026, 11, 24, 8, 0, 0, TimeSpan.Zero));
    }

    public void Rebuild()
    {
    }

    public Task<string> RefreshAsync(CancellationToken cancellationToken) => Task.FromResult(string.Empty);

    public Task<string> ReadPanelsAsync(CancellationToken cancellationToken) => Task.FromResult(string.Empty);

    public Task<string> GoAsync(CancellationToken cancellationToken) => Task.FromResult(string.Empty);

    public Task<string> LeaveAsync(CancellationToken cancellationToken) => Task.FromResult(string.Empty);

    public Task<string> RunAsync(CancellationToken cancellationToken) => Task.FromResult(string.Empty);
}
