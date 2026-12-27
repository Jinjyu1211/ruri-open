using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Ruri.Core.Automation;
using Ruri.Core.Interfaces;
using Ruri.Quests.Combat;

namespace Ruri.Adapters.Dalamud.Quests.Combat;

/// <summary>
/// RotationSolver Reborn: the "Henched" mode attacks what ruri targets, and "Off" ends it. Modes do not touch
/// its settings. IPC checked against 7.5.7.9; pending manual validation in game.
/// </summary>
public sealed class RotationSolverModule : IQuestCombatModule
{
    private const byte Off = 0;
    private const byte Henched = 5;

    private readonly IFramework _framework;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<byte, object> _mode;
    private bool _started;

    public RotationSolverModule(IDalamudPluginInterface pluginInterface, IFramework framework, IPluginLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _mode = pluginInterface.GetIpcSubscriber<byte, object>("RotationSolverReborn.ChangeOperatingMode");
    }

    public QuestCombatModuleKind Kind => QuestCombatModuleKind.RotationSolver;

    public string Name => "RotationSolver";

    public Task<bool> IsAvailableAsync(CancellationToken ct) => _framework.Run(() => LoadedPlugins.Has(_pluginInterface, "RotationSolver") && _mode.HasAction, ct);

    public Task<string?> StartAsync(CancellationToken ct) => _framework.Run<string?>(() =>
    {
        try
        {
            _mode.InvokeAction(Henched);
            _started = true;
            return null;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Quest] RotationSolver did not start.");
            return "RotationSolver 没有响应";
        }
    }, ct);

    public Task<string?> UpdateAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public Task StopAsync() => ModuleRelease.RunAsync(_framework, _log, Name, () =>
    {
        if (!_started)
            return;
        _started = false;
        _mode.InvokeAction(Off);
    });
}

/// <summary>
/// Wrath Combo by lease: the settings belong to the lease and end with it. Call gates of its public API; enums go
/// as numbers. Not installed on the development machine, so pending manual validation.
/// </summary>
public sealed class WrathComboModule : IQuestCombatModule
{
    private const int Okay = 0;
    private const int OkayWorking = 1;
    private const int Duplicate = 13;

    // AutoRotationConfigOption and its values.
    private static readonly (int Option, object Value)[] Settings =
    [
        (1, 0), // DPS targets: manual
        (2, 2), // healing: lowest
        (20, false), // healer always hard targets
        (0, false), // in combat only
        (12, true), // include npcs
        (13, false), // only attack in combat
        (11, true), // cleanse
        (9, true), // raise
        (10, true), // raise as DPS
        (8, true), // Kardia
        (16, 3), // targets for AOE
        (15, false), // raise outside the party
    ];

    private readonly IFramework _framework;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<bool> _ready;
    private readonly ICallGateSubscriber<string, string, Guid?> _register;
    private readonly ICallGateSubscriber<Guid, bool, int> _setState;
    private readonly ICallGateSubscriber<Guid, int> _setJobReady;
    private readonly ICallGateSubscriber<Guid, object, object, int> _setConfig;
    private readonly ICallGateSubscriber<bool> _state;
    private readonly ICallGateSubscriber<Guid, object> _release;
    private Guid? _lease;

    public WrathComboModule(IDalamudPluginInterface pluginInterface, IFramework framework, IPluginLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _ready = pluginInterface.GetIpcSubscriber<bool>("WrathCombo.IPCReady");
        _register = pluginInterface.GetIpcSubscriber<string, string, Guid?>("WrathCombo.RegisterForLease");
        _setState = pluginInterface.GetIpcSubscriber<Guid, bool, int>("WrathCombo.SetAutoRotationState");
        _setJobReady = pluginInterface.GetIpcSubscriber<Guid, int>("WrathCombo.SetCurrentJobAutoRotationReady");
        _setConfig = pluginInterface.GetIpcSubscriber<Guid, object, object, int>("WrathCombo.SetAutoRotationConfigState");
        _state = pluginInterface.GetIpcSubscriber<bool>("WrathCombo.GetAutoRotationState");
        _release = pluginInterface.GetIpcSubscriber<Guid, object>("WrathCombo.ReleaseControl");
    }

    public QuestCombatModuleKind Kind => QuestCombatModuleKind.WrathCombo;

    public string Name => "WrathCombo";

    public Task<bool> IsAvailableAsync(CancellationToken ct) => _framework.Run(() =>
    {
        try
        {
            return LoadedPlugins.Has(_pluginInterface, "WrathCombo") && _ready.HasFunction && _ready.InvokeFunc();
        }
        catch (Exception ex)
        {
            _log.Verbose(ex, "[Quest] WrathCombo IPC.");
            return false;
        }
    }, ct);

    public Task<string?> StartAsync(CancellationToken ct) => _framework.Run<string?>(() =>
    {
        try
        {
            _lease ??= _register.InvokeFunc(_pluginInterface.InternalName, "ruri");
            if (_lease is not { } lease)
                return "WrathCombo 不给控制权";
            if (!IsFine(_setState.InvokeFunc(lease, true)) || !IsFine(_setJobReady.InvokeFunc(lease)))
                return "WrathCombo 没能开启当前职业的循环";
            foreach (var (option, value) in Settings)
            {
                if (_setConfig.InvokeFunc(lease, option, value) is var result && !IsFine(result))
                    _log.Warning($"[Quest] WrathCombo refused option {option}: {result}.");
            }

            return null;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Quest] WrathCombo did not start.");
            return "WrathCombo 没有响应";
        }
    }, ct);

    public Task<string?> UpdateAsync(CancellationToken ct) => _framework.Run<string?>(() =>
    {
        try
        {
            // The player can take the lease back.
            return _lease is null || _state.InvokeFunc() ? null : "自动循环被关掉了";
        }
        catch (Exception)
        {
            return "WrathCombo 没有响应";
        }
    }, ct);

    public Task StopAsync() => ModuleRelease.RunAsync(_framework, _log, Name, () =>
    {
        if (_lease is not { } lease)
            return;
        _lease = null;
        _release.InvokeAction(lease);
    });

    private static bool IsFine(int result) => result is Okay or OkayWorking or Duplicate;
}

