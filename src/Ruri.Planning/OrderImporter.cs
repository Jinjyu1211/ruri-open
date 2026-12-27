using System;
using System.Collections.Generic;
using System.Text.Json;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Planning;

/// <summary>
/// Imports orders from Lisbeth-compatible JSON format.
/// Supports both single object and array formats.
/// </summary>
public sealed class OrderImporter
{
    private static readonly HashSet<string> KnownPropertyNames = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "Name", "ItemId", "Quantity", "HQ", "Collectable", "QuickSynth",
        "SkipIfEnough", "ProductionMode", "RecipeId", "Enabled", "SourceIntent", "FishingPresetName", "ClassJobId", "MaterialSources", "MaterialQualities", "FreshGatherMaterials", "FreshMaterials", "MaxUnitPrice", "MaterialMaxUnitPrices",
        "MaterialMarketTargets", "MaterialFallbacks", "Id", "Group", "Item", "Amount", "Type", "Food", "Medicine", "Manual",
        "Macro", "IsPrimary", "AmountMode", "LeveId", "FishingExpeditionSpotId",
        "FishingExpeditionBaitId", "UseSnagging", "UseFishEyes",
        "FishingExpeditionWeatherPatterns", "FishingExpeditionStartHour",
        "FishingExpeditionEndHour", "HooksetOption", "OriginalAmount",
        "ConditionalLevel", "ConditionalJob", "IsSideOrder", "FishingExpeditionMode",
        "UseChum", "SkipFinalItem", "IconId",
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };
    private readonly AmountMode _defaultAmountMode;

    public OrderImporter(AmountMode defaultAmountMode = AmountMode.Absolute)
    {
        if (defaultAmountMode is not (AmountMode.Restock or AmountMode.Absolute))
            throw new ArgumentOutOfRangeException(nameof(defaultAmountMode));
        _defaultAmountMode = defaultAmountMode;
    }

    /// <summary>
    /// Import orders from a JSON string.
    /// Accepts either a single order object or an array of orders.
    /// </summary>
    public ImportResult ImportFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return ImportResult.Failure("订单内容为空");

        try
        {
            var imports = DeserializeOrders(json);
            if (imports.Count == 0)
                return ImportResult.Failure("订单列表为空");

            var orders = new List<Order>();
            var errors = new List<string>();
            var skippedDisabledCount = 0;

            foreach (var import in imports)
            {
                if (!import.Enabled)
                {
                    skippedDisabledCount++;
                    continue;
                }

                if (import.ItemId == 0)
                {
                    errors.Add($"订单「{import.Name}」的物品 ID 为 0，已跳过");
                    continue;
                }

                if (import.Quantity <= 0)
                {
                    errors.Add($"订单「{import.Name}」（物品 {import.ItemId}）数量为 {import.Quantity}，已跳过");
                    continue;
                }

                orders.Add(import.ToOrder());
            }

            orders = MergeCompatibleOrders(orders);

            if (orders.Count == 0 && errors.Count == 0)
            {
                return new ImportResult
                {
                    Success = false,
                    ErrorMessage = "没有启用的订单",
                    SkippedDisabledCount = skippedDisabledCount,
                };
            }

            return new ImportResult
            {
                Success = orders.Count > 0 && errors.Count == 0,
                Orders = orders,
                Errors = errors,
                ErrorMessage = errors.Count == 0 ? null : string.Join("; ", errors),
                SkippedDisabledCount = skippedDisabledCount,
            };
        }
        catch (JsonException ex)
        {
            return ImportResult.Failure($"订单格式错误：{ex.Message}");
        }
        catch (Exception ex)
        {
            return ImportResult.Failure($"导入出错：{ex.Message}");
        }
    }

    private List<OrderImport> DeserializeOrders(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        var imports = new List<OrderImport>();
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in document.RootElement.EnumerateArray())
                imports.Add(DeserializeOrder(element));
        }
        else
        {
            imports.Add(DeserializeOrder(document.RootElement));
        }

        return imports;
    }

    private OrderImport DeserializeOrder(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException("每个订单都必须是 JSON 对象");

        var enabled = true;
        var hasEnabled = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, "Enabled", StringComparison.OrdinalIgnoreCase))
                continue;

            if (hasEnabled)
                throw new JsonException($"订单字段“{property.Name}”重复");

            hasEnabled = true;
            enabled = ReadBoolean(property.Value, "Enabled");
        }

        // Disabled Lisbeth rows are inert. Do not reject an unused row because one of its
        // other legacy fields is stale or no longer supported.
        if (!enabled)
            return new OrderImport { Enabled = false };

        ValidatePropertyNames(element);
        ValidateUnsupportedLegacyOptions(element);

        var import = element.Deserialize<OrderImport>(JsonOptions)
            ?? throw new JsonException("无法解析订单内容");

        var hq = import.Hq;
        var collectable = import.Collectable;
        var quickSynth = import.QuickSynth;
        if (import.ProductionMode is { } productionMode)
        {
            if (!Enum.IsDefined(productionMode))
                throw new JsonException($"字段 ProductionMode 的值 {(int)productionMode} 不认识");
            if ((hq && productionMode != ProductionMode.ForceHq)
                || (collectable && productionMode != ProductionMode.Collectable)
                || (quickSynth && productionMode != ProductionMode.QuickSynth))
            {
                throw new JsonException(
                    "字段 ProductionMode 和 HQ / Collectable / QuickSynth 互相矛盾。");
            }

            hq = productionMode == ProductionMode.ForceHq;
            collectable = productionMode == ProductionMode.Collectable;
            quickSynth = productionMode == ProductionMode.QuickSynth;
        }
        var resolvedProductionMode = quickSynth
            ? ProductionMode.QuickSynth
            : collectable
                ? ProductionMode.Collectable
                : hq
                    ? ProductionMode.ForceHq
                    : ProductionMode.Normal;

        var itemId = import.ItemId;
        var hasCurrentItemId = TryGetProperty(element, "ItemId", out _);
        var hasLegacyItem = TryGetProperty(element, "Item", out var legacyItem);
        if (!hasCurrentItemId && hasLegacyItem)
        {
            itemId = ReadUInt32(legacyItem, "Item");
        }

        var quantity = import.Quantity;
        var hasCurrentQuantity = TryGetProperty(element, "Quantity", out _);
        var hasLegacyAmount = TryGetProperty(element, "Amount", out var legacyAmount);
        if (!hasCurrentQuantity && hasLegacyAmount)
        {
            quantity = ReadInt32(legacyAmount, "Amount");
        }

        var usesLegacyAliases = (!hasCurrentItemId && hasLegacyItem)
            || (!hasCurrentQuantity && hasLegacyAmount);

        var skipIfEnough = import.SkipIfEnough;
        var hasCurrentAmountSemantics = TryGetProperty(element, "SkipIfEnough", out _);
        var hasLegacyAmountMode = TryGetProperty(element, "AmountMode", out var amountMode);
        if (!hasCurrentAmountSemantics && hasLegacyAmountMode)
        {
            skipIfEnough = ParseLegacyAmountMode(amountMode);
        }
        else if (usesLegacyAliases && !hasCurrentAmountSemantics)
        {
            throw new JsonException(
                "旧格式订单必须写明 AmountMode（Restock 或 Absolute）");
        }

        var hasCurrentSourceIntent = TryGetProperty(element, "SourceIntent", out _);
        var hasCurrentClassJobId = TryGetProperty(element, "ClassJobId", out _);
        var hasLegacySourceType = TryGetProperty(element, "Type", out var sourceType);
        if (hasCurrentSourceIntent && hasLegacySourceType)
        {
            throw new JsonException(
                "SourceIntent 和旧字段 Type 不能同时写");
        }
        if (hasCurrentClassJobId && hasLegacySourceType)
        {
            throw new JsonException(
                "ClassJobId 和旧字段 Type 不能同时写");
        }
        if (usesLegacyAliases && !hasCurrentSourceIntent && !hasLegacySourceType)
        {
            throw new JsonException(
                "旧格式订单必须写明 Type");
        }

        var sourceIntent = import.SourceIntent;
        var preferredClassJobId = import.PreferredClassJobId;
        if (hasLegacySourceType)
            (sourceIntent, preferredClassJobId) = ParseLegacySourceType(sourceType);

        if (!Enum.IsDefined(sourceIntent))
            throw new JsonException($"字段 SourceIntent 的值 {(int)sourceIntent} 不认识");
        if (preferredClassJobId.HasValue
            && (sourceIntent != OrderSourceIntent.Craft
                || preferredClassJobId.Value is < 8 or > 15))
        {
            throw new JsonException(
                "字段 ClassJobId 只能是制作职业 8 到 15");
        }
        if (collectable && skipIfEnough)
        {
            throw new JsonException(
                "收藏品订单不能用“补到目标数量”");
        }
        if (import.MaxUnitPrice < 0)
            throw new JsonException("字段 MaxUnitPrice（单价上限）不能是负数");
        foreach (var (materialItemId, unitPrice) in import.MaterialMaxUnitPrices)
        {
            if (materialItemId == 0)
                throw new JsonException("字段 MaterialMaxUnitPrices 里不能有物品 ID 0");
            if (unitPrice <= 0)
                throw new JsonException(
                    $"字段 MaterialMaxUnitPrices 里物品 {materialItemId} 的单价必须大于 0");
        }
        foreach (var (materialItemId, materialSource) in import.MaterialSourceOverrides)
        {
            if (materialItemId == 0)
                throw new JsonException("字段 MaterialSources 里不能有物品 ID 0");
            if (materialSource is not (MaterialSourceType.Unknown
                or MaterialSourceType.Craft
                or MaterialSourceType.GatherThenCraft
                or MaterialSourceType.Gather
                or MaterialSourceType.Vendor
                or MaterialSourceType.MarketBoard))
            {
                throw new JsonException(
                    $"字段 MaterialSources 里物品 {materialItemId} 的来源 {(int)materialSource} 不支持");
            }
        }
        foreach (var materialItemId in import.MaterialQualityOverrides.Keys)
        {
            if (materialItemId == 0)
                throw new JsonException("字段 MaterialQualities 里不能有物品 ID 0");
        }
        foreach (var (materialItemId, policy) in import.MaterialFallbackPolicies)
        {
            if (materialItemId == 0)
                throw new JsonException("字段 MaterialFallbacks 里不能有物品 ID 0");
            if (policy.AllowNqMarketPurchase && !policy.NqQualityProven)
                throw new JsonException(
                    $"字段 MaterialFallbacks 里物品 {materialItemId} 允许用 NQ，但没有品质依据");
            if (policy.AllowGather
                && policy.GatheringKind is not (GatheringSourceKind.Land or GatheringSourceKind.Fisher))
            {
                throw new JsonException(
                    $"字段 MaterialFallbacks 里物品 {materialItemId} 没有有效的采集方式");
            }
            if (policy.NqMarketTarget is { } target
                && (target.ItemId != materialItemId || target.Hq))
            {
                throw new JsonException(
                    $"字段 MaterialFallbacks 里物品 {materialItemId} 的 NQ 数量无效");
            }
        }
        if (sourceIntent is OrderSourceIntent.Gather or OrderSourceIntent.Fisher)
        {
            if (hq || collectable)
            {
                throw new JsonException(
                    $"来源 {sourceIntent} 保证不了 HQ 或收藏品");
            }
            if (quickSynth || import.PreferredRecipeId.HasValue)
            {
                throw new JsonException(
                    $"来源 {sourceIntent} 不能用简易制作或指定配方");
            }
        }

        return import with
        {
            Enabled = true,
            ItemId = itemId,
            Quantity = quantity,
            Hq = hq,
            Collectable = collectable,
            QuickSynth = quickSynth,
            SkipIfEnough = skipIfEnough,
            ProductionMode = resolvedProductionMode,
            AmountMode = skipIfEnough ? AmountMode.Restock : AmountMode.Absolute,
            SourceIntent = sourceIntent,
            PreferredClassJobId = preferredClassJobId,
        };
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static void ValidatePropertyNames(JsonElement element)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (!KnownPropertyNames.Contains(property.Name))
                throw new JsonException($"订单字段“{property.Name}”不认识");
            if (!seen.Add(property.Name))
                throw new JsonException($"订单字段“{property.Name}”重复");
        }
    }

    private static uint ReadUInt32(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetUInt32(out var value))
            return value;

        throw new JsonException($"字段 {propertyName} 必须是非负整数");
    }

    private static int ReadInt32(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value))
            return value;

        throw new JsonException($"字段 {propertyName} 必须是整数");
    }

    private static bool ReadBoolean(JsonElement element, string propertyName)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return element.GetBoolean();

        throw new JsonException($"字段 {propertyName} 必须是 true 或 false");
    }

    private static void ValidateUnsupportedLegacyOptions(JsonElement element)
    {
        RejectNonDefault(element, "Food");
        RejectNonDefault(element, "Medicine");
        RejectNonDefault(element, "Manual");
        RejectNonDefault(element, "Macro");
        RejectNonDefault(element, "OriginalAmount");
        RejectNonDefault(element, "ConditionalLevel");
        RejectNonDefault(element, "ConditionalJob", "Adventurer");
        RejectNonDefault(element, "IsSideOrder");
        RejectNonDefault(element, "SkipFinalItem");
        RejectNonDefault(element, "LeveId");
        RejectNonDefault(element, "FishingExpeditionSpotId");
        RejectNonDefault(element, "FishingExpeditionBaitId");
        RejectNonDefault(element, "UseSnagging");
        RejectNonDefault(element, "UseFishEyes");
        RejectNonDefault(element, "FishingExpeditionWeatherPatterns");
        RejectNonDefault(element, "FishingExpeditionStartHour");
        RejectNonDefault(element, "FishingExpeditionEndHour");
        RejectNonDefault(element, "HooksetOption", "Alternate");
        RejectNonDefault(element, "FishingExpeditionMode", "None");
        RejectNonDefault(element, "UseChum");

        if (TryGetProperty(element, "IsPrimary", out var isPrimary)
            && !ReadBoolean(isPrimary, "IsPrimary"))
        {
            throw new JsonException(
                "旧字段 IsPrimary=false（子订单）不支持");
        }
    }

    private static void RejectNonDefault(
        JsonElement element,
        string propertyName,
        string? defaultString = null)
    {
        if (!TryGetProperty(element, propertyName, out var value))
            return;

        var isDefault = value.ValueKind switch
        {
            JsonValueKind.Null => true,
            JsonValueKind.False => true,
            JsonValueKind.Number => value.TryGetInt64(out var number) && number == 0,
            JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString())
                || defaultString != null
                && string.Equals(value.GetString(), defaultString, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        if (!isDefault)
        {
            throw new JsonException(
                $"旧字段 {propertyName} 不是默认值，暂不支持");
        }
    }

    private bool ParseLegacyAmountMode(JsonElement element)
    {
        // Llama orders resolve Default from a runtime setting that this plugin does not own.
        // Guessing would silently change the requested quantity semantics.
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString()?.Trim() switch
            {
                string mode when mode.Equals("Restock", StringComparison.OrdinalIgnoreCase) => true,
                string mode when mode.Equals("Absolute", StringComparison.OrdinalIgnoreCase) => false,
                string mode when mode.Equals("Default", StringComparison.OrdinalIgnoreCase)
                    => _defaultAmountMode == AmountMode.Restock,
                _ => throw new JsonException("字段 AmountMode 只能是 Restock 或 Absolute"),
            };
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var numericMode))
        {
            return numericMode switch
            {
                0 => _defaultAmountMode == AmountMode.Restock,
                1 => true,
                2 => false,
                _ => throw new JsonException("字段 AmountMode 只能是 1（Restock）或 2（Absolute）"),
            };
        }

        throw new JsonException("字段 AmountMode 必须是文字或数字");
    }

    private static (OrderSourceIntent Intent, uint? ClassJobId) ParseLegacySourceType(
        JsonElement element)
    {
        string sourceType;
        if (element.ValueKind == JsonValueKind.String)
        {
            sourceType = element.GetString()?.Trim() ?? string.Empty;
        }
        else if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var numericType))
        {
            sourceType = numericType switch
            {
                0 => "None",
                1 => "Purchase",
                2 => "Gather",
                3 => "Grind",
                4 => "Fisher",
                5 => "Carpenter",
                6 => "Blacksmith",
                7 => "Armorer",
                8 => "Goldsmith",
                9 => "Leatherworker",
                10 => "Weaver",
                11 => "Alchemist",
                12 => "Culinarian",
                13 => "Desynthesize",
                14 => "RetainerRefresh",
                15 => "Exchange",
                16 => "Retainer",
                17 => "GatherMasterpiece",
                18 => "CraftMasterpiece",
                19 => "Leve",
                20 => "FishingExpedition",
                21 => "ResourceApproval",
                22 => "Any",
                23 => "TomestoneExchange",
                _ => throw new JsonException($"字段 Type 的值 {numericType} 不认识"),
            };
        }
        else
        {
            throw new JsonException("字段 Type 必须是文字或数字");
        }

        if (sourceType.Equals("Craft", StringComparison.OrdinalIgnoreCase))
            return (OrderSourceIntent.Craft, null);
        if (sourceType.Equals("Gather", StringComparison.OrdinalIgnoreCase))
            return (OrderSourceIntent.Gather, null);
        if (sourceType.Equals("Fisher", StringComparison.OrdinalIgnoreCase))
            return (OrderSourceIntent.Fisher, null);

        var classJobId = sourceType.ToLowerInvariant() switch
        {
            "carpenter" => 8u,
            "blacksmith" => 9u,
            "armorer" => 10u,
            "goldsmith" => 11u,
            "leatherworker" => 12u,
            "weaver" => 13u,
            "alchemist" => 14u,
            "culinarian" => 15u,
            _ => 0u,
        };
        if (classJobId != 0)
            return (OrderSourceIntent.Craft, classJobId);

        throw new JsonException(
            $"字段 Type 的来源“{sourceType}”暂不支持");
    }
    /// <summary>
    /// Collapses duplicate orders of the same item added across separate sessions/presets
    /// (identical quality/source settings) into one order with the summed quantity, so the
    /// plan shows one aggregated step instead of one per add. Rows that differ in recipe
    /// preference still merge: the first non-null recipe wins. Rows with any material
    /// override stay separate — overrides are deliberate per-row intent.
    /// </summary>
    private static List<Core.Models.Order> MergeCompatibleOrders(List<Core.Models.Order> orders)
    {
        if (orders.Count < 2)
            return orders;

        var merged = new List<Core.Models.Order>(orders.Count);
        foreach (var order in orders)
        {
            var index = merged.FindIndex(existing => IsMergeable(existing, order));
            if (index < 0)
            {
                merged.Add(order);
                continue;
            }

            var existing = merged[index];
            merged[index] = existing with
            {
                Quantity = checked(existing.Quantity + order.Quantity),
                PreferredRecipeId = existing.PreferredRecipeId ?? order.PreferredRecipeId,
            };
        }

        return merged;
    }

    private static bool IsMergeable(Core.Models.Order a, Core.Models.Order b)
        => a.ItemId == b.ItemId
           && a.Hq == b.Hq
           && a.Collectable == b.Collectable
           && a.QuickSynth == b.QuickSynth
           && a.SourceIntent == b.SourceIntent
           && a.SkipIfEnough == b.SkipIfEnough
           && a.PreferredClassJobId == b.PreferredClassJobId
           && string.Equals(a.FishingPresetName, b.FishingPresetName, StringComparison.Ordinal)
           && a.MaxUnitPrice == b.MaxUnitPrice
           && a.FreshMaterials == b.FreshMaterials
           && HasNoMaterialOverrides(a)
           && HasNoMaterialOverrides(b);

    private static bool HasNoMaterialOverrides(Core.Models.Order order)
        => order.MaterialSourceOverrides.Count == 0
           && order.FreshGatherMaterialIds.Count == 0
           && order.MaterialQualityOverrides.Count == 0
           && order.MaterialFallbackPolicies.Count == 0
           && order.MaterialMaxUnitPrices.Count == 0
           && order.MaterialMarketTargets.Count == 0;

}

public sealed class ImportResult
{
    public bool Success { get; init; }
    public List<Order> Orders { get; init; } = [];
    public List<string> Errors { get; init; } = [];
    public string? ErrorMessage { get; init; }
    public int SkippedDisabledCount { get; init; }

    public static ImportResult Failure(string message) => new()
    {
        Success = false,
        ErrorMessage = message,
    };

}
