using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Ruri.Quests.Combat;
using Ruri.Quests.Steps.Interactions;

namespace Ruri.Adapters.Dalamud.Quests.Combat;

/// <summary>
/// BossMod or BossMod Reborn (both answer "BossMod." IPC) as rotation for quest fights and as player of solo
/// duties. Presets are ruri's own and deleted when the plugin unloads; the preset that was active before is made
/// active again. The quest battle switch is changed in memory only and put back. IPC names and types checked
/// against BossMod Reborn 7.5.5.47; the behaviour in game is pending manual validation.
/// </summary>
public sealed class BossModDriver : IQuestCombatModule, IQuestSoloDutyPlugin, IDisposable
{
    private const string ZoneConfig = "ZoneModuleConfig";
    private const string QuestBattles = "EnableQuestBattles";

    /// <summary>Settings that keep it from moving and acting.</summary>
    private static readonly (string Section, string Field, bool Value)[] StandStill =
    [
        (ZoneConfig, QuestBattles, false),
        ("AIConfig", "ForbidMovement", true),
        ("AIConfig", "ForbidActions", true),
    ];

    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<string, string?> _get;
    private readonly ICallGateSubscriber<string, bool, bool> _create;
    private readonly ICallGateSubscriber<string, bool> _delete;
    private readonly ICallGateSubscriber<string?> _getActive;
    private readonly ICallGateSubscriber<string, bool> _setActive;
    private readonly ICallGateSubscriber<bool> _clearActive;
    private readonly ICallGateSubscriber<bool> _isForceDisabled;
    private readonly ICallGateSubscriber<List<string>, bool, List<string>> _configuration;

    private bool _created;
    private string? _wanted;
    private string? _previous;
    private bool _questBattlesChanged;
    private bool _suspended;
    private string? _suspendedPreset;
    private readonly List<(string Section, string Field, bool Value)> _suspendedFields = [];

