using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using Ruri.Quests.Dialogue;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Interactions;
using InstanceContentSheet = Lumina.Excel.Sheets.InstanceContent;

namespace Ruri.Adapters.Dalamud.Quests.Combat;

/// <summary>
/// Duties of quests through AutoDuty. The mode is set as a temporary override, which AutoDuty takes back, so its
/// saved settings stay; a version without overrides is not used. IPC checked against 0.0.0.352; pending manual
/// validation in game.
/// </summary>
public sealed class AutoDutyDriver : IQuestDuty
{
    private const byte InstanceContentLink = 1;
    private const byte QuestBattleLink = 5;
    private const uint TrialContentType = 4;
    private const uint PvpContentType = 6;

    /// <summary>Script arguments from here on are InstanceContent rows, below they are quest battles.</summary>
    private const uint FirstInstanceContent = 5000;
    private const int OffHandSlot = 1;
    private const int WaistSlot = 5;
    private const int WornSlots = 13;
    private const int CountedSlots = 12;

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly ICondition _condition;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<uint, bool> _hasPath;
    private readonly ICallGateSubscriber<uint, int, bool, object> _run;
    private readonly ICallGateSubscriber<bool> _isStopped;
    private readonly ICallGateSubscriber<object> _stop;
    private readonly ICallGateSubscriber<object, bool> _pushOverrides;
    private readonly ICallGateSubscriber<bool> _popOverrides;
    private readonly ConcurrentDictionary<(QuestElementId Quest, int Index), QuestDutyInfo?> _solo = new();
    private bool _started;
    private bool _pushed;

    public AutoDutyDriver(IDalamudPluginInterface pluginInterface, IFramework framework, ICondition condition, IDataManager data, IPluginLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _hasPath = pluginInterface.GetIpcSubscriber<uint, bool>("AutoDuty.ContentHasPath");
        _run = pluginInterface.GetIpcSubscriber<uint, int, bool, object>("AutoDuty.Run");
        _isStopped = pluginInterface.GetIpcSubscriber<bool>("AutoDuty.IsStopped");
        _stop = pluginInterface.GetIpcSubscriber<object>("AutoDuty.Stop");
        _pushOverrides = pluginInterface.GetIpcSubscriber<object, bool>("AutoDuty.PushConfigOverrides");
        _popOverrides = pluginInterface.GetIpcSubscriber<bool>("AutoDuty.PopConfigOverrides");
    }

    public Task<QuestDutyInfo?> FindAsync(uint dutyId, CancellationToken ct) => Task.FromResult(Find(dutyId));

    private QuestDutyInfo? Find(uint dutyId, string? questName = null)
    {
        if (dutyId == 0 || _data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(dutyId) is not { } row)
            return null;
        if (row.Content.RowId == 0 || row.ContentLinkType is not (InstanceContentLink or QuestBattleLink) || row.ContentType.RowId == PvpContentType)
            return null;
        return new QuestDutyInfo(
            row.RowId, QuestDutyNames.Of(row.Name.ExtractText(), questName, row.TerritoryType.ValueNullable?.PlaceName.ValueNullable?.Name.ExtractText()), row.TerritoryType.RowId, row.ItemLevelRequired, row.ClassJobLevelSync, row.ContentType.RowId == TrialContentType);
    }

    public Task<QuestDutyInfo?> FindSoloAsync(QuestElementId quest, int index, CancellationToken ct)
    {
        // Asked every second while the duty runs.
        return Task.FromResult(_solo.GetOrAdd((quest, index), static (key, driver) => driver.FindSolo(key.Quest, key.Index), this));
    }

    private QuestDutyInfo? FindSolo(QuestElementId quest, int index)
    {
        if (quest.QuestRowId is not { } rowId || _data.GetExcelSheet<Quest>().GetRowOrDefault(rowId) is not { } row)
            return null;
        foreach (var parameter in row.QuestParams)
        {
            if (parameter.ScriptInstruction.IsEmpty)
                break;
            var name = parameter.ScriptInstruction.ExtractText();
            if (name != $"QUESTBATTLE{index}")
                continue;
            var instance = parameter.ScriptArg >= FirstInstanceContent;
            var duty = instance
                ? _data.GetExcelSheet<InstanceContentSheet>().GetRowOrDefault(parameter.ScriptArg)?.ContentFinderCondition.RowId
                : _data.GetExcelSheet<QuestBattleResident>().GetRowOrDefault(parameter.ScriptArg)?.SoloDuty.RowId;
            // Most solo duties have no name of their own in the client; the player knows them by the quest.
            var found = Find(duty ?? 0, GameTextReader.SheetText(row.Name));
            _log.Information(
                $"[SoloDuty] Quest {quest} {name}={parameter.ScriptArg} ({(instance ? "InstanceContent" : "QuestBattleResident")}) -> ContentFinderCondition {duty ?? 0}: "
                + (found is null ? "not usable" : $"\"{found.Name}\", territory {found.Territory}, level {found.LevelSync}"));
            return found;
        }

        _log.Warning($"[SoloDuty] Quest {quest} has no QUESTBATTLE{index}.");
        return null;
    }

