using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Turns off what answers or changes quest windows while ruri runs a quest, and turns it on again afterwards:
/// DailyRoutines modules (<c>affectConfig=false</c>, so the saved
/// settings never change), Pandora's Box features (these are saved settings) and, by their
/// stop requests, TextAdvance and YesAlready. What is off is kept in a file, so that an unload or crash in the middle
/// of a quest leaves nothing off: the next start of ruri turns it on again.
/// </summary>
public sealed class QuestConflictModules : IAsyncDisposable
{
    public static readonly IReadOnlyList<string> Modules =
    [
        "AutoTalkSkip",
        "AutoCutsceneSkip",
        "OptimizedInteraction",
        "AutoQuestComplete",
        "AutoFateSync",
        "InstantDismount",
        "AutoHideGameObjects",
        "AutoUnlockAllContents",
    ];

    /// <summary>Pandora's Box features that press, mount or use actions on their own.</summary>
    public static readonly IReadOnlyList<string> Features =
    [
        "Auto-Meditation",
        "Auto-Motif (Out of Combat)",
        "Auto-Mount after Combat",
        "Auto-Mount after Gathering",
        "Auto-Peleton",
        "Auto-Sprint in Sanctuaries",
        "Auto-select Turn-ins",
        "Auto-Summon Chocobo",
        "Auto-Sync FATEs",
        "Auto-interact with Gathering Nodes",
        "Pandora Quick Gather",
    ];

    private const string Pandora = "PandorasBox";
    private const string GetFeature = "PandorasBox.GetFeatureEnabled";
    private const string SetFeature = "PandorasBox.SetFeatureEnabled";
    private const int ResumeAttempts = 3;
    private const int LeftoverAttempts = 20;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(500);

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly string? _file;
    private readonly Action<bool>? _stopRequests;
    private readonly string _game;
    private readonly TimeSpan _retry;
    private readonly Lock _sync = new();
    private readonly Lock _fileSync = new();

    // Changed on the framework thread only; the lock is for the file writer.
    private readonly HashSet<string> _unloaded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _features = new(StringComparer.Ordinal);

    // Not asked or not reported again in this run.
    private readonly HashSet<string> _settled = new(StringComparer.Ordinal);

    private CancellationTokenSource? _hold;
    private Task _loop = Task.CompletedTask;
    private volatile bool _used;

    /// <param name="file">Where to note what is off; null = nowhere.</param>
    /// <param name="stopRequests">Asks TextAdvance and YesAlready to stand still (true) or not (false); framework thread.</param>
    /// <param name="game">Identifies this run of the game.</param>
    /// <param name="retry">Time between tries to turn something on again.</param>
    public QuestConflictModules(
        IDalamudPluginInterface pluginInterface, IFramework framework, IPluginLog log, string? file = null, Action<bool>? stopRequests = null,
        string? game = null, TimeSpan? retry = null)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _file = file;
        _stopRequests = stopRequests;
        _game = game ?? QuestConflictRecord.ThisGame();
        _retry = retry ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>Keeps everything off until <see cref="ResumeAsync"/>; calling it again changes nothing.</summary>
    public void Suspend()
    {
        lock (_sync)
        {
            if (_hold is not null || FrameworkThreadGate.IsShuttingDown(_framework))
                return;
            _used = true;
            _hold = new CancellationTokenSource();
            var token = _hold.Token;
            _loop = Task.Run(() => HoldAsync(token), CancellationToken.None);
        }
    }

    /// <summary>Turns back on what was turned off.</summary>
    public async Task ResumeAsync()
    {
        CancellationTokenSource? hold;
        Task loop;
        lock (_sync)
        {
            hold = _hold;
            loop = _loop;
            _hold = null;
        }

        if (hold is null)
            return;
        await hold.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
        hold.Dispose();
        await TurnOnAsync(ResumeAttempts).ConfigureAwait(false);
    }

    /// <summary>For the plugin's own unload (framework thread): no waiting for the loop.</summary>
    public void ResumeNow()
    {
        lock (_sync)
        {
            _hold?.Cancel();
            _hold = null;
        }

        // The file of an earlier run, not read yet, is not this instance's to overwrite.
        if (!_used)
            return;
        // What cannot be turned on now stays in the file for the next start.
        TurnOn();
        Note();
    }

    /// <summary>Turns on what an earlier instance of ruri left off (it was unloaded or crashed in the middle of a quest).</summary>
    public async Task RestoreLeftoversAsync()
    {
        try
        {
            if (_file is null || QuestConflictRecord.Read(_file) is not { } record)
                return;
            await _framework.Run(() =>
            {
                lock (_fileSync)
                {
                    // In a new run of the game DailyRoutines has started with its saved settings, which never changed.
                    if (record.Game == _game)
                        _unloaded.UnionWith(record.Modules.Intersect(Modules));
                    _features.UnionWith(record.Features.Intersect(Features));
                }

                _used = true;
                return true;
            }).ConfigureAwait(false);
            // At the start of the game the other plugin may come later than ruri.
            await TurnOnAsync(LeftoverAttempts).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[QuestWindows] Could not turn on again what an earlier run left off.");
        }
    }

    public async ValueTask DisposeAsync() => await ResumeAsync().ConfigureAwait(false);

    private async Task TurnOnAsync(int attempts)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(_retry).ConfigureAwait(false);
            // While ruri unloads, that thread may be waiting for this one: ResumeNow runs on it instead.
            if (FrameworkThreadGate.IsShuttingDown(_framework))
                return;
            lock (_sync)
            {
                // The next quest has begun and keeps them off.
                if (attempt > 0 && _hold is not null)
                    return;
            }