    public BossModDriver(IDalamudPluginInterface pluginInterface, IFramework framework, IPluginLog log)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _get = pluginInterface.GetIpcSubscriber<string, string?>("BossMod.Presets.Get");
        _create = pluginInterface.GetIpcSubscriber<string, bool, bool>("BossMod.Presets.Create");
        _delete = pluginInterface.GetIpcSubscriber<string, bool>("BossMod.Presets.Delete");
        _getActive = pluginInterface.GetIpcSubscriber<string?>("BossMod.Presets.GetActive");
        _setActive = pluginInterface.GetIpcSubscriber<string, bool>("BossMod.Presets.SetActive");
        _clearActive = pluginInterface.GetIpcSubscriber<bool>("BossMod.Presets.ClearActive");
        _isForceDisabled = pluginInterface.GetIpcSubscriber<bool>("BossMod.Presets.GetForceDisabled");
        _configuration = pluginInterface.GetIpcSubscriber<List<string>, bool, List<string>>("BossMod.Configuration");
    }

    public QuestCombatModuleKind Kind => QuestCombatModuleKind.BossMod;

    public string Name => "BossMod";

    public Task<bool> IsAvailableAsync(CancellationToken ct) => _framework.Run(() => Try(() => _get.HasFunction && _create.HasFunction, false), ct);

    // ---------------- fights ----------------

    public Task<string?> StartAsync(CancellationToken ct) => _framework.Run(() => Activate(BossModPresets.Fight), ct);

    public Task<string?> UpdateAsync(CancellationToken ct) => _framework.Run(Keep, ct);

    public Task StopAsync() => RunSafelyAsync(Release);

    // ---------------- solo duties ----------------

    public async Task<string?> WhyNotAsync(QuestSoloDutyRequest request, CancellationToken ct)
    {
        if (!await IsAvailableAsync(ct).ConfigureAwait(false))
            return "没有加载";
        return request.InData ? null : "打不了这个副本";
    }

    /// <summary>Duties it needs help with have a script (<see cref="SoloDutyScripts"/>).</summary>
    public Task<bool> PlaysWholeDutyAsync(QuestDutyInfo duty, CancellationToken ct) => Task.FromResult(false);

    public Task<string?> ArmAsync(QuestDutyInfo duty, CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<string?> EnableAsync(QuestSoloDutyAi mode, CancellationToken ct) => _framework.Run(() =>
    {
        EnableQuestBattles();
        return Activate(mode switch
        {
            QuestSoloDutyAi.Passive => BossModPresets.Fight,
            QuestSoloDutyAi.Movement => BossModPresets.Movement,
            _ => BossModPresets.Battle,
        });
    }, ct);

    /// <summary>It comes back by itself after most of what stops it, so it is never given up.</summary>
    public Task<QuestSoloDutyPulse> KeepAsync(bool busy, CancellationToken ct) => _framework.Run(() => new QuestSoloDutyPulse(busy ? null : Keep(), null), ct);

    public Task DisableAsync() => RunSafelyAsync(() =>
    {
        Release();
        RestoreQuestBattles();
    });

    // ---------------- standing still for another plugin ----------------

    /// <summary>Framework thread. Takes from it whatever moves the player: presets, quest battles and the AI.</summary>
    public void Suspend()
    {
        if (_suspended)
            return;
        _suspended = true;
        Try(() =>
        {
            if (!_getActive.HasFunction)
                return false;
            _suspendedPreset = _getActive.InvokeFunc();
            if (_suspendedPreset is not null)
                _clearActive.InvokeFunc();
            return true;
        }, false);
        foreach (var (section, field, value) in StandStill)
        {
            Try(() =>
            {
                if (_configuration.InvokeFunc([section, field], false) is [{ } now] && bool.TryParse(now, out var on) && on != value)
                {
                    _configuration.InvokeFunc([section, field, value ? "true" : "false"], false);
                    _suspendedFields.Add((section, field, on));
                }

                return true;
            }, false);
        }

        _log.Information($"[SoloDuty] BossMod stands still (preset {_suspendedPreset ?? "none"}, {_suspendedFields.Count} settings).");
    }

    /// <summary>Framework thread. Gives back what <see cref="Suspend"/> took.</summary>
    public void Resume()
    {
        if (!_suspended)
            return;
        _suspended = false;
        var preset = _suspendedPreset;
        _suspendedPreset = null;
        foreach (var (section, field, value) in _suspendedFields)
        {
            Try(() =>
            {
                _configuration.InvokeFunc([section, field, value ? "true" : "false"], false);
                return true;
            }, false);
        }

        _suspendedFields.Clear();
        Try(() =>
        {
            // A preset the player chose meanwhile stays.
            if (preset is not null && _getActive.InvokeFunc() is null)
                _setActive.InvokeFunc(preset);
            return true;
        }, false);
        _log.Information("[SoloDuty] BossMod has its settings back.");
    }

    // ---------------- presets ----------------

    private string? Activate(string preset)
    {
        try
        {
            // Written anew once per session, so that presets of an older ruri are replaced.
            if (!_created)
            {
                foreach (var name in BossModPresets.Names)
                {
                    if (!_create.InvokeFunc(BossModPresets.Build(name), true))
                        return $"没能建立预设 {name}";
                }

                _created = true;
            }

            if (_wanted is null)
            {
                var active = _getActive.InvokeFunc();
                _previous = IsOwn(active) ? null : active;
            }

            _wanted = preset;
            if (!_setActive.InvokeFunc(preset))
            {
                _created = false;
                return $"没能启用预设 {preset}";
            }

            return null;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Quest] BossMod did not take the preset.");
            return "BossMod 没有响应";
        }
    }

    /// <summary>BossMod can drop the preset after a fight or when the player falls.</summary>
    private string? Keep()
    {
        if (_wanted is not { } wanted)
            return null;
        try
        {
            if (_isForceDisabled.HasFunction && _isForceDisabled.InvokeFunc())
                return "循环被强制停用";
            if (_getActive.InvokeFunc() != wanted)
                _setActive.InvokeFunc(wanted);
            return null;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Quest] BossMod does not answer.");
            return "BossMod 没有响应";
        }
    }

    private void Release()
    {
        if (_wanted is null)
            return;
        _wanted = null;
        var previous = _previous;
        _previous = null;
        // A preset the player chose meanwhile stays.
        if (!IsOwn(_getActive.InvokeFunc()))
            return;
        if (previous is null || !_setActive.InvokeFunc(previous))
            _clearActive.InvokeFunc();
    }

    private static bool IsOwn(string? preset) => preset is not null && BossModPresets.Names.Contains(preset);

    private void EnableQuestBattles()
    {
        if (_questBattlesChanged)
            return;
        Try(() =>
        {
            var answer = _configuration.InvokeFunc([ZoneConfig, QuestBattles], false);
            if (answer is [{ } value] && bool.TryParse(value, out var on) && !on)
            {
                _configuration.InvokeFunc([ZoneConfig, QuestBattles, "true"], false);
                _questBattlesChanged = true;
            }

            return true;
        }, false);
    }

    private void RestoreQuestBattles()
    {
        if (!_questBattlesChanged)
            return;
        _questBattlesChanged = false;
        _configuration.InvokeFunc([ZoneConfig, QuestBattles, "false"], false);
    }

    private Task RunSafelyAsync(Action action) => ModuleRelease.RunAsync(_framework, _log, Name, action);

    private T Try<T>(Func<T> call, T otherwise)
    {
        try
        {
            return call();
        }
        catch (Exception ex)
        {
            _log.Verbose(ex, "[Quest] BossMod IPC.");
            return otherwise;
        }
    }

    /// <summary>Framework thread (plugin unload).</summary>
    public void Dispose()
    {
        Resume();
        // One that fails (BossMod may be gone) must not keep the others from running.
        Try(() =>
        {
            Release();
            return true;
        }, false);
        Try(() =>
        {
            RestoreQuestBattles();
            return true;
        }, false);
        if (!_created)
            return;
        _created = false;
        foreach (var name in BossModPresets.Names)
            Try(() => _delete.InvokeFunc(name), false);
    }
}
