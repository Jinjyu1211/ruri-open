using System;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Observes the current CN ClientStructs entry points; never sends, blocks or edits a packet.
/// If either observation hook is unavailable, automatic query recovery is disabled.
/// </summary>
public sealed unsafe class DalamudMarketRequestObserver : IMarketRequestObserver, IDisposable
{
    private readonly MarketRequestObservationState _state = new();
    private readonly Func<ulong> _readContext;
    private readonly IPluginLog _log;
    private Hook<InfoProxyItemSearch.Delegates.ProcessRequestResult>? _queryHook;
    private Hook<InfoProxyItemSearch.Delegates.SendPurchaseRequestPacket>? _purchaseHook;
    private bool _disposed;
    private bool _faulted;
    // Diagnostics only: summarise rejected queries (any plugin's) at most every 10 s so the log
    // shows which item another source keeps querying while the server rate-limits.
    private static readonly TimeSpan RejectionSummaryInterval = TimeSpan.FromSeconds(10);
    private long _rejectionSummaryStartedAt;
    private int _rejectionCount;
    private uint _lastRejectedItemId;

    public DalamudMarketRequestObserver(IGameInteropProvider interop, Func<ulong> readContext, IPluginLog log)
    {
        _readContext = readContext;
        _log = log;
        try
        {
            var queryAddress = InfoProxyItemSearch.Addresses.ProcessRequestResult.Value;
            var purchaseAddress = InfoProxyItemSearch.Addresses.SendPurchaseRequestPacket.Value;
            if (queryAddress == 0 || purchaseAddress == 0)
                throw new InvalidOperationException("找不到国服交易板数据的内存地址。");
            _queryHook = interop.HookFromAddress<InfoProxyItemSearch.Delegates.ProcessRequestResult>(
                queryAddress, ObserveQueryResult);
            _purchaseHook = interop.HookFromAddress<InfoProxyItemSearch.Delegates.SendPurchaseRequestPacket>(
                purchaseAddress, ObservePurchaseAttempt);
            _queryHook.Enable();
            _purchaseHook.Enable();
            _state.SetContext(_readContext());
            _state.SetAvailable(true);
            _log.Information("[MarketObservation] 查询结果和成交请求观察已启用；仅允许有证据的查询失败恢复。");
        }
        catch (Exception ex)
        {
            Dispose();
            _log.Warning(ex, "[MarketObservation] 请求观察不可用；禁用市场自动重试，保留安全停止。");
        }
    }

    public MarketRequestObservation Read()
    {
        if (!_disposed)
            Observe(() => _state.SetContext(_readContext()));
        return _state.Read();
    }

    private void ObserveQueryResult(InfoProxyItemSearch* proxy, byte resultCount, int errorCode)
    {
        // Observe before forwarding: provider callbacks can change SearchItemId or start another query.
        var itemId = proxy == null ? 0 : proxy->SearchItemId;
        Observe(() =>
        {
            _state.SetContext(_readContext());
            _state.RecordResult(itemId, resultCount, errorCode);
            if (resultCount == 0 && errorCode != 0)
                SummariseRejection(itemId, errorCode);
        });
        _queryHook!.Original(proxy, resultCount, errorCode);
    }

    private bool ObservePurchaseAttempt(InfoProxyItemSearch* proxy)
    {
        Observe(_state.RecordPurchaseAttempt); // Count BEFORE forwarding, including throws/false returns.
        return _purchaseHook!.Original(proxy);
    }

    private void SummariseRejection(uint itemId, int errorCode)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        _rejectionCount++;
        _lastRejectedItemId = itemId;
        if (_rejectionSummaryStartedAt != 0
            && System.Diagnostics.Stopwatch.GetElapsedTime(_rejectionSummaryStartedAt, now) < RejectionSummaryInterval)
            return;
        _log.Warning(
            $"[MarketObservation] 交易板查询被服务器拒绝：Error=0x{errorCode:X8}, ItemId={_lastRejectedItemId}, "
            + $"近 {RejectionSummaryInterval.TotalSeconds:0} 秒内 {_rejectionCount} 次（包括其他插件或手动发起的查询）。");
        _rejectionSummaryStartedAt = now;
        _rejectionCount = 0;
    }

    private void Observe(Action record)
    {
        if (_faulted || _disposed) return;
        try { record(); }
        catch (Exception ex)
        {
            _faulted = true;
            _state.SetAvailable(false);
            _log.Warning(ex, "[MarketObservation] 观察中断；本轮不得自动重试。");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _state.SetAvailable(false);
        _queryHook?.Dispose();
        _purchaseHook?.Dispose();
    }
}
