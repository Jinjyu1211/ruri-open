using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Work;

/// <summary>The gathering window of an open node.</summary>
public interface IQuestNodeWindow
{
    /// <summary>The player is at a node (the window may still be coming).</summary>
    Task<bool> IsOpenAsync(CancellationToken ct);

    /// <summary>Item of every slot, 0 for empty ones; no entries while the window is not ready.</summary>
    Task<IReadOnlyList<uint>> SlotsAsync(CancellationToken ct);

    Task<bool> GatherAsync(int slot, CancellationToken ct);

    Task CloseAsync(CancellationToken ct);
}

/// <summary>Limits of one gathering run; every wait ends by one of them.</summary>
public sealed record QuestNodeLimits
{
    public TimeSpan Total { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>Wait for a node to come back when none is up.</summary>
    public TimeSpan Respawn { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan Open { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>One swing with its animation.</summary>
    public TimeSpan Swing { get; init; } = TimeSpan.FromMilliseconds(2200);

    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Tries to stand at one node, each at another place.</summary>
    public int Stands { get; init; } = 3;

    /// <summary>Nodes in a row that could not be reached or opened, or did not have the item.</summary>
    public int FailedNodes { get; init; } = 6;

    /// <summary>Swings in a row without an item: misses happen, this many mean that the game refuses.</summary>
    public int Misses { get; init; } = 5;
}

/// <summary>
/// Gathers at the nodes of a <see cref="QuestGatheringPoint"/> until the wanted count is owned. The game's own
/// state decides after every swing; the window is always closed at the end.
/// </summary>
public sealed class QuestNodeGatherer(
    IQuestGame game,
    IQuestTravel travel,
    IQuestNodeWindow window,
    Action<string> report,
    Func<uint, string>? itemName = null,
    QuestNodeLimits? limits = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<float>? random = null)
{
    private const uint FirstKeyItem = 2_000_000;
    private const float ObjectRange = 120f;
    private const float StandTolerance = 1f;
    private const float FallbackDistance = 2.5f;

    private readonly IQuestGame _game = game ?? throw new ArgumentNullException(nameof(game));
    private readonly IQuestTravel _travel = travel ?? throw new ArgumentNullException(nameof(travel));
    private readonly IQuestNodeWindow _window = window ?? throw new ArgumentNullException(nameof(window));
    private readonly Action<string> _report = report ?? throw new ArgumentNullException(nameof(report));
    private readonly QuestNodeLimits _limits = limits ?? new QuestNodeLimits();
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly Func<float> _random = random ?? Random.Shared.NextSingle;

    private TimeSpan _spent;

    /// <summary>Null once <paramref name="item"/> is owned in full, otherwise why not.</summary>
    public async Task<string?> GatherAsync(QuestGatherItem item, QuestGatheringPoint point, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(point);
        var nodes = QuestNodeRoute.Nodes(point);
        if (nodes.Count == 0 || point.Steps.Count == 0)
            return "采集点没有位置数据";
        var territory = point.Steps[^1].Territory;
        _spent = TimeSpan.Zero;
        try
        {
            return await RunAsync(item, point, nodes, territory, ct).ConfigureAwait(false);
        }
        finally
        {
            // An open window keeps the player busy and blocks every teleport afterwards.
            if (await _window.IsOpenAsync(CancellationToken.None).ConfigureAwait(false))
                await _window.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<string?> RunAsync(
        QuestGatherItem item, QuestGatheringPoint point, IReadOnlyList<QuestGatheringNode> nodes, uint territory, CancellationToken ct)
    {
        var next = 0;
        var failed = 0;
        var without = 0;
        var lastReason = string.Empty;
        while (await OwnedAsync(item, ct).ConfigureAwait(false) < item.ItemCount)
        {
            ct.ThrowIfCancellationRequested();
            if (_spent >= _limits.Total)
                return $"{_limits.Total.TotalMinutes:0} 分钟没有采够{Name(item)}";
            if (await IsFullAsync(item, ct).ConfigureAwait(false))
                return $"背包满了，放不下{Name(item)}";
            if (await _game.TerritoryAsync(ct).ConfigureAwait(false) != territory)
                return "已经不在采集点所在的地图";
            if (await _game.StateAsync(ct).ConfigureAwait(false) is var state && (state & (QuestPlayerState.Dead | QuestPlayerState.InCombat)) != 0)
                return state.HasFlag(QuestPlayerState.Dead) ? "角色倒下了" : "采集时进入战斗";

            var index = await NextAsync(nodes, next, ct).ConfigureAwait(false);
            if (index < 0)
                return "采集点一直没有刷新";
            next = (index + 1) % nodes.Count;
            var why = await ReachAsync(point, nodes[index], territory, ct).ConfigureAwait(false);
            if (why is not null)
            {
                lastReason = why;
                // Only one group of the point is up at a time, so the others may be found empty first.
                if (++failed >= Math.Max(_limits.FailedNodes, nodes.Count + 1))
                    return $"连续 {failed} 个采集点采不了：{lastReason}";
                continue;
            }

            switch (await EmptyNodeAsync(item, ct).ConfigureAwait(false))
            {
                case NodeResult.Gathered:
                    failed = without = 0;
                    break;
                case NodeResult.NoItem:
                    if (++without >= Math.Min(_limits.FailedNodes, nodes.Count * 2))
                        return $"采集点里没有{Name(item)}";
                    break;
                case NodeResult.Refused:
                    return $"采集点上一直采不到{Name(item)}（背包满了，或持有数量到上限）";
                case NodeResult.Full:
                    return $"背包满了，放不下{Name(item)}";
            }

            await WaitClosedAsync(ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<int> NextAsync(IReadOnlyList<QuestGatheringNode> nodes, int start, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; ; waited += _limits.Poll)
        {
            if (await _game.PositionAsync(ct).ConfigureAwait(false) is { } player)
            {
                var objects = await _game.ObjectsAsync(ObjectRange, ct).ConfigureAwait(false);
                if (QuestNodeRoute.Next(nodes, start, player, objects) is var index and >= 0)
                    return index;
            }

            if (waited >= _limits.Respawn)
                return -1;
            await WaitAsync(_limits.Poll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Goes to the node and opens it. Null on success.</summary>
    private async Task<string?> ReachAsync(QuestGatheringPoint point, QuestGatheringNode node, uint territory, CancellationToken ct)
    {
        var step = new QuestStep { Type = QuestStepType.Gather, Territory = territory, Target = node.Target };
        var fly = QuestNodeRoute.Flies(point, node);
        var found = QuestNodeRoute.Find(node, await _game.ObjectsAsync(ObjectRange, ct).ConfigureAwait(false));
        if (found is null)
        {
            _report("前往采集点");
            var why = await _travel.MoveToAsync(step, QuestNodeRoute.Center(node), null, QuestNodeRoute.LoadedRange * 0.5f, fly, ct).ConfigureAwait(false);
            found = QuestNodeRoute.Find(node, await _game.ObjectsAsync(ObjectRange, ct).ConfigureAwait(false));
            if (found is null)
                return why ?? "采集点没有刷新";
        }

        var (target, location) = found.Value;
        string? reason = null;
        for (var stand = 0; stand <= _limits.Stands; stand++)
        {
            ct.ThrowIfCancellationRequested();
            // The last try walks up to the node itself.
            reason = stand < _limits.Stands
                ? await _travel.MoveToAsync(step, QuestNodeRoute.StandPoint(location, _random(), _random()), node.Target, StandTolerance, fly, ct).ConfigureAwait(false)
                : await _travel.MoveToAsync(step, target.Position, node.Target, FallbackDistance, false, ct).ConfigureAwait(false);
            if (reason is not null)
            {
                // The places around a node are as easy or hard to reach as one another: only the node itself is left.
                stand = Math.Max(stand, _limits.Stands - 1);
                continue;
            }

            if (!await _travel.LandAsync(ct).ConfigureAwait(false) || !await _game.MountAsync(false, ct).ConfigureAwait(false))
            {
                reason = "没能落地下坐骑";
                continue;
            }

            if (await _game.InteractAsync(target, ct).ConfigureAwait(false) && await IsOpenSoonAsync(ct).ConfigureAwait(false))
                return null;
            reason = "采集点打不开";
        }

        return reason;
    }

    private async Task<bool> IsOpenSoonAsync(CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; waited < _limits.Open; waited += _limits.Poll)
        {
            if (await _window.IsOpenAsync(ct).ConfigureAwait(false))
                return true;
            await WaitAsync(_limits.Poll, ct).ConfigureAwait(false);
        }

        return false;
    }

    private enum NodeResult
    {
        Gathered,
        NoItem,
        Refused,
        Full,
    }

    /// <summary>Takes the item until the count is owned or the node is used up.</summary>
    private async Task<NodeResult> EmptyNodeAsync(QuestGatherItem item, CancellationToken ct)
    {
        var owned = await OwnedAsync(item, ct).ConfigureAwait(false);
        var result = NodeResult.Gathered;
        var misses = 0;
        var waiting = TimeSpan.Zero;
        while (owned < item.ItemCount)
        {
            ct.ThrowIfCancellationRequested();
            var slots = await _window.SlotsAsync(ct).ConfigureAwait(false);
            if (slots.Count == 0)
            {
                // Used up, or the window is not ready yet.
                if (!await _window.IsOpenAsync(ct).ConfigureAwait(false) || waiting >= _limits.Open)
                    return result;
                waiting += _limits.Poll;
                await WaitAsync(_limits.Poll, ct).ConfigureAwait(false);
                continue;
            }

            waiting = TimeSpan.Zero;
            var slot = slots.ToList().IndexOf(item.ItemId);
            if (slot < 0)
            {
                result = NodeResult.NoItem;
                break;
            }

            if (await IsFullAsync(item, ct).ConfigureAwait(false))
            {
                result = NodeResult.Full;
                break;
            }

            if (misses >= _limits.Misses)
            {
                result = NodeResult.Refused;
                break;
            }

            await _window.GatherAsync(slot, ct).ConfigureAwait(false);
            var now = owned;
            // The last swing needs no waiting for the animation.
            for (var waited = TimeSpan.Zero; waited < _limits.Swing && now < item.ItemCount; waited += _limits.Poll)
            {
                await WaitAsync(_limits.Poll < _limits.Swing - waited ? _limits.Poll : _limits.Swing - waited, ct).ConfigureAwait(false);
                now = await OwnedAsync(item, ct).ConfigureAwait(false);
            }

            misses = now > owned ? 0 : misses + 1;
            owned = now;
        }

        await _window.CloseAsync(ct).ConfigureAwait(false);
        return result;
    }

    private async Task WaitClosedAsync(CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; waited < _limits.Open && await _window.IsOpenAsync(ct).ConfigureAwait(false); waited += _limits.Poll)
            await WaitAsync(_limits.Poll, ct).ConfigureAwait(false);
    }

    private async Task<int> OwnedAsync(QuestGatherItem item, CancellationToken ct)
        => item.Collectability is { } collectability and > 0
            ? await _game.CollectableStockAsync(item.ItemId, collectability, ct).ConfigureAwait(false)
            : (await _game.ItemStockAsync(item.ItemId, ct).ConfigureAwait(false)).Total;

    /// <summary>Key items have their own place; a stack that has room still takes more, but then the swing shows it.</summary>
    private async Task<bool> IsFullAsync(QuestGatherItem item, CancellationToken ct)
        => item.ItemId < FirstKeyItem
           && await _game.FreeBagSlotsAsync(ct).ConfigureAwait(false) == 0
           && await OwnedAsync(item, ct).ConfigureAwait(false) == 0;

    private string Name(QuestGatherItem item) => itemName?.Invoke(item.ItemId) ?? "要的东西";

    private Task WaitAsync(TimeSpan time, CancellationToken ct)
    {
        _spent += time;
        return _delay(time, ct);
    }
}
