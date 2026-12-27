using System;
using System.Threading;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Automatic trade assistant that can auto-accept trade requests and auto-confirm trades.
/// </summary>
public sealed class AutoTradeAssistant : IDisposable
{
    private readonly IFramework _framework;
    private readonly ICondition _condition;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;
    // Flags are plain volatile booleans: the UI, remote commands and the framework update all
    // read them, and a blocking semaphore here could stall the UI or the framework thread
    // (SemaphoreSlim.Wait() without a timeout) and threw ObjectDisposedException after unload.
    private readonly object _settingsSync = new();
    private volatile bool _autoAcceptEnabled;
    private volatile bool _autoConfirmEnabled;
    private volatile bool _disposed;
    private int _updateActive;
    private DateTime _lastAcceptAttempt;
    private DateTime _lastConfirmAttempt;

    public AutoTradeAssistant(
        IFramework framework,
        ICondition condition,
        IGameGui gameGui,
        IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));

        _framework.Update += OnFrameworkUpdate;
    }

    /// <summary>Enable or disable auto-accept of incoming trade requests.</summary>
    public bool AutoAcceptEnabled
    {
        get => _autoAcceptEnabled;
        set
        {
            lock (_settingsSync)
            {
                if (_autoAcceptEnabled == value)
                    return;
                _autoAcceptEnabled = value;
            }
            _log.Information($"[AutoTrade] Auto-accept trade requests: {(value ? "enabled" : "disabled")}");
        }
    }

    /// <summary>Enable or disable auto-confirm of trades when partner locks in.</summary>
    public bool AutoConfirmEnabled
    {
        get => _autoConfirmEnabled;
        set
        {
            lock (_settingsSync)
            {
                if (_autoConfirmEnabled == value)
                    return;
                _autoConfirmEnabled = value;
            }
            _log.Information($"[AutoTrade] Auto-confirm trade: {(value ? "enabled" : "disabled")}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _framework.Update -= OnFrameworkUpdate;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (_disposed)
            return;

        // Non-blocking re-entrancy guard (a game callback fired from here must never
        // re-enter the handler); never waits.
        if (Interlocked.Exchange(ref _updateActive, 1) != 0)
            return;

        try
        {
            if (_autoAcceptEnabled)
                TryAutoAcceptTrade();

            if (_autoConfirmEnabled && _condition[ConditionFlag.TradeOpen])
                TryAutoConfirmTrade();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[AutoTrade] Framework update error.");
        }
        finally
        {
            Volatile.Write(ref _updateActive, 0);
        }
    }

    private unsafe void TryAutoAcceptTrade()
    {
        // Throttle: don't spam accept attempts. Checked before the addon lookup (both checks
        // only return early); the attempt time is still stamped only when the request is visible.
        var now = MonotonicClock.UtcNow;
        if (now - _lastAcceptAttempt < TimeSpan.FromMilliseconds(500))
            return;

        // Check if there's a pending trade request (TradeMultiple addon visible)
        var tradeRequest = _gameGui.GetAddonByName<AtkUnitBase>("TradeMultiple", 1);
        if (tradeRequest == null || !tradeRequest->IsVisible || !tradeRequest->IsReady)
            return;
        _lastAcceptAttempt = now;

        try
        {
            // Click the accept button (callback with type 0)
            var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
            tradeRequest->FireCallback(1, &value, true);
            _log.Information("[AutoTrade] Auto-accepted trade request.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[AutoTrade] Failed to auto-accept trade request.");
        }
    }

    private unsafe void TryAutoConfirmTrade()
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
            return;

        // Check if partner has locked in their trade
        var partnerState = manager->TradeRemoteState;
        if (partnerState is not (TradeState.LockedIn or TradeState.WaitingForConfirmation))
            return;

        // Throttle
        var now = MonotonicClock.UtcNow;
        if (now - _lastConfirmAttempt < TimeSpan.FromMilliseconds(500))
            return;
        _lastConfirmAttempt = now;

        try
        {
            var trade = _gameGui.GetAddonByName<AtkUnitBase>("Trade", 1);
            if (trade == null || !trade->IsVisible || !trade->IsReady)
                return;

            // Click the "Lock In" button (callback type 3)
            var values = stackalloc AtkValue[2];
            values[0] = new AtkValue { Type = AtkValueType.Int, Int = 3 };
            values[1] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
            trade->FireCallback(2, values, true);
            _log.Information("[AutoTrade] Auto-confirmed trade (partner locked in).");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[AutoTrade] Failed to auto-confirm trade.");
        }
    }
}
