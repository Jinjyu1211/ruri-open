using System.Numerics;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

/// <summary>
/// Bounds every wait of a run. Steps already have timeouts, but a step that times out is planned again
/// and long steps only warn, so a run could sit forever (dialogue open, bag full, disconnected, nothing
/// on the board). Once a second this looks at what the game shows; a run where nothing happens, or
/// where things happen but nothing gets done, ends in <see cref="StopWithNotice"/> with the reason.
/// </summary>
public sealed partial class CosmicEngine
{
    internal const string NotLoggedIn = "没有登录角色（在标题画面或已掉线）。";

    /// <summary>Addon of the client's own error boxes ("与服务器的连接断开").</summary>
    private const string DisconnectAddon = "Dialogue";

    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long the player object may be gone while still logged in (loading screens).</summary>
    internal static readonly TimeSpan PlayerGoneLimit = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan DisconnectLimit = TimeSpan.FromSeconds(5);

    /// <summary>Nothing at all happens: not moved, no job, GP or condition change, no item, no score.</summary>
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(8);

    /// <summary>The same while the run waits for the player (manual mode, own node travel).</summary>
    internal static readonly TimeSpan ManualIdleLimit = TimeSpan.FromMinutes(30);

    /// <summary>Things happen, but no mission is taken or ended and no item, score or credit changes.</summary>
    internal static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(45);

    internal static readonly TimeSpan TurnInLimit = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan AbandonLimit = TimeSpan.FromMinutes(10);

    /// <summary>No mission taken although standard ones are wanted.</summary>
    internal static readonly TimeSpan PickLimit = TimeSpan.FromMinutes(20);

    /// <summary>No mission taken while only weather, timed, chain or critical ones are wanted.</summary>
    internal static readonly TimeSpan SpecialLimit = TimeSpan.FromHours(6);

    internal const int MaxStepTimeoutsInARow = 4;
    internal const int MaxHubTripsInARow = 4;

    private static readonly CosmicCondition[] WatchedConditions = Enum.GetValues<CosmicCondition>();

    /// <summary>What the run is for: changes of these mean it gets somewhere.</summary>
    private readonly record struct ProgressMark(ushort Mission, uint Score, MissionRank Rank, int Items, int Credits);

    /// <summary>Anything the game does; the position counts separately.</summary>
    private readonly record struct ActivityMark(int Conditions, byte Job, int Gp, bool Crafting, bool Fishing, int NavMesh);

    private DateTime? _playerGoneSince;
    private DateTime? _disconnectedSince;
    private DateTime _watchedAt;
    private DateTime _progressAt;
    private DateTime _activityAt;
    private DateTime _watchStateSince;
    private (CosmicState State, bool Special) _watchState;
    private ProgressMark _progress;
    private ActivityMark _activity;
    private Vector3 _activityPosition;
    private int _stepTimeouts;
    private int _hubTrips;
    private DateTime _shopRetryAt = DateTime.MinValue;

    private void ResetWatch()
    {
        var now = _clock.UtcNow;
        _playerGoneSince = _disconnectedSince = null;
        _watchedAt = DateTime.MinValue;
        _progressAt = _activityAt = _watchStateSince = now;
        _watchState = default;
        _progress = default;
        _activity = default;
        _activityPosition = _game.Position;
        _stepTimeouts = _hubTrips = 0;
    }

    /// <summary>While running without a player object: whether it may still come back.</summary>
    private bool PlayerMayReturn(out string reason)
    {
        reason = NotLoggedIn;
        if (!_game.LoggedIn)
            return false;
        _playerGoneSince ??= _clock.UtcNow;
        reason = $"角色 {PlayerGoneLimit.TotalSeconds:0} 秒不可用（一直在读取画面），已停止。";
        return _clock.UtcNow - _playerGoneSince < PlayerGoneLimit;
    }

    /// <summary>False when it ended the run.</summary>
    private bool WatchProgress()
    {
        var now = _clock.UtcNow;
        if (now - _watchedAt < WatchInterval)
            return true;
        _watchedAt = now;
        if (StopReasonNow(now) is not { } reason)
            return true;
        StopWithNotice(reason);
        return false;
    }

