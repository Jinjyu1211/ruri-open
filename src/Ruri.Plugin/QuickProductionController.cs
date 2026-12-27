using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Modes;
using Ruri.Core.Models;

namespace Ruri;

internal sealed class QuickProductionController
{
    private readonly PluginOperationController _operations;

    public QuickProductionController(PluginOperationController operations)
    {
        _operations = operations ?? throw new ArgumentNullException(nameof(operations));
    }

    public QuickProductionStartResult TryStart(
        ItemCatalogEntry? item,
        int quantity,
        bool targetInventory,
        bool hq,
        bool collectable,
        uint? preferredRecipeId,
        bool dataReady,
        string? dataError,
        Func<OrderImport, CancellationToken, Task> execute,
        OrderSourceIntent sourceIntent = OrderSourceIntent.Automatic,
        string? fishingPresetName = null)
    {
        ArgumentNullException.ThrowIfNull(execute);

        if (item == null)
            return QuickProductionStartResult.Failure("请先选择一个物品。");
        if (!item.HasAutomatedSource)
            return QuickProductionStartResult.Failure($"{item.Name} 没有可用的自动制作或采集来源。");
        if (quantity is < 1 or > 999_999)
            return QuickProductionStartResult.Failure("生产数量必须介于 1 到 999999。");
        if (!dataReady)
            return QuickProductionStartResult.Failure(dataError ?? "配方和物品数据尚未就绪。");
        if (!Enum.IsDefined(sourceIntent))
            return QuickProductionStartResult.Failure("选择的材料来源无效。");
        if (!QuickSourceSelectionPolicy.CanUse(sourceIntent, item))
        {
            return QuickProductionStartResult.Failure($"{item.Name} 不支持选择的材料来源。");
        }

        var usesGathering = sourceIntent is OrderSourceIntent.Gather or OrderSourceIntent.Fisher
            || sourceIntent == OrderSourceIntent.Automatic && !item.IsCraftable && item.IsGatherable;
        if (usesGathering && hq)
            return QuickProductionStartResult.Failure("采集来源无法保证 HQ 结果。");
        if (usesGathering && collectable && !item.IsCollectable)
            return QuickProductionStartResult.Failure("该物品不是当前客户端数据中的收藏品采集物。");
        if (collectable && targetInventory)
            return QuickProductionStartResult.Failure("收藏品不支持“补到库存总量”模式。");

        var request = new OrderImport
        {
            Name = item.Name,
            ItemId = item.ItemId,
            Quantity = quantity,
            Hq = hq,
            Collectable = collectable,
            QuickSynth = false,
            SkipIfEnough = targetInventory,
            PreferredRecipeId = preferredRecipeId,
            SourceIntent = sourceIntent,
            FishingPresetName = fishingPresetName,
        };

        return _operations.TryStart(
                "direct production",
                cancellationToken => execute(request, cancellationToken))
            ? QuickProductionStartResult.Success(request)
            : QuickProductionStartResult.Failure(
                $"无法启动：{_operations.ActiveOperationName ?? "插件正在关闭"}。");
    }
}

internal readonly record struct QuickProductionStartResult(
    bool Started,
    OrderImport? Request,
    string? ErrorMessage)
{
    public static QuickProductionStartResult Success(OrderImport request)
        => new(true, request, null);

    public static QuickProductionStartResult Failure(string errorMessage)
        => new(false, null, errorMessage);
}

internal enum ExecutionEntryPoint
{
    ConfiguredMode,
    QuickOrder,
}

internal static class ExecutionModeRouting
{
    public static OperationMode Resolve(
        ExecutionEntryPoint entryPoint,
        OperationMode configuredMode)
        => entryPoint == ExecutionEntryPoint.QuickOrder
            ? OperationMode.Orders
            : configuredMode;
}

internal static class QuickSourceSelectionPolicy
{
    public static OrderSourceIntent GetDefault(ItemCatalogEntry item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.IsFish)
            return OrderSourceIntent.Fisher;
        if (item.IsGatherable && !item.IsCraftable)
            return OrderSourceIntent.Gather;
        return OrderSourceIntent.Automatic;
    }

    public static bool CanUse(OrderSourceIntent source, ItemCatalogEntry item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return source == OrderSourceIntent.Automatic
            || source == OrderSourceIntent.Craft && item.IsCraftable
            || source == OrderSourceIntent.Gather && item.IsGatherable && !item.IsFish
            || source == OrderSourceIntent.Fisher && item.IsFish
            || source == OrderSourceIntent.Purchase;
    }
}
