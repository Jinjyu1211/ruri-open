using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Automation;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>Public IPC bridge to the installed PromeRotation ACR.</summary>
public sealed class PromeRotationIpcAdapter : ICombatAutomationService
{
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<bool> _isRunning;
    private readonly ICallGateSubscriber<bool> _start;
    private readonly ICallGateSubscriber<bool> _stop;
    private readonly ICallGateSubscriber<string, bool> _setAcr;
    private readonly ICallGateSubscriber<string> _currentAcr;
    private volatile bool _stopAtUnload;

    public PromeRotationIpcAdapter(IDalamudPluginInterface pluginInterface, IFramework framework, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _isRunning = pluginInterface.GetIpcSubscriber<bool>("PromeRotation.IPC.IsRunning");
        _start = pluginInterface.GetIpcSubscriber<bool>("PromeRotation.IPC.Start");
        _stop = pluginInterface.GetIpcSubscriber<bool>("PromeRotation.IPC.Stop");
        _setAcr = pluginInterface.GetIpcSubscriber<string, bool>("PromeRotation.IPC.SetAcr");
        _currentAcr = pluginInterface.GetIpcSubscriber<string>("PromeRotation.IPC.GetCurrentAcrName");
    }

    public CombatAutomationStatus GetStatus()
    {
        try
        {
            var running = _isRunning.InvokeFunc();
            return new CombatAutomationStatus(true, running, _currentAcr.InvokeFunc() ?? string.Empty,
                running ? null : "PromeRotation 已连接但当前未运行。");
        }
        catch (Exception ex)
        {
            return CombatAutomationStatus.Unavailable($"PromeRotation IPC 不可用：{ex.GetType().Name}");
        }
    }

    public async Task<AutomationResult> StartAsync(string? rotation = null, CancellationToken cancellationToken = default)
    {
        var accepted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(rotation)
                && !await _framework.Run(() => _setAcr.InvokeFunc(rotation.Trim()), cancellationToken).ConfigureAwait(false))
                return AutomationResult.Rejected($"PromeRotation 未找到战斗循环：{rotation}。");
            // Switching the ACR of a running PR must not send a second Start.
            if (await _framework.Run(() => _isRunning.InvokeFunc(), cancellationToken).ConfigureAwait(false))
                return AutomationResult.Completed(string.IsNullOrWhiteSpace(rotation)
                    ? "PromeRotation 已在运行。"
                    : $"PromeRotation 已切换到战斗循环：{rotation.Trim()}。");
            accepted =await _framework.Run(() => _start.InvokeFunc(), cancellationToken).ConfigureAwait(false);
            if (!accepted)
                return AutomationResult.Rejected("PromeRotation 拒绝启动（可能未认证或未加载职业循环）。");
            return await WaitForStateAsync(true, cancellationToken).ConfigureAwait(false)
                ? AutomationResult.Completed("PromeRotation 战斗循环已启动。")
                : AutomationResult.Indeterminate("PromeRotation 启动请求已发送，但运行状态未确认。");
        }
        catch (OperationCanceledException)
        {
            if (accepted)
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return AutomationResult.Cancelled("战斗循环启动已取消。");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[PromeRotation] Start IPC failed.");
            return AutomationResult.Indeterminate($"PromeRotation IPC 启动失败：{ex.Message}");
        }
    }

    public async Task<AutomationResult> StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (FrameworkThreadGate.IsShuttingDown(_framework))
            {
                _stopAtUnload = true;
                if (_framework.IsInFrameworkUpdateThread)
                    StopForUnload();
                return AutomationResult.Cancelled("插件正在卸载，由卸载流程停止战斗循环。");
            }

            var stopped = await _framework.Run(() => _stop.InvokeFunc(), cancellationToken).ConfigureAwait(false);
            if (!stopped)
                return AutomationResult.Rejected("PromeRotation 拒绝停止。");
            return await WaitForStateAsync(false, cancellationToken).ConfigureAwait(false)
                ? AutomationResult.Completed("PromeRotation 已停止。")
                : AutomationResult.Indeterminate("PromeRotation 停止请求已发送，但运行状态未确认。");
        }
        catch (OperationCanceledException)
        {
            return AutomationResult.Cancelled("战斗循环停止已取消。");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[PromeRotation] Stop IPC failed.");
            return AutomationResult.Indeterminate($"PromeRotation IPC 停止失败：{ex.Message}");
        }
    }

    /// <summary>
    /// Framework thread, from the plugin's Dispose: a stop asked for during the unload could only wait for that
    /// thread, so it is sent here.
    /// </summary>
    public void StopForUnload()
    {
        if (!_stopAtUnload)
            return;
        _stopAtUnload = false;
        try
        {
            _stop.InvokeFunc();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[PromeRotation] Stop at unload failed.");
        }
    }

    private async Task<bool> WaitForStateAsync(bool expected, CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(8);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _framework.Run(() => _isRunning.InvokeFunc() == expected, cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }
}

