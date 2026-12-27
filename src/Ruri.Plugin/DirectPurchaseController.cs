using System;
using System.Threading.Tasks;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri;

internal sealed class DirectPurchaseController
{
    private readonly PluginOperationController _operations;
    private readonly IExternalPurchaseService _purchase;

    public DirectPurchaseController(
        PluginOperationController operations,
        IExternalPurchaseService purchase)
    {
        _operations = operations ?? throw new ArgumentNullException(nameof(operations));
        _purchase = purchase ?? throw new ArgumentNullException(nameof(purchase));
    }

    public DirectPurchaseStartResult TryStart(
        ItemCatalogEntry? item,
        int quantity,
        bool hq,
        int maxUnitPrice,
        Action<ExternalRunResult> completed)
    {
        ArgumentNullException.ThrowIfNull(completed);

        if (item == null)
            return DirectPurchaseStartResult.Failure("请先选择一个物品。");
        if (quantity is < 1 or > 999_999)
            return DirectPurchaseStartResult.Failure("购买数量必须介于 1 到 999999。");
        if (maxUnitPrice < 0)
            return DirectPurchaseStartResult.Failure("交易板最高单价不能小于 0。");

        return _operations.TryStart(
                "direct market purchase",
                async cancellationToken =>
                {
                    // The UI clears its "purchasing" state in the callback, so it must run for
                    // every outcome, including exceptions and cancellation, never only on success.
                    ExternalRunResult result;
                    try
                    {
                        result = await _purchase.ExecutePurchaseAsync(
                                item.ItemId,
                                quantity,
                                MaterialSourceType.MarketBoard,
                                hq,
                                maxUnitPrice,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        result = ExternalRunResult.Cancelled("购买已取消；如已派发请核对背包。");
                    }
                    catch (Exception ex)
                    {
                        result = ExternalRunResult.Indeterminate(
                            $"购买状态未知：{ex.GetType().Name}: {ex.Message}；请核对背包。");
                    }

                    completed(result);
                })
            ? DirectPurchaseStartResult.Success()
            : DirectPurchaseStartResult.Failure(
                $"无法启动购买：{_operations.ActiveOperationName ?? "插件正在关闭"} 正在运行。");
    }
}

internal readonly record struct DirectPurchaseStartResult(
    bool Started,
    string? ErrorMessage)
{
    public static DirectPurchaseStartResult Success() => new(true, null);

    public static DirectPurchaseStartResult Failure(string errorMessage)
        => new(false, errorMessage);
}
