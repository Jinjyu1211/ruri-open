using System.Text.Json;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class PresetDocumentTests
{
    [Fact]
    public void PresetDocument_RoundTripsAllOrderExecutionFields()
    {
        var document = new PresetDocument
        {
            Id = "local-1",
            Name = "完整方案",
            CategoryId = "craft-leves",
            Orders =
            [
                new OrderImport
                {
                    Name = "鱼药",
                    ItemId = 501,
                    Quantity = 6,
                    Hq = true,
                    QuickSynth = true,
                    SkipIfEnough = true,
                    PreferredRecipeId = 9001,
                    SourceIntent = OrderSourceIntent.Craft,
                    FishingPresetName = "测试点位",
                    PreferredClassJobId = 15,
                    MaterialSourceOverrides = new() { [601] = MaterialSourceType.MarketBoard },
                    MaxUnitPrice = 777,
                },
            ],
        };

        var json = JsonSerializer.Serialize(document);
        var copy = JsonSerializer.Deserialize<PresetDocument>(json)!;
        var order = Assert.Single(copy.Orders);

        Assert.Equal(501u, order.ItemId);
        Assert.True(order.Hq);
        Assert.True(order.QuickSynth);
        Assert.True(order.SkipIfEnough);
        Assert.Equal(9001u, order.PreferredRecipeId);
        Assert.Equal("测试点位", order.FishingPresetName);
        Assert.Equal(15u, order.PreferredClassJobId);
        Assert.Equal(MaterialSourceType.MarketBoard, order.MaterialSourceOverrides[601]);
        Assert.Equal(777, order.MaxUnitPrice);
        Assert.Equal("craft-leves", copy.CategoryId);
    }

    [Fact]
    public void PresetDocument_ReadsFilesWithUnknownFields()
    {
        var copy = JsonSerializer.Deserialize<PresetDocument>(
            """{"Id":"p1","Name":"旧方案","RemoteId":"r1","Revision":3,"SyncState":2,"Orders":[{"ItemId":5,"Quantity":2}]}""")!;

        Assert.Equal("旧方案", copy.Name);
        Assert.Equal(5u, Assert.Single(copy.Orders).ItemId);
    }

    [Fact]
    public void PresetDocument_DeepCopy_PreservesCategoryWithoutSharingOrders()
    {
        var document = new PresetDocument
        {
            Id = "local-1",
            CategoryId = "progression-bis",
            Orders = [new OrderImport { ItemId = 1, Quantity = 2 }],
        };

        var copy = document.DeepCopy();
        copy.Orders[0] = copy.Orders[0] with { Quantity = 9 };

        Assert.Equal("progression-bis", copy.CategoryId);
        Assert.Equal(2, document.Orders[0].Quantity);
        Assert.Equal(9, copy.Orders[0].Quantity);
    }

    [Fact]
    public void OrderImport_DeepCopy_DoesNotShareMaterialOverrides()
    {
        var source = new OrderImport
        {
            ItemId = 1,
            Quantity = 2,
            MaterialSourceOverrides = new() { [2] = MaterialSourceType.Craft },
        };

        var copy = source.DeepCopy();
        copy.MaterialSourceOverrides[2] = MaterialSourceType.MarketBoard;

        Assert.Equal(MaterialSourceType.Craft, source.MaterialSourceOverrides[2]);
    }
}