/// <summary>Questionable quest-chain bridge.  Quest data and movement remain owned by Questionable.</summary>
public sealed class QuestionableIpcAdapter : IQuestAutomationService
{
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly ICommandManager? _commandManager;
    private readonly ICallGateSubscriber<bool> _isRunning;
    private readonly ICallGateSubscriber<string> _currentQuest;
    private readonly ICallGateSubscriber<string, bool> _startQuest;
    private readonly ICallGateSubscriber<string, bool> _startSingleQuest;
    private readonly ICallGateSubscriber<string, bool> _importPriority;
    private readonly ICallGateSubscriber<string, bool> _stop;
    private readonly Func<string, CancellationToken, Task<bool?>>? _isQuestComplete;
    private volatile bool _stopAtUnload;

    public QuestionableIpcAdapter(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IPluginLog log,
        ICommandManager? commandManager = null,
        Func<string, CancellationToken, Task<bool?>>? isQuestComplete = null)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _commandManager = commandManager;
        _isQuestComplete = isQuestComplete;
        _isRunning = pluginInterface.GetIpcSubscriber<bool>("Questionable.IsRunning");
        _currentQuest = pluginInterface.GetIpcSubscriber<string>("Questionable.GetCurrentQuestId");
        _startQuest = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.StartQuest");
        _startSingleQuest = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.StartSingleQuest");
        _importPriority = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.ImportQuestPriority");
        _stop = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.Stop");
    }

    public QuestAutomationStatus GetStatus()
    {
        try
        {
            return new QuestAutomationStatus(true, _isRunning.InvokeFunc(), _currentQuest.InvokeFunc());
        }
        catch (Exception ex)
        {
            return QuestAutomationStatus.Unavailable($"Questionable IPC 不可用：{ex.GetType().Name}");
        }
    }

    public async Task<AutomationResult> StartQuestAsync(string questId, bool single = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(questId))
            return AutomationResult.Rejected("必须指定 Questionable QuestId。");
        var accepted = false;
        try
        {
            accepted = await RequestQuestAsync(questId, single, cancellationToken).ConfigureAwait(false);
            if (!accepted)
                return AutomationResult.Rejected($"Questionable 未接受任务：{questId}。");
            return await WaitForRunToFinishAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (accepted)
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return AutomationResult.Cancelled("任务自动化已取消。");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[Questionable] StartQuest IPC failed.");
            return AutomationResult.Indeterminate($"Questionable 启动失败：{ex.Message}");
        }
    }

    public async Task<AutomationResult> ImportPriorityAsync(string encodedPriority, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(encodedPriority))
            return AutomationResult.Rejected("任务优先级数据为空。");
        var startRequested = false;
        try
        {
            var requested = await RequestPriorityAsync(encodedPriority, cancellationToken).ConfigureAwait(false);
            if (requested.Disposition != AutomationDisposition.Completed)
                return requested;
            startRequested = true;
            return await WaitForRunToFinishAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (startRequested)
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return AutomationResult.Cancelled("任务优先级链已取消。");
        }
        catch (Exception ex)
        {
            return AutomationResult.Indeterminate($"导入 Questionable 任务链失败：{ex.Message}");
        }
    }

    public async Task<AutomationResult> BeginQuestAsync(string questId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(questId))
            return AutomationResult.Rejected("必须指定 Questionable QuestId。");
        try
        {
            if (!await RequestQuestAsync(questId, false, cancellationToken).ConfigureAwait(false))
                return AutomationResult.Rejected($"Questionable 未接受任务：{questId}。");
            return await ConfirmStartedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return AutomationResult.Cancelled("任务自动化已取消。");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[Questionable] StartQuest IPC failed.");
            return AutomationResult.Indeterminate($"Questionable 启动失败：{ex.Message}");
        }
    }

    public async Task<AutomationResult> BeginPriorityAsync(string encodedPriority, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(encodedPriority))
            return AutomationResult.Rejected("任务优先级数据为空。");
        try
        {
            var requested = await RequestPriorityAsync(encodedPriority, cancellationToken).ConfigureAwait(false);
            if (requested.Disposition != AutomationDisposition.Completed)
                return requested;
            return await ConfirmStartedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return AutomationResult.Cancelled("任务优先级链已取消。");
        }
        catch (Exception ex)
        {
            return AutomationResult.Indeterminate($"导入 Questionable 任务链失败：{ex.Message}");
        }
    }

    private Task<bool> RequestQuestAsync(string questId, bool single, CancellationToken cancellationToken)
        => _framework.Run(
            () => (single ? _startSingleQuest : _startQuest).InvokeFunc(questId.Trim()),
            cancellationToken);

    /// <summary>Imports the list and asks Questionable to start it (Completed = start requested).</summary>
    private async Task<AutomationResult> RequestPriorityAsync(string encodedPriority, CancellationToken cancellationToken)
    {
        var accepted = await _framework.Run(() => _importPriority.InvokeFunc(encodedPriority), cancellationToken).ConfigureAwait(false);
        if (!accepted)
            return AutomationResult.Rejected("Questionable 拒绝了任务优先级数据。");

        // Questionable's public priority IPC intentionally only imports the list.  Start
        // its normal controller through the documented /qst command so the caller gets a
        // real leveling run instead of a false "imported" completion.
        if (_commandManager is null)
            return AutomationResult.Indeterminate("任务链已导入，但无法调用 Questionable 启动命令。");
        await _framework.Run(() => _commandManager.ProcessCommand("/qst start"), cancellationToken)
            .ConfigureAwait(false);
        return AutomationResult.Completed();
    }

    private async Task<AutomationResult> ConfirmStartedAsync(CancellationToken cancellationToken)
        => await WaitForRunStateAsync(true, cancellationToken, QuestRunMonitor.DefaultStartTimeout).ConfigureAwait(false)
            ? AutomationResult.Completed("Questionable 已开始运行。")
            : AutomationResult.Indeterminate("Questionable 启动请求已发送，但未进入运行状态。");

    public async Task<AutomationResult> StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (FrameworkThreadGate.IsShuttingDown(_framework))
            {
                _stopAtUnload = true;
                if (_framework.IsInFrameworkUpdateThread)
                    StopForUnload();
                return AutomationResult.Cancelled("插件正在卸载，由卸载流程停止 Questionable。");
            }

            await _framework.Run(() => _stop.InvokeFunc("Ruri"), cancellationToken).ConfigureAwait(false);
            return await WaitForRunStateAsync(false, cancellationToken).ConfigureAwait(false)
                ? AutomationResult.Completed("Questionable 已停止。")
                : AutomationResult.Indeterminate("Questionable 停止状态未确认。");
        }
        catch (Exception ex)
        {
            return AutomationResult.Indeterminate($"停止 Questionable 失败：{ex.Message}");
        }
    }

    /// <summary>Framework thread, from the plugin's Dispose (see <see cref="PromeRotationIpcAdapter.StopForUnload"/>).</summary>
    public void StopForUnload()
    {
        if (!_stopAtUnload)
            return;
        _stopAtUnload = false;
        try
        {
            _stop.InvokeFunc("Ruri");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Questionable] Stop at unload failed.");
        }
    }

    /// <summary>
    /// Waits for the whole quest run (not a fixed 15 s window): see <see cref="QuestRunMonitor"/>.
    /// </summary>
    private Task<AutomationResult> WaitForRunToFinishAsync(CancellationToken cancellationToken)
        => new QuestRunMonitor(
                token => _framework.Run(() => _isRunning.InvokeFunc(), token),
                token => _framework.Run(() => (string?)_currentQuest.InvokeFunc(), token),
                _isQuestComplete)
            .WaitForRunToFinishAsync(cancellationToken);

    /// <summary>Bounded confirmation of a state change requested by Ruri (used for stop).</summary>
    private async Task<bool> WaitForRunStateAsync(bool expected, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var deadline = MonotonicClock.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _framework.Run(() => _isRunning.InvokeFunc() == expected, cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }
}

