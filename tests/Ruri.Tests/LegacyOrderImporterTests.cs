using System.Text.Json;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public sealed class LegacyOrderImporterTests
{
    [Fact]
    public void Import_DisplayOnlyIconId_DoesNotRejectRemoteOrder()
    {
        var result = new OrderImporter().ImportFromJson(
            """{"Name":"枫木材","ItemId":5366,"IconId":21255,"Quantity":1,"HQ":false}""");

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(5366u, order.ItemId);
        Assert.Equal("枫木材", order.Name);
    }

    [Fact]
    public void Import_MaterialSourcesAndMaxUnitPrice_ArePreserved()
    {
        var result = new OrderImporter().ImportFromJson(
            """{"ItemId":50,"Quantity":2,"MaterialSources":{"60":5},"MaxUnitPrice":777}""");

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(MaterialSourceType.MarketBoard, order.MaterialSourceOverrides[60]);
        Assert.Equal(777, order.MaxUnitPrice);
    }

    [Fact]
    public void Import_PlannerOutputWithFreshGatherList_RoundTrips()
    {
        // Planner output is serialized with an explicit (possibly empty) fresh-gather list.
        var json = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new OrderImport
            {
                ItemId = 50,
                Quantity = 2,
                MaterialSourceOverrides = new() { [60] = MaterialSourceType.Gather, [61] = MaterialSourceType.Gather },
                FreshGatherMaterialIds = [60],
            },
        });

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([60u], Assert.Single(result.Orders).FreshGatherMaterialIds);
    }

    [Theory]
    [InlineData("{\"60\":999}", 100)]
    [InlineData("{\"60\":8}", 100)]
    [InlineData("{\"60\":5}", -1)]
    public void Import_InvalidMaterialPurchaseConfiguration_FailsClosed(
        string materialSources,
        int maxUnitPrice)
    {
        var json = $"{{\"ItemId\":50,\"Quantity\":2,\"MaterialSources\":{materialSources},\"MaxUnitPrice\":{maxUnitPrice}}}";

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
    }

    [Fact]
    public void Import_LegacyRestockOrder_MapsTargetInventorySemantics()
    {
        const string json = """
            {
              "Item": 50,
              "Amount": 5,
              "Hq": true,
              "Type": "Blacksmith",
              "AmountMode": "Restock",
              "QuickSynth": true
            }
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(50u, order.ItemId);
        Assert.Equal(5, order.Quantity);
        Assert.True(order.Hq);
        Assert.True(order.QuickSynth);
        Assert.True(order.SkipIfEnough);
        Assert.Equal(OrderSourceIntent.Craft, order.SourceIntent);
        Assert.Equal(9u, order.PreferredClassJobId);
    }

    [Fact]
    public void Import_LegacyAbsoluteOrder_MapsAdditionalQuantitySemantics()
    {
        const string json = """
            {"Item":32041,"Amount":2000,"Type":"Gather","AmountMode":"Absolute"}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(32041u, order.ItemId);
        Assert.Equal(2000, order.Quantity);
        Assert.False(order.SkipIfEnough);
        Assert.Equal(OrderSourceIntent.Gather, order.SourceIntent);
    }

    [Fact]
    public void Import_LegacyArray_ImportsAllOrders()
    {
        const string json = """
            [
              {"Item":5366,"Amount":18,"Enabled":true,"Type":"Carpenter","AmountMode":"Restock"},
              {"Item":32041,"Amount":2000,"Enabled":true,"Type":"Gather","AmountMode":"Absolute"}
            ]
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Collection(
            result.Orders,
            order =>
            {
                Assert.Equal(5366u, order.ItemId);
                Assert.Equal(18, order.Quantity);
                Assert.True(order.SkipIfEnough);
            },
            order =>
            {
                Assert.Equal(32041u, order.ItemId);
                Assert.Equal(2000, order.Quantity);
                Assert.False(order.SkipIfEnough);
            });
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void Import_LegacyNumericAmountMode_IsSupported(int amountMode, bool expectedSkipIfEnough)
    {
        var json = $$"""{"Item":50,"Amount":5,"Type":5,"AmountMode":{{amountMode}}}""";

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(expectedSkipIfEnough, Assert.Single(result.Orders).SkipIfEnough);
    }

    [Fact]
    public void Import_CurrentFields_TakePrecedenceOverLegacyAliases()
    {
        const string json = """
            {
              "ItemId": 51,
              "Item": 50,
              "Quantity": 3,
              "Amount": 5,
              "SkipIfEnough": false,
              "AmountMode": "Restock"
            }
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(51u, order.ItemId);
        Assert.Equal(3, order.Quantity);
        Assert.False(order.SkipIfEnough);
    }

    [Fact]
    public void Import_CurrentFormat_RemainsUnchanged()
    {
        const string json = """
            {"Name":"Iron Ingot","ItemId":50,"Quantity":5,"HQ":true,"SkipIfEnough":true,"RecipeId":123}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal("Iron Ingot", order.Name);
        Assert.Equal(50u, order.ItemId);
        Assert.Equal(5, order.Quantity);
        Assert.True(order.Hq);
        Assert.True(order.SkipIfEnough);
        Assert.Equal(123u, order.PreferredRecipeId);
    }

    [Fact]
    public void Import_UnknownLegacyAmountMode_FailsInsteadOfGuessingQuantitySemantics()
    {
        const string json = """{"Item":50,"Amount":5,"AmountMode":"Unknown"}""";

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Contains("AmountMode", result.ErrorMessage);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("0")]
    public void Import_DefaultAmountMode_UsesConfiguredAbsoluteDefault(string amountMode)
    {
        var json = amountMode == "0"
            ? """{"Item":50,"Amount":5,"Type":"Craft","AmountMode":0}"""
            : """{"Item":50,"Amount":5,"Type":"Craft","AmountMode":"Default"}""";

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(Assert.Single(result.Orders).SkipIfEnough);
    }

    [Fact]
    public void Import_DisabledLegacyOrder_IsSkipped()
    {
        const string json = """
            [
              {"Item":1,"Amount":1,"Enabled":false,"Type":"Purchase","AmountMode":"Default"},
              {"Item":2,"Amount":3,"Enabled":true,"Type":"Fisher","AmountMode":"Absolute"}
            ]
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, result.SkippedDisabledCount);
        var order = Assert.Single(result.Orders);
        Assert.Equal(2u, order.ItemId);
        Assert.Equal(OrderSourceIntent.Fisher, order.SourceIntent);
    }

    [Fact]
    public void Import_AllDisabledOrders_ReturnsNoExecutableOrders()
    {
        const string json = """
            [{"Item":1,"Amount":1,"Enabled":false,"Type":"Purchase","AmountMode":"Default"}]
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Empty(result.Orders);
        Assert.Contains("启用", result.ErrorMessage, System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Purchase")]
    [InlineData("Exchange")]
    [InlineData("Retainer")]
    [InlineData("GatherMasterpiece")]
    [InlineData("Any")]
    public void Import_UnsupportedLegacySource_FailsClosed(string sourceType)
    {
        var json = $$"""{"Item":50,"Amount":5,"Type":"{{sourceType}}","AmountMode":"Absolute"}""";

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Empty(result.Orders);
        Assert.Contains("暂不支持", result.ErrorMessage);
    }

    [Fact]
    public void Import_GenericCraftSource_IsPreserved()
    {
        const string json = """{"Item":50,"Amount":5,"Type":"Craft","AmountMode":"Absolute"}""";

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(OrderSourceIntent.Craft, order.SourceIntent);
        Assert.Null(order.PreferredClassJobId);
    }

    [Fact]
    public void Import_CurrentSourceFields_RoundTripLegacyIntentWithoutType()
    {
        var json = JsonSerializer.Serialize(new OrderImport
        {
            ItemId = 50,
            Quantity = 5,
            SourceIntent = OrderSourceIntent.Craft,
            PreferredClassJobId = 9,
        });

        Assert.Contains("\"SourceIntent\":\"Craft\"", json);
        Assert.Contains("\"ClassJobId\":9", json);
        Assert.Contains("\"Enabled\":true", json);

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(OrderSourceIntent.Craft, order.SourceIntent);
        Assert.Equal(9u, order.PreferredClassJobId);
    }

    [Fact]
    public void Import_ConflictingCurrentAndLegacySourceFields_FailsClosed()
    {
        const string json = """
            {"ItemId":50,"Quantity":5,"SourceIntent":"Craft","Type":"Gather"}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Contains("不能同时写", result.ErrorMessage);
    }

    [Theory]
    [InlineData("HQ", "true")]
    [InlineData("Collectable", "true")]
    [InlineData("QuickSynth", "true")]
    [InlineData("RecipeId", "123")]
    public void Import_GatherSourceWithCraftOnlyOptions_FailsClosed(
        string propertyName,
        string value)
    {
        var json = $$"""
            {"Item":50,"Amount":5,"Type":"Gather","AmountMode":"Absolute","{{propertyName}}":{{value}}}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Empty(result.Orders);
    }

    [Fact]
    public void Import_CollectableRestock_FailsInsteadOfChangingQuantitySemantics()
    {
        const string json = """
            {"Item":50,"Amount":5,"Type":"Craft","Collectable":true,"AmountMode":"Restock"}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Contains("收藏品", result.ErrorMessage);
        Assert.Contains("补到目标数量", result.ErrorMessage);
    }

    [Theory]
    [InlineData("{\"Item\":50,\"Amount\":5,\"Type\":\"Craft\"}", "AmountMode")]
    [InlineData("{\"Item\":50,\"Amount\":5,\"AmountMode\":\"Absolute\"}", "Type")]
    public void Import_LegacyOmittedRuntimeDefaults_FailsClosed(string json, string field)
    {
        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Contains(field, result.ErrorMessage);
    }

    [Fact]
    public void Import_DisabledMalformedRow_IsInertBeforeDeserialization()
    {
        const string json = """
            [
              {"Enabled":false,"HQ":"stale","SourceIntent":999,"Food":"bad","FutureBehavior":123},
              {"Item":50,"Amount":5,"Enabled":true,"Type":"Craft","AmountMode":"Absolute"}
            ]
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, result.SkippedDisabledCount);
        Assert.Single(result.Orders);
    }

    [Theory]
    [InlineData("false", "false")]
    [InlineData("false", "true")]
    [InlineData("true", "false")]
    [InlineData("true", "true")]
    public void Import_DuplicateEnabled_FailsClosed(string firstValue, string secondValue)
    {
        var json = $$"""
            {"Enabled":{{firstValue}},"enabled":{{secondValue}},"FutureBehavior":123}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Empty(result.Orders);
        Assert.Contains("重复", result.ErrorMessage);
        Assert.Contains("enabled", result.ErrorMessage, System.StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("\"Food\":10")]
    [InlineData("\"Macro\":\"LegacyMacro\"")]
    [InlineData("\"ConditionalLevel\":90")]
    [InlineData("\"IsPrimary\":false")]
    [InlineData("\"SkipFinalItem\":true")]
    public void Import_UnsupportedLegacyBehaviorField_FailsClosed(string behaviorField)
    {
        var json = $$"""
            {"Item":50,"Amount":5,"Type":"Craft","AmountMode":"Absolute",{{behaviorField}}}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Contains("不支持", result.ErrorMessage, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Import_LegacyDefaultBehaviorFields_RemainCompatible()
    {
        const string json = """
            {
              "Item":50,"Amount":5,"Type":"Craft","AmountMode":"Absolute",
              "Food":0,"Macro":"","IsPrimary":true,"IsSideOrder":false,
              "ConditionalJob":"Adventurer","FishingExpeditionMode":"None"
            }
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(result.Orders);
    }

    [Fact]
    public void Import_LegacyTypeAndCurrentClassJobIdConflict_FailsClosed()
    {
        const string json = """
            {"Item":50,"Amount":5,"Type":"Craft","ClassJobId":9,"AmountMode":"Absolute"}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Contains("不能同时写", result.ErrorMessage);
    }

    [Theory]
    [InlineData("Enable", "false")]
    [InlineData("HQQ", "true")]
    [InlineData("FutureBehavior", "123")]
    [InlineData("PreferredRecipeId", "123")]
    [InlineData("PreferredClassJobId", "8")]
    public void Import_UnknownProperty_FailsClosed(string propertyName, string value)
    {
        var json = $$"""
            {"ItemId":50,"Quantity":5,"{{propertyName}}":{{value}}}
            """;

        var result = new OrderImporter().ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Contains("不认识", result.ErrorMessage);
        Assert.Contains(propertyName, result.ErrorMessage);
    }

    [Fact]
    public void Import_RoundTrip_OrderImportWithRecipeAndJob_IsAccepted()
    {
        // The UI drafts (OrderDraft) must serialize to this canonical shape: "RecipeId" and
        // "ClassJobId" are the JSON names, never the CLR property names.
        var json = JsonSerializer.Serialize(new OrderImport
        {
            ItemId = 50,
            Name = "Iron Ingot",
            Quantity = 5,
            Hq = true,
            SkipIfEnough = true,
            PreferredRecipeId = 123,
            SourceIntent = OrderSourceIntent.Craft,
            PreferredClassJobId = 8,
        });

        var result = new OrderImporter().ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(50u, order.ItemId);
        Assert.Equal(5, order.Quantity);
        Assert.True(order.Hq);
        Assert.True(order.SkipIfEnough);
        Assert.Equal(123u, order.PreferredRecipeId);
        Assert.Equal(OrderSourceIntent.Craft, order.SourceIntent);
        Assert.Equal(8u, order.PreferredClassJobId);
    }

    [Fact]
    public void OrderImport_DisabledValue_SerializesWithoutChangingMeaning()
    {
        var json = JsonSerializer.Serialize(new OrderImport
        {
            ItemId = 50,
            Quantity = 5,
            Enabled = false,
        });

        Assert.Contains("\"Enabled\":false", json);
        var result = new OrderImporter().ImportFromJson(json);
        Assert.False(result.Success);
        Assert.Equal(1, result.SkippedDisabledCount);
        Assert.Empty(result.Orders);
    }
}
