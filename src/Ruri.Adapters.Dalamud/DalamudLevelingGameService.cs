using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Automation;
using Ruri.Core.Leveling;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Game-side half of the leveling supervisor: player level/job/position/death, the quest log,
/// gearset switching and revival. Every read runs on the framework thread and fails closed.
/// </summary>
public sealed class DalamudLevelingGameService : ILevelingGameService
{
    private static readonly TimeSpan JobSwitchTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ReviveTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PromptRetryInterval = TimeSpan.FromSeconds(3);

    /// <summary>States in which standing still is expected rather than a sign of being stuck.</summary>
    private static readonly ConditionFlag[] BusyFlags =
    [
        ConditionFlag.InCombat,
        ConditionFlag.BoundByDuty,
        ConditionFlag.OccupiedInCutSceneEvent,
        ConditionFlag.WatchingCutscene,
        ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.OccupiedInEvent,
        ConditionFlag.Occupied,
        ConditionFlag.Casting,
        ConditionFlag.BetweenAreas,
        ConditionFlag.BetweenAreas51,
    ];

    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly IObjectTable _objectTable;
    private readonly IPlayerState _playerState;
    private readonly ICondition _condition;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;

    public DalamudLevelingGameService(
        IFramework framework,
        IClientState clientState,
        IObjectTable objectTable,
        IPlayerState playerState,
        ICondition condition,
        IGameGui gameGui,
        IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _playerState = playerState ?? throw new ArgumentNullException(nameof(playerState));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public async Task<LevelingPlayerSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _framework.Run(ReadOnFrameworkThread, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return LevelingPlayerSnapshot.Unavailable($"读取角色状态失败：{ex.GetType().Name}");
        }
    }

    private LevelingPlayerSnapshot ReadOnFrameworkThread()
    {
        var player = _objectTable.LocalPlayer;
        if (!_clientState.IsLoggedIn || !_playerState.IsLoaded || player is null)
            return LevelingPlayerSnapshot.Unavailable("角色未登录或正在加载。");
        var busy = false;
        foreach (var flag in BusyFlags)
            busy |= _condition[flag];
        var position = player.Position;
        return new LevelingPlayerSnapshot(
            true,
            _playerState.ClassJob.RowId,
            _playerState.Level,
            player.IsDead,
            busy,
            position.X,
            position.Y,
            position.Z);
    }

    public async Task<bool?> IsQuestCompleteAsync(string questId, CancellationToken cancellationToken = default)
    {
        // Questionable names ordinary quests by their 16-bit id; other prefixes (allied
        // society, alliance quests...) are not quest-log entries Ruri can check.
        if (!ushort.TryParse(questId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var shortId) || shortId == 0)
            return null;
        try
        {
            return await _framework.Run(() => QuestManager.IsQuestComplete(0x10000u + shortId), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning($"[Leveling] Quest log read failed for {questId}: {ex.GetType().Name}");
            return null;
        }
    }

    public async Task<AutomationResult> SwitchJobAsync(uint jobId, CancellationToken cancellationToken = default)
    {
        var jobName = LevelingJobs.Name(jobId);
        var blocked = await _framework.Run(
            () => _condition[ConditionFlag.InCombat]
                  || _condition[ConditionFlag.BoundByDuty]
                  || _condition[ConditionFlag.Crafting]
                  || _condition[ConditionFlag.BetweenAreas],
            cancellationToken).ConfigureAwait(false);
        if (blocked)
            return AutomationResult.Rejected($"战斗、副本、制作或切换区域中不能切换到{jobName}。");

        var selected = await _framework.Run(() => GearsetSelector.FindBest(jobId), cancellationToken).ConfigureAwait(false);
        // Only a crafter / gatherer may go on without its main hand: the caller equips the tool. A
        // combat job without its weapon would fight unarmed.
        if (selected.Id < 0 || (selected.Missing && jobId is not (>= 8 and <= 18)))
            return AutomationResult.Rejected($"没有找到{jobName}的完整已保存装备套装，请先保存一套。");
        if (selected.Missing)
            _log.Warning($"[Leveling] Gearset {selected.Id + 1} of {jobName} misses its main hand; switching anyway (the caller equips one).");
        if (!await _framework.Run(() => GearsetSelector.Equip(selected.Id), cancellationToken).ConfigureAwait(false))
            return AutomationResult.Rejected($"装备套装 {selected.Id + 1} 未被游戏接受。");

        var deadline = MonotonicClock.UtcNow + JobSwitchTimeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _framework.Run(() => _playerState.ClassJob.RowId, cancellationToken).ConfigureAwait(false) == jobId)
                return AutomationResult.Completed($"已切换到{jobName}（套装 #{selected.Id + 1}，装等 {selected.ItemLevel}）。");
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        _log.Warning($"[Leveling] Gearset {selected.Id} did not switch to job {jobId}.");
        return AutomationResult.Indeterminate($"已请求切换到{jobName}，但职业状态未确认。");
    }

    /// <summary>
    /// While dead the game offers a yes/no prompt: accept a raise, or return to the home point.
    /// Either answer revives the player, so the prompt is confirmed (at most every few seconds)
    /// until the player is alive and loaded.
    /// </summary>
    public async Task<AutomationResult> ReviveAsync(CancellationToken cancellationToken = default)
    {
        var deadline = MonotonicClock.UtcNow + ReviveTimeout;
        var nextPrompt = DateTime.MinValue;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await _framework.Run(() =>
            {
                var player = _objectTable.LocalPlayer;
                var loading = _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];
                return (Present: player is not null, Dead: player?.IsDead ?? true, Loading: loading);
            }, cancellationToken).ConfigureAwait(false);

            if (state.Present && !state.Dead && !state.Loading)
                return AutomationResult.Completed("角色已复活。");

            if (state.Dead && MonotonicClock.UtcNow >= nextPrompt
                && await _framework.Run(ConfirmYesNo, cancellationToken).ConfigureAwait(false))
            {
                _log.Information("[Leveling] Confirmed the revive prompt.");
                nextPrompt = MonotonicClock.UtcNow + PromptRetryInterval;
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        return AutomationResult.Indeterminate("角色死亡后 3 分钟内未能复活。");
    }

    private unsafe bool ConfirmYesNo()
    {
        var yesNo = _gameGui.GetAddonByName<AtkUnitBase>("SelectYesno", 1);
        if (yesNo == null || !yesNo->IsVisible || !yesNo->IsReady)
            return false;
        var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        yesNo->FireCallback(1, &value, true);
        return true;
    }
}
