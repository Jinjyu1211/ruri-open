using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Native quick-synthesis bridge for the current CN client. All addon reads and callbacks run
/// on the framework thread; completion is accepted only from the observable SynthesisSimple
/// progress state. Callback values follow Artisan's public CN-compatible implementation.
/// </summary>
public sealed class DalamudQuickSynthesisService : IQuickSynthesisService
{
    private const int MaximumBatchSize = 99;
    private static readonly TimeSpan RecipeOpenTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DialogOpenTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(2);

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ICondition _condition;
    private readonly IClassJobSwitcher _classJobSwitcher;
    private readonly IPluginLog _log;
    private readonly Func<bool> _liveEnabled;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private bool _disposed;

    public DalamudQuickSynthesisService(
        IFramework framework,
        IGameGui gameGui,
        ICondition condition,
        IClassJobSwitcher classJobSwitcher,
        IPluginLog log,
        Func<bool> liveEnabled)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _classJobSwitcher = classJobSwitcher ?? throw new ArgumentNullException(nameof(classJobSwitcher));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _liveEnabled = liveEnabled ?? throw new ArgumentNullException(nameof(liveEnabled));
    }

    public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed)
        {
            return Task.FromResult(IntegrationStatus.Unavailable(
                "NativeQuickSynthesis",
                "简易制作服务已关闭。"));
        }

        return Task.FromResult(_liveEnabled()
            ? IntegrationStatus.Available("NativeQuickSynthesis", _runGate.CurrentCount == 0)
            : IntegrationStatus.Unavailable(
                "NativeQuickSynthesis",
                "实机制作未开启。"));
    }

    public async Task<ExternalRunResult> ExecuteBatchAsync(
        uint recipeId,
        uint classJobId,
        int craftCount,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return ExternalRunResult.Rejected("简易制作服务已关闭。");
        if (!_liveEnabled())
            return ExternalRunResult.Rejected("实机制作未开启。");
        if (recipeId == 0 || classJobId is < 8 or > 15 || craftCount is < 1 or > MaximumBatchSize)
            return ExternalRunResult.Rejected("简易制作的配方、职业或数量无效。");
        if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return ExternalRunResult.Rejected("简易制作已经在进行中。", PurchaseFailureKind.Busy);

        try
        {
            // Right after a previous quick synthesis (or a normal craft) the Crafting flag stays
            // up for a moment while the stance ends: wait for it instead of failing the step
            // (2026-11-22: two quick-synth steps in a row failed the second one).
            var blockedUntil = MonotonicClock.UtcNow + TimeSpan.FromSeconds(8);
            while (IsBlockedByGameState() && MonotonicClock.UtcNow < blockedUntil)
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            if (IsBlockedByGameState())
                return ExternalRunResult.Rejected("当前游戏状态不能开始简易制作。");
            if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, $"Quick synthesis {recipeId}", cancellationToken).ConfigureAwait(false))
                return ExternalRunResult.Rejected("无法下坐骑，快速制作没有开始。");
            if (!await _classJobSwitcher.EnsureClassJobAsync(classJobId, cancellationToken).ConfigureAwait(false))
                return ExternalRunResult.Rejected($"无法切换到制作职业 {classJobId}。");

            var opened = await _framework.Run(() => OpenRecipe(recipeId), cancellationToken)
                .ConfigureAwait(false);
            if (!opened || !await WaitForRecipeAsync(recipeId, cancellationToken).ConfigureAwait(false))
                return ExternalRunResult.Rejected($"配方 {recipeId} 没能在制作笔记中选中。");

            var available = await _framework.Run(ReadCraftableCount, cancellationToken).ConfigureAwait(false);
            if (available <= 0)
                return ExternalRunResult.Rejected($"配方 {recipeId} 当前材料不够简易制作。");
            var requested = Math.Min(craftCount, Math.Min(available, MaximumBatchSize));
            if (requested != craftCount)
            {
                return ExternalRunResult.Rejected(
                    $"配方 {recipeId} 只能简易制作 {available} 个，不够本次的 {craftCount} 个。");
            }

            var quickButtonPressed = await _framework.Run(PressQuickSynthesisButton, cancellationToken)
                .ConfigureAwait(false);
            if (!quickButtonPressed
                || !await WaitForAddonAsync("SynthesisSimpleDialog", DialogOpenTimeout, cancellationToken)
                    .ConfigureAwait(false))
            {
                return ExternalRunResult.Rejected("简易制作数量窗口没有打开。");
            }

            var submitted = await _framework.Run(
                    () => SubmitQuickSynthesisDialog(requested),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!submitted)
                return ExternalRunResult.Rejected("简易制作数量窗口还没准备好。");

            var runTimeout = TimeSpan.FromSeconds(Math.Clamp(15 + requested * 5, 20, 600));
            var completion = await WaitForCompletionAsync(requested, runTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (!completion.Success)
                return ExternalRunResult.Indeterminate(completion.Detail);

            return ExternalRunResult.Completed(
                $"简易制作完成 {requested}/{requested} 次。");
        }
        catch (OperationCanceledException)
        {
            return ExternalRunResult.Cancelled("简易制作已取消。");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[QuickSynth] Native quick synthesis failed closed.");
            return ExternalRunResult.Indeterminate(
                $"简易制作状态无法确认：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            await CloseWindowsAsync().ConfigureAwait(false);
            _runGate.Release();
        }
    }

    public async Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return ExternalRunResult.Rejected("简易制作服务已关闭。");

        // Stop is called with CancellationToken.None from fail-closed cleanup paths. Closing
        // the windows is one framework callback, so the cleanup budget bounds every caller.
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(CleanupTimeout);
        try
        {
            await CloseWindowsAsync(bounded.Token).WaitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ExternalRunResult.Indeterminate(
                "简易制作窗口没能在限定时间内关闭。");
        }

        return ExternalRunResult.Completed("简易制作窗口已关闭。");
    }

    // The recipe notebook alone (crafting stance, PreparingToCraft) is not a synthesis: the
    // batch opens the notebook itself, so only an actual synthesis blocks.
    private bool IsBlockedByGameState()
        => (_condition[ConditionFlag.Crafting] && !_condition[ConditionFlag.PreparingToCraft])
           || _condition[ConditionFlag.Gathering]
           || _condition[ConditionFlag.BetweenAreas]
           || _condition[ConditionFlag.BetweenAreas51]
           || _condition[ConditionFlag.InCombat]
           || _condition[ConditionFlag.OccupiedInCutSceneEvent];

    private static unsafe bool OpenRecipe(uint recipeId)
    {
        var agent = AgentRecipeNote.Instance();
        if (agent == null)
            return false;
        agent->OpenRecipeByRecipeId(recipeId);
        return true;
    }

    private async Task<bool> WaitForRecipeAsync(uint recipeId, CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + RecipeOpenTimeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _framework.Run(() => IsRecipeActive(recipeId), cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private unsafe bool IsRecipeActive(uint recipeId)
    {
        var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
        var note = RecipeNote.Instance();
        return addon != null
               && addon->IsVisible
               && addon->IsReady
               && note != null
               && note->IsRecipeListReady
               && note->RecipeList != null
               && note->RecipeList->SelectedRecipe != null
               && note->RecipeList->SelectedRecipe->RecipeId == recipeId;
    }

    private unsafe int ReadCraftableCount()
    {
        var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
        if (addon == null)
            return 0;
        var text = addon->SelectedRecipeQuantityCraftableFromMaterialsInInventory;
        if (text == null)
            return 0;

        return int.TryParse(
            text->NodeText.ToString(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var count)
            ? Math.Max(0, count)
            : 0;
    }

    private unsafe bool PressQuickSynthesisButton()
    {
        var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
            return false;

        var value = new AtkValue { Type = AtkValueType.Int, Int = 9 };
        addon->AtkUnitBase.FireCallback(1, &value, true);
        return true;
    }

    private unsafe bool SubmitQuickSynthesisDialog(int craftCount)
    {
        var dialog = _gameGui.GetAddonByName<AtkUnitBase>("SynthesisSimpleDialog", 1);
        if (dialog == null || !dialog->IsVisible || !dialog->IsReady)
            return false;

        var values = stackalloc AtkValue[3];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = craftCount };
        values[1] = new AtkValue { Type = AtkValueType.Bool, Byte = 1 };
        values[2] = new AtkValue { Type = AtkValueType.Bool, Byte = 1 };
        dialog->FireCallback(3, values, true);
        return true;
    }

    private async Task<bool> WaitForAddonAsync(
        string addonName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + timeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _framework.Run(() => IsAddonReady(addonName), cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private unsafe bool IsAddonReady(string addonName)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    private async Task<(bool Success, string Detail)> WaitForCompletionAsync(
        int requested,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + timeout;
        var observed = false;
        var last = default(QuickSynthState);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            last = await _framework.Run(ReadQuickSynthState, cancellationToken).ConfigureAwait(false);
            if (last.IsAvailable)
            {
                observed = true;
                if (last.Maximum >= requested && last.Current >= last.Maximum)
                    return (true, $"简易制作进度 {last.Current}/{last.Maximum}。");
            }
            else if (observed)
            {
                return (false, "简易制作窗口在确认完成前消失了。");
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return (false,
            $"简易制作超时：{timeout.TotalSeconds:0} 秒后停在 {last.Current}/{last.Maximum}。");
    }

    private unsafe QuickSynthState ReadQuickSynthState()
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("SynthesisSimple", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady
            || addon->AtkValues == null || addon->AtkValuesCount < 9)
        {
            return default;
        }

        return new QuickSynthState(
            true,
            Math.Max(0, addon->AtkValues[3].Int),
            Math.Max(0, addon->AtkValues[4].Int));
    }

    private Task CloseWindowsAsync(CancellationToken cancellationToken = default)
        => _framework.Run(() => CloseWindows(), cancellationToken);

    private async Task CloseWindowsAsync()
    {
        using var cleanupCancellation = new CancellationTokenSource(CleanupTimeout);
        try
        {
            await CloseWindowsAsync(cleanupCancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[QuickSynth] Could not close one or more quick-synthesis windows.");
        }
    }

    private unsafe void CloseWindows()
    {
        foreach (var name in new[] { "SynthesisSimple", "SynthesisSimpleDialog", "RecipeNote" })
        {
            var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
            if (addon == null || !addon->IsVisible)
                continue;
            var value = new AtkValue { Type = AtkValueType.Int, Int = -1 };
            addon->FireCallback(1, &value, true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // The run gate is deliberately not disposed: a call still unwinding after unload must be
        // able to Release() it instead of hitting ObjectDisposedException. It holds no unmanaged
        // handle (AvailableWaitHandle is never used).
    }

    private readonly record struct QuickSynthState(bool IsAvailable, int Current, int Maximum);
}
