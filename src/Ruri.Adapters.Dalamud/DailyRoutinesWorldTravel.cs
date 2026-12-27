using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Same-data-center world travel through DailyRoutines' FastWorldTravel module
/// (<c>/pdr worldtravel &lt;worldId&gt;</c>). Interop only: DailyRoutines (AGPL-3.0) is called
/// through its public IPC (IsModuleEnabled / LoadModule) and its chat command; no code is
/// copied. The command and the numeric-world-id form were read from
/// Dalamud-DailyRoutines/DailyRoutines.ModulesPublic System/FastWorldTravel/FastWorldTravel.cs
/// (2026-11-22). The caller observes arrival itself (world name + ready flags).
/// </summary>
public sealed class DailyRoutinesWorldTravel
{
    internal const string ModuleName = "FastWorldTravel";
    internal const string CommandFormat = "/pdr worldtravel {0}";
    private static readonly TimeSpan ModuleLoadSettle = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan ModuleLoadTimeout = TimeSpan.FromSeconds(12);

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly ICommandManager _commandManager;
    private readonly IPluginLog _log;
    private readonly Func<string, bool> _sendChatCommand;

    public DailyRoutinesWorldTravel(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        ICommandManager commandManager,
        IPluginLog log,
        Func<string, bool> sendChatCommand)
    {
        _sendChatCommand = sendChatCommand ?? throw new ArgumentNullException(nameof(sendChatCommand));
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _commandManager = commandManager ?? throw new ArgumentNullException(nameof(commandManager));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>Builds the chat command for a world id (pure; used by tests).</summary>
    public static string Command(uint worldId) => string.Format(CommandFormat, worldId);

    /// <summary>True when DailyRoutines is loaded and exposes its module IPC.</summary>
    public bool IsInstalled()
    {
        try
        {
            return _pluginInterface.GetIpcSubscriber<string, bool?>(DailyRoutinesMarketBoardSilencer.IsModuleEnabledName).HasFunction;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Plain status line for the settings page.</summary>
    public Task<string> DescribeAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            if (!IsInstalled())
                return "未检测到 DailyRoutines（或版本过旧），会改用游戏原生跨服。";
            var enabled = ReadModuleEnabled();
            return enabled == true
                ? "DailyRoutines 快速跨服模块已启用。"
                : "DailyRoutines 已安装；快速跨服模块未启用，跨服时会临时加载（不改它的保存设置）。";
        }, cancellationToken);

    /// <summary>
    /// Makes sure FastWorldTravel is loaded and sends the travel command. True only when the
    /// command was handed to the game; arrival must be observed by the caller.
    /// </summary>
    public async Task<bool> DispatchAsync(uint worldId, CancellationToken cancellationToken)
    {
        if (worldId == 0)
            return false;
        var loaded = await _framework.Run(EnsureModuleLoaded, cancellationToken).ConfigureAwait(false);
        if (loaded == ModuleLoad.Failed)
            return false;
        if (loaded == ModuleLoad.JustLoaded
            && !await WaitForModuleAsync(cancellationToken).ConfigureAwait(false))
        {
            _log.Warning("[WorldTravel] DailyRoutines did not finish loading FastWorldTravel.");
            return false;
        }

        return await _framework.Run(() =>
        {
            try
            {
                // "/pdr" is not a Dalamud-registered command (ICommandManager.ProcessCommand hands
                // it to the game, which answers "command does not exist"); DailyRoutines reads
                // it from the chat box, so it goes in the way a typed command does (verified in
                // game 2026-11-22).
                var command = Command(worldId);
                if (!_sendChatCommand(command))
                {
                    _log.Warning($"[WorldTravel] Could not send the DailyRoutines command: {command}");
                    return false;
                }

                _log.Information($"[WorldTravel] Dispatched through DailyRoutines: {command}");
                return true;
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[WorldTravel] DailyRoutines world travel failed.");
                return false;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private enum ModuleLoad
    {
        Failed,
        Ready,
        JustLoaded,
    }

    private ModuleLoad EnsureModuleLoaded()
    {
        try
        {
            if (!IsInstalled())
                return ModuleLoad.Failed;
            if (ReadModuleEnabled() == true)
                return ModuleLoad.Ready;
            var load = _pluginInterface.GetIpcSubscriber<string, bool, bool>(DailyRoutinesMarketBoardSilencer.LoadModuleName);
            // affectConfig=false: a temporary load; the owner's DailyRoutines setting stays.
            if (load.HasFunction && load.InvokeFunc(ModuleName, false))
                return ModuleLoad.JustLoaded;
            _log.Warning("[WorldTravel] DailyRoutines refused to load FastWorldTravel.");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[WorldTravel] DailyRoutines world travel failed.");
        }

        return ModuleLoad.Failed;
    }

    /// <summary>
    /// A command sent in the same frame as the load went nowhere: both first dispatches after
    /// DailyRoutines started (2026-11-23 08:11 and 18:53) showed no activity, every later one worked.
    /// </summary>
    private async Task<bool> WaitForModuleAsync(CancellationToken cancellationToken)
    {
        for (var waited = TimeSpan.Zero; waited < ModuleLoadTimeout; waited += ModuleLoadSettle)
        {
            await Task.Delay(ModuleLoadSettle, cancellationToken).ConfigureAwait(false);
            if (await _framework.Run(ReadModuleEnabled, cancellationToken).ConfigureAwait(false) == true)
                return true;
        }

        return false;
    }

    private bool? ReadModuleEnabled()
    {
        try
        {
            var isEnabled = _pluginInterface.GetIpcSubscriber<string, bool?>(DailyRoutinesMarketBoardSilencer.IsModuleEnabledName);
            return isEnabled.HasFunction ? isEnabled.InvokeFunc(ModuleName) : null;
        }
        catch
        {
            return null;
        }
    }
}
