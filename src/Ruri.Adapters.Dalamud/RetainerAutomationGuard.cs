using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Keeps other plugins out of the retainer windows while ruri uses them.
/// <list type="bullet">
/// <item>Omni Toolbox's 自动雇员 and AutoRetainer report when they are working: ruri waits for them.</item>
/// <item>DailyRoutines' AutoRetainerWork takes the list over when it opens and rewrites the price of every
/// new listing. Since DailyRoutines 2.3.4 its state cannot be read, so the module is unloaded for the run
/// (<c>affectConfig=false</c>: the saved setting stays) and loaded again afterwards.</item>
/// </list>
/// <see cref="Hold"/>, <see cref="Release"/> and <see cref="IsBusy"/> run on the framework thread.
/// </summary>
public sealed class RetainerAutomationGuard
{
    internal const string DailyRoutinesModule = "AutoRetainerWork";
    internal const string OmniStatusName = "OmniToolbox.AutoRetainer.GetStatus";
    private const string AutoRetainerBusyName = "AutoRetainer.PluginState.IsBusy";
    private const long OmniRefreshMilliseconds = 500;

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IPluginLog _log;
    private readonly OmniToolboxIpcClient _omni;
    private int _holds;
    private bool _unloaded;
    private volatile bool _omniBusy;
    private int _omniReading;
    private long _omniReadAt = long.MinValue / 2;

    public RetainerAutomationGuard(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _omni = new OmniToolboxIpcClient(pluginInterface);
    }

    /// <summary>Another plugin is working with the retainers right now.</summary>
    public bool IsBusy
    {
        get
        {
            RefreshOmni();
            if (_omniBusy)
                return true;
            try
            {
                return _pluginInterface.GetIpcSubscriber<bool>(AutoRetainerBusyName).InvokeFunc();
            }
            catch
            {
                // AutoRetainer not loaded: it does not compete for the retainers.
                return false;
            }
        }
    }

    /// <summary>Call before the retainer list opens; every call needs one <see cref="Release"/>.</summary>
    public void Hold()
    {
        if (_holds++ > 0)
            return;
        try
        {
            var isEnabled = _pluginInterface.GetIpcSubscriber<string, bool?>(DailyRoutinesMarketBoardSilencer.IsModuleEnabledName);
            var unload = _pluginInterface.GetIpcSubscriber<string, bool, bool, bool>(DailyRoutinesMarketBoardSilencer.UnloadModuleName);
            if (!isEnabled.HasFunction || !unload.HasFunction || isEnabled.InvokeFunc(DailyRoutinesModule) != true)
                return;
            _unloaded = unload.InvokeFunc(DailyRoutinesModule, false, false);
            if (_unloaded)
                _log.Information("[RetainerGuard] 用雇员期间临时关闭 DailyRoutines 的自动雇员作业，结束后会重新打开。");
            else
                _log.Warning("[RetainerGuard] DailyRoutines refused to unload AutoRetainerWork.");
        }
        catch (Exception ex)
        {
            // Not installed, or an unknown version: listings are read back before they stay up.
            _log.Information($"[RetainerGuard] DailyRoutines not paused: {ex.Message}");
        }
    }

    public void Release()
    {
        if (_holds == 0 || --_holds > 0)
            return;
        Restore();
    }

    /// <summary>Turns everything back on, whoever still holds it (plugin unload).</summary>
    public void Restore()
    {
        _holds = 0;
        // Market modules a failed price question turned off.
        DailyRoutinesMarketBoardSilencer.RestoreAll(_pluginInterface, _log);
        if (!_unloaded)
            return;
        _unloaded = false;
        try
        {
            var load = _pluginInterface.GetIpcSubscriber<string, bool, bool>(DailyRoutinesMarketBoardSilencer.LoadModuleName);
            if (!load.HasFunction || !load.InvokeFunc(DailyRoutinesModule, false))
                _log.Warning("[RetainerGuard] DailyRoutines 的自动雇员作业没能重新打开，请手动打开。");
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerGuard] Could not load AutoRetainerWork again: {ex.Message}");
        }
    }

    private void RefreshOmni()
    {
        var now = Environment.TickCount64;
        if (now - _omniReadAt < OmniRefreshMilliseconds || Interlocked.CompareExchange(ref _omniReading, 1, 0) != 0)
            return;
        _omniReadAt = now;
        _ = ReadOmniAsync();
    }

    private async Task ReadOmniAsync()
    {
        try
        {
            _omniBusy = _omni.TryGate(OmniStatusName, out var gate, out _)
                        && OmniJson.Bool(await _omni.InvokeAsync(() => gate!.InvokeFunc()).ConfigureAwait(false), "busy") == true;
        }
        catch
        {
            _omniBusy = false;
        }
        finally
        {
            Volatile.Write(ref _omniReading, 0);
        }
    }
}