/// <summary>Minimal native desynthesis runner for one explicitly selected item ID.</summary>
public sealed class DalamudDesynthesisService : IDesynthesisService
{
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ICondition _condition;
    private readonly IPluginLog _log;

    public DalamudDesynthesisService(IFramework framework, IGameGui gameGui, ICondition condition, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Inventory containers are game memory; reading them from an operation continuation on
    /// the thread pool races the game thread, so the read is marshaled (fail-closed on timeout).
    /// </summary>
    public DesynthesisStatus GetStatus(uint itemId)
        => FrameworkThreadGate.Read(
            _framework,
            () => ReadStatusOnFrameworkThread(itemId),
            reason => DesynthesisStatus.Unavailable(reason));

    private DesynthesisStatus ReadStatusOnFrameworkThread(uint itemId)
    {
        try
        {
            unsafe
            {
                var manager = InventoryManager.Instance();
                if (manager == null)
                    return DesynthesisStatus.Unavailable("InventoryManager 不可用。");
                var count = 0;
                foreach (var type in MainBags)
                {
                    var container = manager->GetInventoryContainer(type);
                    if (container == null || !container->IsLoaded)
                        continue;
                    for (var i = 0; i < container->Size; i++)
                    {
                        var item = container->GetInventorySlot(i);
                        if (item != null && item->GetBaseItemId() == itemId)
                            count += checked((int)item->Quantity);
                    }
                }
                return new DesynthesisStatus(true, count);
            }
        }
        catch (Exception ex)
        {
            return DesynthesisStatus.Unavailable(ex.Message);
        }
    }

    public async Task<AutomationResult> DesynthAsync(uint itemId, int quantity = 1, CancellationToken cancellationToken = default)
    {
        if (itemId == 0 || quantity <= 0)
            return AutomationResult.Rejected("分解物品和数量必须有效。");
        if (_condition[ConditionFlag.Crafting] || _condition[ConditionFlag.InCombat] || _condition[ConditionFlag.BoundByDuty])
            return AutomationResult.Rejected("战斗、制作或副本中不能分解。");
        var before = GetStatus(itemId);
        if (!before.Available || before.ItemCount < quantity)
            return AutomationResult.Rejected($"背包中没有足够的物品 {itemId} 可供分解。");

        for (var i = 0; i < quantity; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemCountBefore = GetStatus(itemId).ItemCount;
            var sent = await _framework.Run(() =>
            {
                unsafe
                {
                    var manager = InventoryManager.Instance();
                    if (manager == null)
                        return false;
                    foreach (var type in MainBags)
                    {
                        var container = manager->GetInventoryContainer(type);
                        if (container == null || !container->IsLoaded)
                            continue;
                        for (var slot = 0; slot < container->Size; slot++)
                        {
                            var item = container->GetInventorySlot(slot);
                            if (item == null || item->GetBaseItemId() != itemId)
                                continue;
                            EventFramework.Instance()->MaterializeItem(item, MaterializeEntryId.Desynth);
                            return true;
                        }
                    }
                    return false;
                }
            }, cancellationToken).ConfigureAwait(false);
            if (!sent)
                return AutomationResult.Indeterminate($"分解请求未发送：{itemId}。");
            if (!await WaitAndConfirmAsync(itemId, itemCountBefore, cancellationToken).ConfigureAwait(false))
                return AutomationResult.Indeterminate($"分解结果未确认：{itemId}。");
        }
        return AutomationResult.Completed($"已分解 {itemId} ×{quantity}。");
    }

    private async Task<bool> WaitAndConfirmAsync(uint itemId, int previousCount, CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(10);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _framework.Run(ConfirmDialogs, cancellationToken).ConfigureAwait(false);
            if (GetStatus(itemId).ItemCount < previousCount)
                return true;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private unsafe bool ConfirmDialogs()
    {
        var dialog = _gameGui.GetAddonByName<AtkUnitBase>("MaterializeDialog", 1);
        if (dialog != null && dialog->IsVisible && dialog->IsReady)
            dialog->FireCallbackInt(0);
        var yesNo = _gameGui.GetAddonByName<AtkUnitBase>("SelectYesno", 1);
        if (yesNo == null || !yesNo->IsVisible || !yesNo->IsReady)
            return true;
        var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        yesNo->FireCallback(1, &value, true);
        return true;
    }

    private static readonly InventoryType[] MainBags =
    [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];
}

/// <summary>AutoDuty bridge used for repeatable dungeon/expedition runs.</summary>
public sealed class AutoDutyIpcAdapter : IExpeditionService
{
    private readonly IFramework _framework;
    private readonly ICallGateSubscriber<uint, int, bool, object> _run;
    private readonly ICallGateSubscriber<object> _stop;
    private readonly ICallGateSubscriber<bool> _isNavigating;
    private readonly ICallGateSubscriber<bool> _isLooping;

    public AutoDutyIpcAdapter(IDalamudPluginInterface pluginInterface, IFramework framework)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _run = pluginInterface.GetIpcSubscriber<uint, int, bool, object>("AutoDuty.Run");
        _stop = pluginInterface.GetIpcSubscriber<object>("AutoDuty.Stop");
        _isNavigating = pluginInterface.GetIpcSubscriber<bool>("AutoDuty.IsNavigating");
        _isLooping = pluginInterface.GetIpcSubscriber<bool>("AutoDuty.IsLooping");
    }

    public ExpeditionStatus GetStatus()
    {
        try
        {
            var navigating = _isNavigating.InvokeFunc();
            var looping = _isLooping.InvokeFunc();
            return new ExpeditionStatus(true, looping, navigating);
        }
        catch (Exception ex)
        {
            return ExpeditionStatus.Unavailable($"AutoDuty IPC 不可用：{ex.GetType().Name}");
        }
    }

    public async Task<AutomationResult> RunDutyLoopAsync(uint territoryId, int loops = 1, CancellationToken cancellationToken = default)
    {
        if (territoryId == 0 || loops <= 0)
            return AutomationResult.Rejected("远征/副本区域和循环次数必须有效。");
        var requested = false;
        try
        {
            await _framework.Run(() => _run.InvokeAction(territoryId, loops, false), cancellationToken).ConfigureAwait(false);
            requested = true;
            var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(15);
            while (MonotonicClock.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await _framework.Run(() => _isNavigating.InvokeFunc() || _isLooping.InvokeFunc(), cancellationToken).ConfigureAwait(false))
                    return AutomationResult.Completed($"AutoDuty 已启动区域 {territoryId} 的循环。");
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
            return AutomationResult.Indeterminate("AutoDuty 启动请求已发送，但未进入导航/循环状态。");
        }
        catch (OperationCanceledException)
        {
            if (requested)
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return AutomationResult.Cancelled("远征/副本循环已取消。");
        }
        catch (Exception ex)
        {
            return AutomationResult.Indeterminate($"启动 AutoDuty 失败：{ex.Message}");
        }
    }

    public async Task<AutomationResult> StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _framework.Run(() => _stop.InvokeAction(), cancellationToken).ConfigureAwait(false);
            return AutomationResult.Completed("AutoDuty 已停止。");
        }
        catch (Exception ex)
        {
            return AutomationResult.Indeterminate($"停止 AutoDuty 失败：{ex.Message}");
        }
    }
}