    public Task<uint> CurrentAsync(CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var main = GameMain.Instance();
            return main == null || !_condition[ConditionFlag.BoundByDuty] ? 0u : main->CurrentContentFinderConditionId;
        }
    }, ct);

    /// <summary>Average as the game shows it: a main hand without an off hand counts twice.</summary>
    public Task<int> PlayerItemLevelAsync(CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var inventory = InventoryManager.Instance();
            var container = inventory == null ? null : inventory->GetInventoryContainer(InventoryType.EquippedItems);
            if (container == null || !container->IsLoaded)
                return 0;
            var items = _data.GetExcelSheet<Item>();
            var total = 0;
            for (var slot = 0; slot < WornSlots; slot++)
            {
                if (slot == WaistSlot)
                    continue;
                var worn = container->GetInventorySlot(slot);
                var id = worn == null ? 0 : worn->ItemId;
                if (id == 0 && slot == OffHandSlot)
                {
                    var main = container->GetInventorySlot(0);
                    id = main == null ? 0 : main->ItemId;
                }

                if (id != 0 && items.GetRowOrDefault(id) is { } item)
                    total += (int)item.LevelItem.RowId;
            }

            return total / CountedSlots;
        }
    }, ct);

    public Task<bool> CanRunAsync(QuestDutyInfo duty, CancellationToken ct) => _framework.Run(() => Try(
        () => LoadedPlugins.Has(_pluginInterface, "AutoDuty") && _pushOverrides.HasFunction && _hasPath.InvokeFunc(duty.Territory), false), ct);

    public Task<string?> StartAsync(QuestDutyInfo duty, QuestDutyMode mode, CancellationToken ct) => _framework.Run<string?>(() =>
    {
        try
        {
            if (!_isStopped.InvokeFunc())
                return "AutoDuty 正在做别的";
            var overrides = new Dictionary<string, string>
            {
                ["Meta.Unsynced"] = mode is QuestDutyMode.Regular ? "True" : "False",
                ["Meta.DutyModeEnum"] = mode.ToString(),
            };
            _pushed = _pushOverrides.InvokeFunc(overrides);
            if (!_pushed)
                return "AutoDuty 不接受副本模式";
            _started = true;
            _run.InvokeAction(duty.Territory, 1, true);
            return null;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Quest] AutoDuty did not start.");
            return "AutoDuty 没有响应";
        }
    }, ct);

    public Task<bool> IsRunningAsync(CancellationToken ct) => _framework.Run(() => Try(() => !_isStopped.InvokeFunc(), false), ct);

    public Task StopAsync() => ModuleRelease.RunAsync(_framework, _log, "AutoDuty", () =>
    {
        // The overrides are given back even when stopping fails.
        var pushed = _pushed;
        _pushed = false;
        try
        {
            if (!_started)
                return;
            _started = false;
            if (!_isStopped.InvokeFunc())
                _stop.InvokeAction();
        }
        finally
        {
            if (pushed)
                _popOverrides.InvokeFunc();
        }
    });

    public Task<bool> OpenFinderAsync(uint dutyId, CancellationToken ct) => _framework.Run(() =>
    {
        if (_condition[ConditionFlag.InDutyQueue] || _condition[ConditionFlag.BoundByDuty]
            || _data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(dutyId) is not { } row
            || row.ContentLinkType != InstanceContentLink || !UIState.IsInstanceContentUnlocked(row.Content.RowId))
            return false;
        unsafe
        {
            var agent = AgentContentsFinder.Instance();
            if (agent == null)
                return false;
            agent->OpenRegularDuty(dutyId);
            return true;
        }
    }, ct);

    private T Try<T>(Func<T> call, T otherwise)
    {
        try
        {
            return call();
        }
        catch (Exception ex)
        {
            _log.Verbose(ex, "[Quest] AutoDuty IPC.");
            return otherwise;
        }
    }
}
