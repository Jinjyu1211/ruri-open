using System;
using System.Collections.Generic;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud;

/// <summary>Stops a known third-party source of market-board queries while Ruri buys.</summary>
public interface IMarketQueryNoiseSilencer
{
    /// <summary>Turns the source off if it is on. Returns a description of what was done, or null.</summary>
    string? TrySilence();

    /// <summary>Turns back on whatever <see cref="TrySilence"/> turned off.</summary>
    void Restore();
}

/// <summary>
/// DailyRoutines' AutoRefreshMarketSearchResult re-sends the last market search whenever the
/// server rejects one, so a single 0x70000003 becomes a loop of about one query per second
/// (seen 2026-10-19: item 44139 for minutes), which keeps the rate limit tripped and makes
/// Omni's purchase query fail too. BetterMarketBoard's monitor can poll the board as well.
/// Ruri turns these off itself when that happens. They are unloaded through
/// DailyRoutines' own IPC without touching the saved setting (<c>affectConfig=false</c>) and
/// loaded again on <see cref="Restore"/>. Every call must run on the framework thread.
/// </summary>
public sealed class DailyRoutinesMarketBoardSilencer : IMarketQueryNoiseSilencer
{
    // In escalation order. AutoRefreshMarketSearchResult is the module that loops (seen in the
    // field). BetterMarketBoard is only turned off if the board is still busy after that, because
    // DailyRoutines' AutoRetainerWork looks listing prices up through it.
    internal static readonly string[][] ModuleStages = [["AutoRefreshMarketSearchResult"], ["BetterMarketBoard"]];
    internal const string IsModuleEnabledName = "DailyRoutines.IsModuleEnabled";
    internal const string UnloadModuleName = "DailyRoutines.UnloadModule";
    internal const string LoadModuleName = "DailyRoutines.LoadModule";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IPluginLog _log;
    // Shared by every silencer instance: retainer listing needs these modules back (DailyRoutines'
    // listing price lookup goes through BetterMarketBoard) even though a purchase turned them off.
    private static readonly object _sync = new();
    private static readonly List<string> _silenced = [];

    public DailyRoutinesMarketBoardSilencer(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public string? TrySilence()
    {
        try
        {
            var isEnabled = _pluginInterface.GetIpcSubscriber<string, bool?>(IsModuleEnabledName);
            var unload = _pluginInterface.GetIpcSubscriber<string, bool, bool, bool>(UnloadModuleName);
            if (!isEnabled.HasFunction || !unload.HasFunction)
                return null;
            var stopped = new List<string>();
            foreach (var stage in ModuleStages)
            {
                foreach (var module in stage)
                {
                    if (isEnabled.InvokeFunc(module) != true)
                        continue;
                    // affectConfig=false: a temporary unload; the owner's saved DailyRoutines setting stays.
                    if (!unload.InvokeFunc(module, false, false))
                    {
                        _log.Warning($"[MarketNoise] DailyRoutines refused to unload {module}.");
                        continue;
                    }
                    stopped.Add(module);
                    lock (_sync)
                        _silenced.Add(module);
                }

                // One stage per call: the caller waits to see whether that was enough.
                if (stopped.Count > 0)
                    break;
            }

            if (stopped.Count == 0)
                return null;
            var names = string.Join("、", stopped);
            _log.Warning(
                $"[MarketNoise] 已临时关闭 DailyRoutines 模块 {names}（交易板查询被拒后它不断重发，导致服务器持续拒绝）；"
                + "不修改其保存的设置，本批采购结束后会重新加载。");
            return $"已临时关闭 DailyRoutines 模块 {names}";
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[MarketNoise] DailyRoutines module IPC failed.");
            return null;
        }
    }

    public void Restore()
        => RestoreAll(_pluginInterface, _log);

    /// <summary>Loads back every module any silencer turned off. Framework thread.</summary>
    public static void RestoreAll(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        string[] modules;
        lock (_sync)
        {
            modules = _silenced.ToArray();
            _silenced.Clear();
        }

        foreach (var module in modules)
        {
            try
            {
                var load = pluginInterface.GetIpcSubscriber<string, bool, bool>(LoadModuleName);
                if (load.HasFunction && load.InvokeFunc(module, false))
                    log.Information($"[MarketNoise] 已重新加载 DailyRoutines 模块 {module}。");
            }
            catch (Exception ex)
            {
                log.Warning(ex, $"[MarketNoise] Could not reload DailyRoutines {module}.");
            }
        }
    }
}