/// <summary>
/// PromeRotation through ruri's bridge: attacks what ruri targets with the rotation chosen there for the class.
/// It is only stopped when ruri started it.
/// </summary>
public sealed class PromeRotationModule(ICombatAutomationService prome) : IQuestCombatModule
{
    private bool _started;

    public QuestCombatModuleKind Kind => QuestCombatModuleKind.PromeRotation;

    public string Name => "PromeRotation";

    public Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        var status = prome.GetStatus();
        return Task.FromResult(status.Available && !string.IsNullOrWhiteSpace(status.CurrentRotation));
    }

    public async Task<string?> StartAsync(CancellationToken ct)
    {
        if (prome.GetStatus().IsRunning)
            return null;
        _started = true;
        var result = await prome.StartAsync(null, ct).ConfigureAwait(false);
        return result.Disposition is AutomationDisposition.Completed ? null : result.Detail ?? "PromeRotation 没有启动";
    }

    public Task<string?> UpdateAsync(CancellationToken ct) =>
        Task.FromResult(prome.GetStatus().IsRunning ? null : "循环停了");

    public async Task StopAsync()
    {
        if (!_started)
            return;
        _started = false;
        await prome.StopAsync(CancellationToken.None).ConfigureAwait(false);
    }
}

/// <summary>A rotation plugin that is only driven by chat commands.</summary>
public sealed class CommandModule : IQuestCombatModule
{
    private readonly IFramework _framework;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commands;
    private readonly IPluginLog _log;
    private readonly IReadOnlyList<string> _plugins;
    private readonly IReadOnlyList<string> _start;
    private readonly IReadOnlyList<string> _stop;
    private bool _started;

    public CommandModule(
        QuestCombatModuleKind kind, string name, IReadOnlyList<string> plugins, IReadOnlyList<string> start, IReadOnlyList<string> stop,
        IDalamudPluginInterface pluginInterface, IFramework framework, ICommandManager commands, IPluginLog log)
    {
        Kind = kind;
        Name = name;
        _plugins = plugins;
        _start = start;
        _stop = stop;
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>AEAssist (commands as the CN fork of Questionable uses them; pending manual validation).</summary>
    public static CommandModule AEAssist(IDalamudPluginInterface pluginInterface, IFramework framework, ICommandManager commands, IPluginLog log) =>
        new(
            QuestCombatModuleKind.AEAssist, "AEAssist", ["AEAssistV3", "AEAssist"], ["/aestop off", "/aepull on"], ["/aepull off", "/aestop on"],
            pluginInterface, framework, commands, log);

    public QuestCombatModuleKind Kind { get; }

    public string Name { get; }

    public Task<bool> IsAvailableAsync(CancellationToken ct) => _framework.Run(() =>
        _plugins.Any(plugin => LoadedPlugins.Has(_pluginInterface, plugin))
        && _start.All(line => _commands.Commands.ContainsKey(line.Split(' ')[0])), ct);

    public Task<string?> StartAsync(CancellationToken ct) => _framework.Run<string?>(() =>
    {
        _started = true;
        return _start.All(_commands.ProcessCommand) ? null : $"{Name} 不认命令";
    }, ct);

    public Task<string?> UpdateAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public Task StopAsync() => ModuleRelease.RunAsync(_framework, _log, Name, () =>
    {
        if (!_started)
            return;
        _started = false;
        foreach (var line in _stop)
            _commands.ProcessCommand(line);
    });
}

/// <summary>Gives back at unload whatever a fight or duty that was cut off still holds.</summary>
public sealed class QuestCombatReleases(
    IReadOnlyList<IQuestCombatModule> modules, IQuestCombatGame game, AutoDutyDriver duties, MasterPlayerDriver masterPlayer, BossModDriver bossMod) : IDisposable
{
    /// <summary>Framework thread; every release runs at once there.</summary>
    public void Dispose()
    {
        _ = game.StopMoveAsync();
        foreach (var module in modules)
            _ = module.StopAsync();
        _ = duties.StopAsync();
        masterPlayer.Dispose();
        bossMod.Dispose();
    }
}

internal static class LoadedPlugins
{
    public static bool Has(IDalamudPluginInterface pluginInterface, string name) =>
        pluginInterface.InstalledPlugins.Any(plugin => plugin.IsLoaded && plugin.InternalName == name);
}

internal static class ModuleRelease
{
    /// <summary>
    /// Releases must not throw: they run when a fight already ended some other way. While ruri unloads, the framework
    /// thread waits for the run, so a release from elsewhere is left to the host, which releases everything on that
    /// thread (<see cref="QuestCombatReleases"/>).
    /// </summary>
    public static async Task RunAsync(IFramework framework, IPluginLog log, string name, Action release)
    {
        try
        {
            if (framework.IsInFrameworkUpdateThread)
                release();
            else if (!FrameworkThreadGate.IsShuttingDown(framework))
                await framework.Run(release).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.Warning(ex, $"[Quest] {name} could not be stopped.");
        }
    }
}
