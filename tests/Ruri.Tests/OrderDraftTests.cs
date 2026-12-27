using Ruri.Core.Models;
using Ruri.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class OrderDraftTests
{
    [Fact]
    public void OrderDraft_ToImportAndBack_PreservesFishingSourcesAndPrice()
    {
        var draft = new OrderDraft
        {
            ItemId = 501,
            Name = "测试物品",
            Quantity = 6,
            Hq = true,
            PreferredRecipeId = 9001,
            SourceIntent = OrderSourceIntent.Craft,
            FishingPresetName = "测试钓鱼点",
            MaterialSourceOverrides = new() { [601] = MaterialSourceType.MarketBoard },
            MaxUnitPrice = 777,
        };

        var imported = draft.ToImport();
        var restored = OrderDraft.FromImport(imported);

        Assert.Equal("测试钓鱼点", restored.FishingPresetName);
        Assert.Equal(MaterialSourceType.MarketBoard, restored.MaterialSourceOverrides[601]);
        Assert.Equal(777, restored.MaxUnitPrice);
        Assert.Equal(9001u, restored.PreferredRecipeId);
        Assert.NotSame(draft.MaterialSourceOverrides, restored.MaterialSourceOverrides);
    }
}