    private string? StopReasonNow(DateTime now)
    {
        if (!_game.LoggedIn)
            return NotLoggedIn;
        _disconnectedSince = _game.AddonReady(DisconnectAddon) ? _disconnectedSince ?? now : null;
        if (now - _disconnectedSince >= DisconnectLimit)
            return "与服务器的连接断开了（出现断线提示），已停止。";

        var progress = Progress();
        if (progress != _progress)
        {
            _progress = progress;
            _progressAt = _activityAt = now;
            _stepTimeouts = _hubTrips = 0;
        }

        var activity = Activity();
        var position = _game.Position;
        if (activity != _activity || Vector3.DistanceSquared(position, _activityPosition) > 1)
        {
            _activity = activity;
            _activityPosition = position;
            _activityAt = now;
        }

        var special = State == CosmicState.WaitSpecial || (State == CosmicState.PickMission && _pool is { IsEmpty: false, StandardCount: 0 });
        if (_watchState != (State, special))
        {
            _watchState = (State, special);
            _watchStateSince = now;
        }

        var sinceProgress = now - _progressAt;
        var here = now - (_watchStateSince > _progressAt ? _watchStateSince : _progressAt);
        var idle = now - _activityAt;
        if (special)
            return sinceProgress > SpecialLimit ? WatchReason($"等了 {Text(SpecialLimit)}还没有可接的特殊任务，已停止") : null;
        switch (State)
        {
            case CosmicState.PickMission:
                return here > PickLimit ? WatchReason($"{Text(PickLimit)}没有接到任务，已停止") : null;
            case CosmicState.TurnIn when here > TurnInLimit:
                return WatchReason($"{Text(TurnInLimit)}没能交付任务，已停止");
            case CosmicState.Abandon when here > AbandonLimit:
                return WatchReason($"{Text(AbandonLimit)}没能放弃任务，已停止");
            case CosmicState.Manual:
                return idle > ManualIdleLimit ? WatchReason($"手动模式 {Text(ManualIdleLimit)}没有操作，已停止") : null;
        }

        var limit = State == CosmicState.GatherLoop && Config.Gathering.DisableNodeTravel ? ManualIdleLimit : IdleLimit;
        if (idle > limit)
            return WatchReason($"{Text(limit)}没有任何动静，已停止");
        return sinceProgress > StallLimit ? WatchReason($"{Text(StallLimit)}没有任何进展，已停止") : null;
    }

    private void NoteStepTimeout()
    {
        if (!IsRunning || ++_stepTimeouts < MaxStepTimeoutsInARow)
            return;
        StopWithNotice(WatchReason($"步骤连续 {MaxStepTimeoutsInARow} 次超时（最后是“{_queue.LastTimedOut}”），已停止"));
    }

    private ProgressMark Progress()
    {
        var moon = Moon;
        var credits = HashCode.Combine(
            Held(MoonRegistry.CosmocreditItemId),
            moon == null ? 0 : Held(moon.PlanetCreditItemId),
            moon is { HasCosmodrome: true } ? Held(moon.DronebitItemId) : 0,
            moon is { HasCosmodrome: true } ? Held(moon.DroneBoxItemId) : 0);
        var items = default(HashCode);
        if (CurrentMission is { } m)
        {
            foreach (var item in m.GatherMinimums)
                items.Add(Held(item.ItemId));
            foreach (var recipe in m.Products)
                items.Add(Held(recipe.ItemId));
            foreach (var recipe in m.PreCrafts)
                items.Add(Held(recipe.ItemId));
            foreach (var item in m.Supplies)
                items.Add(Held(item.ItemId));
        }

        return new(_game.CurrentMissionId, _game.CurrentScore, _game.CurrentRank, items.ToHashCode(), credits);
    }

    private ActivityMark Activity()
    {
        var conditions = _game.IsBusy ? 1 : 0;
        for (var i = 0; i < WatchedConditions.Length; i++)
            if (_game.Condition(WatchedConditions[i]))
                conditions |= 2 << i;
        return new(conditions, _game.JobId, _game.Gp, _crafter.IsBusy, _fisher.IsRunning, _nav.IsReady ? -1 : (int)(_nav.BuildProgress * 1000));
    }

    private static string Text(TimeSpan span) => span.TotalHours >= 1 ? $"{span.TotalHours:0} 小时" : $"{span.TotalMinutes:0} 分钟";

    private string WatchReason(string what)
        => $"{what}（{StateName(State)}{(CurrentStep is { } step ? $" · {step}" : string.Empty)}{(Obstacle() is { } why ? $"；{why}" : string.Empty)}）。";

    /// <summary>What visibly stands in the way right now.</summary>
    private string? Obstacle()
    {
        if (!LiveEnabled)
            return "Live 已关闭";
        if (!_game.ScreenReady)
            return "画面在切换或过场中";
        if (_game.AddonReady(SelectYesnoAddon))
            return $"有一个确认框没有关闭：{_game.ReadAddonString(SelectYesnoAddon, 0)}";
        if (_game.AddonReady("Talk") || _game.AddonReady(SelectString) || _game.AddonReady(SelectIconString) || _game.AddonReady("Request"))
            return "有一个对话窗口没有关闭";
        if (SynthesisOpen && !_crafter.IsBusy)
            return "有一个没做完的制作";
        if (_game.FreeBagSlots == 0)
            return "背包已满";
        if (!_game.AddonReady(Hud) && !_game.AddonReady(MissionBoardAddon) && !_game.AddonReady(MissionInfoAddon))
            return "宇宙探索的界面没有显示";
        return _game.IsBusy ? "角色处于占用状态" : null;
    }
}
