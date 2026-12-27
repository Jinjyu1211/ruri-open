using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>Closes the native gathering addons before another plugin or navigator is invoked.</summary>
public sealed class GatheringUiCloser : IGatheringUiCloser
{
    // Long enough for a running gather action to finish and the gathering state to clear
    // after the window closes, which can take several seconds with gathering bonuses.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan CloseRetryInterval = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan MasterpieceTransitionDelay = TimeSpan.FromMilliseconds(300);
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ICondition _condition;
    private readonly IPluginLog _log;

    public GatheringUiCloser(IFramework framework, IGameGui gameGui, ICondition condition, IPluginLog log)
    {
        _framework = framework;
        _gameGui = gameGui;
        _condition = condition;
        _log = log;
    }

    public async Task<(bool Success, string Detail)> CloseAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + Timeout;
        var nextCloseAt = DateTime.MinValue;

        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = await ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var action = GatheringUiClosePlanner.Decide(snapshot);
            switch (action)
            {
                case GatheringUiCloseAction.Complete:
                    return (true, "采集界面已关闭并退出采集状态。");

                case GatheringUiCloseAction.CloseMasterpiece:
                    await FireCallbackAsync("GatheringMasterpiece", -1, cancellationToken)
                        .ConfigureAwait(false);
                    // The client recreates Gathering shortly after the masterpiece
                    // addon is closed; match GatherBuddy's transition delay before
                    // retrying the next callback.
                    await Task.Delay(MasterpieceTransitionDelay, cancellationToken)
                        .ConfigureAwait(false);
                    continue;

                case GatheringUiCloseAction.CloseGathering:
                    // The window takes a moment to go away; do not stack close requests.
                    if (MonotonicClock.UtcNow >= nextCloseAt)
                    {
                        nextCloseAt = MonotonicClock.UtcNow + CloseRetryInterval;
                        await FireCallbackAsync("Gathering", -1, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    break;

                case GatheringUiCloseAction.ConfirmYes:
                    await FireCallbackAsync("SelectYesno", 0, cancellationToken)
                        .ConfigureAwait(false);
                    break;

                case GatheringUiCloseAction.Wait:
                    break;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        var final = await ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        _log.Warning($"[GatheringUiCloser] Not closed after {Timeout.TotalSeconds:0}s: {final}.");
        return (false, final.GatheringCondition
            ? "采集状态仍未结束，已阻止后续返回操作。"
            : final.MasterpieceVisible || final.GatheringVisible || final.SelectYesnoVisible
                ? "采集窗口关闭未确认，已阻止后续返回操作。"
                : "采集界面关闭未确认。");
    }

    private Task<GatheringUiSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var masterpiece = GetAddon("GatheringMasterpiece");
                var gathering = GetAddon("Gathering");
                var selectYesno = GetAddon("SelectYesno");
                return new GatheringUiSnapshot(
                    masterpiece.Visible,
                    gathering.Visible,
                    selectYesno.Visible,
                    _condition[ConditionFlag.Gathering],
                    masterpiece.Ready,
                    gathering.Ready,
                    selectYesno.Ready,
                    _condition[ConditionFlag.ExecutingGatheringAction]);
            }
        }, cancellationToken);

    private Task FireCallbackAsync(string name, int value, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return;

                var callbackValue = new AtkValue { Type = AtkValueType.Int, Int = value };
                addon->FireCallback(1, &callbackValue, true);
                _log.Information($"[GatheringUiCloser] Callback {value} sent to {name}.");
            }
        }, cancellationToken);

    private unsafe (bool Visible, bool Ready) GetAddon(string name)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        return addon == null
            ? (false, false)
            : (addon->IsVisible, addon->IsReady);
    }

}
