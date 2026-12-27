using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Ruri.Core.Models;

/// <summary>
/// Order import model matching Lisbeth's JSON format.
/// Reference: https://github.com/nt153133/__LlamaLibrary/blob/main/JsonObjects/Lisbeth/Order.cs
/// </summary>
public sealed record OrderImport
{
    [JsonPropertyName("Name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("ItemId")]
    public uint ItemId { get; init; }

    [JsonPropertyName("Quantity")]
    public int Quantity { get; init; }

    [JsonPropertyName("HQ")]
    public bool Hq { get; init; }

    [JsonPropertyName("Collectable")]
    public bool Collectable { get; init; }

    [JsonPropertyName("QuickSynth")]
    public bool QuickSynth { get; init; }

    [JsonPropertyName("SkipIfEnough")]
    public bool SkipIfEnough { get; init; }

    [JsonPropertyName("ProductionMode")]
    [JsonConverter(typeof(JsonStringEnumConverter<ProductionMode>))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProductionMode? ProductionMode { get; init; }

    [JsonPropertyName("AmountMode")]
    [JsonConverter(typeof(JsonStringEnumConverter<AmountMode>))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AmountMode? AmountMode { get; init; }

    [JsonPropertyName("RecipeId")]
    public uint? PreferredRecipeId { get; init; }

    [JsonPropertyName("Enabled")]
    public bool Enabled { get; init; } = true;

    [JsonPropertyName("SourceIntent")]
    [JsonConverter(typeof(JsonStringEnumConverter<OrderSourceIntent>))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public OrderSourceIntent SourceIntent { get; init; } = OrderSourceIntent.Automatic;

    [JsonPropertyName("FishingPresetName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FishingPresetName { get; init; }

    [JsonPropertyName("ClassJobId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? PreferredClassJobId { get; init; }

    [JsonPropertyName("MaterialSources")]
    public Dictionary<uint, MaterialSourceType> MaterialSourceOverrides { get; init; } = new();

    [JsonPropertyName("MaterialQualities")]
    public Dictionary<uint, bool> MaterialQualityOverrides { get; init; } = new();

    /// <summary>
    /// Materials gathered for their whole requirement without counting bag stock. When absent,
    /// every material pinned to <see cref="MaterialSourceType.Gather"/> in
    /// <see cref="MaterialSourceOverrides"/> is a user pin and counts; planner output writes the
    /// list explicitly so its own gather choices keep using bag stock.
    /// </summary>
    [JsonPropertyName("FreshMaterials")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FreshMaterials { get; init; }

    [JsonPropertyName("FreshGatherMaterials")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<uint>? FreshGatherMaterialIds { get; init; }

    [JsonPropertyName("MaxUnitPrice")]
    public int MaxUnitPrice { get; init; }

    [JsonPropertyName("MaterialMaxUnitPrices")]
    public Dictionary<uint, int> MaterialMaxUnitPrices { get; init; } = new();

    [JsonPropertyName("MaterialMarketTargets")]
    public List<MarketPurchaseTarget> MaterialMarketTargets { get; init; } = [];

    [JsonPropertyName("MaterialFallbacks")]
    public Dictionary<uint, MaterialFallbackPolicy> MaterialFallbackPolicies { get; init; } = new();

    public OrderImport DeepCopy()
        => this with
        {
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>(MaterialSourceOverrides),
            MaterialQualityOverrides = new Dictionary<uint, bool>(MaterialQualityOverrides),
            FreshGatherMaterialIds = FreshGatherMaterialIds is null ? null : [.. FreshGatherMaterialIds],
            MaterialMaxUnitPrices = new Dictionary<uint, int>(MaterialMaxUnitPrices),
            MaterialMarketTargets = [.. MaterialMarketTargets],
            MaterialFallbackPolicies = new Dictionary<uint, MaterialFallbackPolicy>(MaterialFallbackPolicies),
        };

    /// <summary>
    /// Convert to internal Order model.
    /// </summary>
    public Order ToOrder() => new()
    {
        ItemId = ItemId,
        Quantity = Quantity,
        Hq = Hq,
        Collectable = Collectable,
        QuickSynth = QuickSynth,
        SkipIfEnough = SkipIfEnough,
        PreferredRecipeId = PreferredRecipeId,
        SourceIntent = SourceIntent,
        FishingPresetName = FishingPresetName,
        PreferredClassJobId = PreferredClassJobId,
        MaterialSourceOverrides = MaterialSourceOverrides
            .Where(pin => !(pin.Value == MaterialSourceType.Gather && pin.Key is >= 2 and <= 19))
            .ToDictionary(pin => pin.Key, pin => pin.Value),
        FreshMaterials = FreshMaterials,
        FreshGatherMaterialIds = FreshGatherMaterialIds
            ?? (FreshMaterials
                ? [.. MaterialSourceOverrides
                    .Where(pin => pin.Value == MaterialSourceType.Gather && pin.Key is not (>= 2 and <= 19))
                    .Select(pin => pin.Key)]
                : []),
        MaterialQualityOverrides = MaterialQualityOverrides,
        MaxUnitPrice = MaxUnitPrice,
        MaterialMaxUnitPrices = MaterialMaxUnitPrices,
        MaterialMarketTargets = MaterialMarketTargets,
        MaterialFallbackPolicies = MaterialFallbackPolicies,
        Name = Name,
    };
}
