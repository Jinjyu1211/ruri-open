using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class DeliveryPlanBuilderTests
{
    [Fact]
    public void TryBuild_AggregatesSameQualityLines_WithoutMixingHqAndNq()
    {
        var preset = new PresetDocument
        {
            Name = "发货测试",
            Orders =
            [
                new OrderImport { ItemId = 10, Name = "测试物品", Quantity = 2, Hq = false },
                new OrderImport { ItemId = 10, Name = "测试物品", Quantity = 3, Hq = false },
                new OrderImport { ItemId = 10, Name = "测试物品", Quantity = 4, Hq = true },
                new OrderImport { ItemId = 11, Name = "禁用物品", Quantity = 99, Enabled = false },
            ],
        };

        var success = DeliveryPlanBuilder.TryBuild(preset, out var lines, out var error);

        Assert.True(success, error);
        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, line => line is { ItemId: 10, Hq: false, Quantity: 5 });
        Assert.Contains(lines, line => line is { ItemId: 10, Hq: true, Quantity: 4 });
    }

    [Fact]
    public void TryBuild_RejectsCollectablesBeforeDeliveryStarts()
    {
        var preset = new PresetDocument
        {
            Orders = [new OrderImport { ItemId = 12, Name = "收藏品", Quantity = 1, Collectable = true }],
        };

        var success = DeliveryPlanBuilder.TryBuild(preset, out var lines, out var error);

        Assert.False(success);
        Assert.Empty(lines);
        Assert.Contains("收藏品", error);
    }

    [Fact]
    public void TryBuild_RejectsAnEmptyOrDisabledPackage()
    {
        var preset = new PresetDocument
        {
            Orders = [new OrderImport { ItemId = 13, Name = "禁用物品", Quantity = 1, Enabled = false }],
        };

        var success = DeliveryPlanBuilder.TryBuild(preset, out var lines, out var error);

        Assert.False(success);
        Assert.Empty(lines);
        Assert.Equal("方案没有可发货的订单。", error);
    }
}
