using Ruri.Core.Inventory;
using Xunit;

namespace Ruri.Tests;

public sealed class InventoryLocationSummaryTests
{
    [Fact]
    public void Format_ReportsEachContainerAndSeparatesExactAndBaseMatches()
    {
        var result = InventoryLocationSummary.Format(
            36086,
            [
                new InventoryContainerObservation("Inventory1", 36086, 36086, 6),
                new InventoryContainerObservation("SaddleBag1", 1_036_086, 36086, 2),
                new InventoryContainerObservation("Inventory2", 123, 123, 99),
            ]);

        Assert.Equal(
            "物品 36086：共 6（按基础物品 8）；Inventory1：6（按基础物品 6）；SaddleBag1：0（按基础物品 2）",
            result);
    }

    [Fact]
    public void Format_ReportsZeroWhenNoContainerContainsTheItem()
    {
        var result = InventoryLocationSummary.Format(
            36086,
            [new InventoryContainerObservation("Inventory1", 100, 100, 99)]);

        Assert.Equal("物品 36086：共 0（按基础物品 0）", result);
    }
}
