using System.Collections.Generic;
using System.Text.Json.Serialization;
using Ruri.Core.Models;

namespace Ruri.Models;

/// <summary>
/// Mutable UI draft with one canonical conversion to/from the persisted order shape.
/// </summary>
internal sealed class OrderDraft
{
    public uint ItemId { get; init; }
    public string Name { get; init; } = string.Empty;
    public int Quantity { get; set; }
    [JsonPropertyName("HQ")]
    public bool Hq { get; set; }
    public bool Collectable { get; set; }
    public bool QuickSynth { get; set; }
    public bool SkipIfEnough { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FreshMaterials { get; set; }
    [JsonPropertyName("RecipeId")]
    public uint? PreferredRecipeId { get; set; }
    [JsonPropertyName("ClassJobId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? PreferredClassJobId { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter<OrderSourceIntent>))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public OrderSourceIntent SourceIntent { get; set; } = OrderSourceIntent.Automatic;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FishingPresetName { get; set; }
    [JsonPropertyName("MaterialSources")]
    public Dictionary<uint, MaterialSourceType> MaterialSourceOverrides { get; set; } = [];
    [JsonPropertyName("MaterialQualities")]
    public Dictionary<uint, bool> MaterialQualityOverrides { get; set; } = [];
    public int MaxUnitPrice { get; set; }
    public Dictionary<uint, int> MaterialMaxUnitPrices { get; set; } = [];
    public List<MarketPurchaseTarget> MaterialMarketTargets { get; set; } = [];

    public OrderImport ToImport()
        => new()
        {
            Name = Name,
            ItemId = ItemId,
            Quantity = Quantity,
            Hq = Hq,
            Collectable = Collectable,
            QuickSynth = QuickSynth,
            SkipIfEnough = SkipIfEnough,
            FreshMaterials = FreshMaterials,
            PreferredRecipeId = PreferredRecipeId,
            SourceIntent = SourceIntent,
            FishingPresetName = FishingPresetName,
            PreferredClassJobId = PreferredClassJobId,
            MaterialSourceOverrides = new(MaterialSourceOverrides),
            MaterialQualityOverrides = new(MaterialQualityOverrides),
            MaxUnitPrice = MaxUnitPrice,
            MaterialMaxUnitPrices = new(MaterialMaxUnitPrices),
            MaterialMarketTargets = [.. MaterialMarketTargets],
        };

    public static OrderDraft FromImport(OrderImport order)
        => new()
        {
            ItemId = order.ItemId,
            Name = order.Name,
            Quantity = order.Quantity,
            Hq = order.Hq,
            Collectable = order.Collectable,
            QuickSynth = order.QuickSynth,
            SkipIfEnough = order.SkipIfEnough,
            FreshMaterials = order.FreshMaterials,
            PreferredRecipeId = order.PreferredRecipeId,
            SourceIntent = order.SourceIntent,
            FishingPresetName = order.FishingPresetName,
            PreferredClassJobId = order.PreferredClassJobId,
            MaterialSourceOverrides = new(order.MaterialSourceOverrides),
            MaterialQualityOverrides = new(order.MaterialQualityOverrides),
            MaxUnitPrice = order.MaxUnitPrice,
            MaterialMaxUnitPrices = new(order.MaterialMaxUnitPrices),
            MaterialMarketTargets = [.. order.MaterialMarketTargets],
        };
}