            if (await _framework.Run(TurnOn).ConfigureAwait(false))
            {
                Note();
                return;
            }
        }

        Note();
        foreach (var name in Off())
            _log.Warning($"[QuestWindows] {name} 没能重新打开，请自己打开。");
    }

    private async Task HoldAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (await _framework.Run(() => TurnOff(ct), ct).ConfigureAwait(false))
                    Note();
                await Task.Delay(CheckInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[QuestWindows] Holding the conflicting modules off failed.");
        }
    }

    // ---------------- framework thread ----------------

    /// <summary>True when something more is off now.</summary>
    private bool TurnOff(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return false;
        _stopRequests?.Invoke(true);
        var before = _unloaded.Count + _features.Count;
        UnloadModules(ct);
        DisableFeatures(ct);
        return _unloaded.Count + _features.Count != before;
    }

    private void UnloadModules(CancellationToken ct)
    {
        var isEnabled = _pluginInterface.GetIpcSubscriber<string, bool?>(DailyRoutinesMarketBoardSilencer.IsModuleEnabledName);
        var unload = _pluginInterface.GetIpcSubscriber<string, bool, bool, bool>(DailyRoutinesMarketBoardSilencer.UnloadModuleName);
        if (!isEnabled.HasFunction || !unload.HasFunction)
            return;
        foreach (var module in Modules)
        {
            if (ct.IsCancellationRequested)
                return;
            try
            {
                if (isEnabled.InvokeFunc(module) != true)
                    continue;
                if (unload.InvokeFunc(module, false, false))
                {
                    lock (_fileSync)
                        _unloaded.Add(module);
                    _log.Information($"[QuestWindows] 做任务期间临时关闭 DailyRoutines 模块 {module}，结束后会重新打开。");
                }
                else if (_settled.Add(module))
                {
                    _log.Warning($"[QuestWindows] DailyRoutines refused to unload {module}.");
                }
            }
            catch (Exception ex)
            {
                if (_settled.Add(module))
                    _log.Warning(ex, $"[QuestWindows] Could not unload DailyRoutines {module}.");
            }
        }
    }

    private void DisableFeatures(CancellationToken ct)
    {
        if (!IsLoaded(Pandora))
            return;
        var get = _pluginInterface.GetIpcSubscriber<string, bool?>(GetFeature);
        var set = _pluginInterface.GetIpcSubscriber<string, bool, object>(SetFeature);
        foreach (var feature in Features)
        {
            // Asked once per run: a feature the player turns on meanwhile is theirs.
            if (ct.IsCancellationRequested || !_settled.Add(feature))
                continue;
            try
            {
                if (get.InvokeFunc(feature) != true)
                    continue;
                // Noted first: an answer that fails may have changed it all the same.
                lock (_fileSync)
                    _features.Add(feature);
                set.InvokeAction(feature, false);
                _log.Information($"[QuestWindows] 做任务期间临时关闭 Pandora 功能 {feature}，结束后会重新打开。");
            }
            catch (Exception ex)
            {
                _log.Warning(ex, $"[QuestWindows] Could not turn {feature} of Pandora off.");
            }
        }
    }

    /// <summary>True when nothing is off any more.</summary>
    private bool TurnOn()
    {
        _stopRequests?.Invoke(false);
        _settled.Clear();
        foreach (var module in _unloaded.ToArray())
        {
            if (!LoadModule(module))
                continue;
            lock (_fileSync)
                _unloaded.Remove(module);
        }

        foreach (var feature in _features.ToArray())
        {
            if (!EnableFeature(feature))
                continue;
            lock (_fileSync)
                _features.Remove(feature);
        }

        return _unloaded.Count + _features.Count == 0;
    }

    private bool LoadModule(string module)
    {
        try
        {
            var isEnabled = _pluginInterface.GetIpcSubscriber<string, bool?>(DailyRoutinesMarketBoardSilencer.IsModuleEnabledName);
            var load = _pluginInterface.GetIpcSubscriber<string, bool, bool>(DailyRoutinesMarketBoardSilencer.LoadModuleName);
            // A DailyRoutines that is gone starts with its saved settings, where the module is on.
            if (!load.HasFunction || (isEnabled.HasFunction && isEnabled.InvokeFunc(module) == true))
                return true;
            if (!load.InvokeFunc(module, false))
                return false;
            _log.Information($"[QuestWindows] 已重新打开 DailyRoutines 模块 {module}。");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, $"[QuestWindows] Could not load DailyRoutines {module} again.");
            return false;
        }
    }

    private bool EnableFeature(string feature)
    {
        // Pandora saves the setting, so it has to be there to turn it on.
        if (!IsLoaded(Pandora))
            return false;
        try
        {
            // Null = this version does not have it (any more).
            if (_pluginInterface.GetIpcSubscriber<string, bool?>(GetFeature).InvokeFunc(feature) == false)
                _pluginInterface.GetIpcSubscriber<string, bool, object>(SetFeature).InvokeAction(feature, true);
            _log.Information($"[QuestWindows] 已重新打开 Pandora 功能 {feature}。");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, $"[QuestWindows] Could not turn {feature} of Pandora on again.");
            return false;
        }
    }

    private bool IsLoaded(string plugin)
        => _pluginInterface.InstalledPlugins.Any(entry => entry.IsLoaded && entry.InternalName == plugin);

    // ---------------- record ----------------

    private string[] Off()
    {
        lock (_fileSync)
            return [.. _unloaded, .. _features];
    }

    /// <summary>Notes what is off; any thread.</summary>
    private void Note()
    {
        if (_file is null)
            return;
        try
        {
            lock (_fileSync)
                new QuestConflictRecord(_game, [.. _unloaded], [.. _features]).Write(_file);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[QuestWindows] Could not note which modules are off.");
        }
    }
}
