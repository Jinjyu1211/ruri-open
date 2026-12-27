using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Fishing;

namespace Ruri.Adapters.Dalamud;

/// <summary>Fishing where the player stands (quest fish: the quest says where, often the fish guide does not).</summary>
/// <param name="Fish">What to fish for.</param>
/// <param name="Quantity">For how many fish bait is bought, when there is none.</param>
public sealed record InPlaceFishingRequest(InPlaceFish Fish, int Quantity)
{
    /// <summary>Asked every second; null = fish until cancelled.</summary>
    public Func<CancellationToken, Task<bool>>? IsEnough { get; init; }

    /// <summary>Goes back to the place after buying bait; null = arrived, else why not (Chinese).</summary>
    public Func<CancellationToken, Task<string?>>? GoBack { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>Where a fish of the guide can be caught around the player, pure.</summary>
internal static class InPlaceSpots
{
    /// <summary>Further off the place is another water.</summary>
    public const float SpotRange = 150f;

    public const float StandRange = 60f;

    /// <summary>The fish's spot the player stands at, or null.</summary>
    public static FishSpotSnapshot? At(FishLocationSnapshot? fish, uint territory, Vector3 player) =>
        fish?.Spots.Where(spot => spot.TerritoryId == territory && spot.WorldPositions.Count > 0)
            .Select(spot => (Spot: spot, Distance: spot.WorldPositions.Min(at => Horizontal(at, player))))
            .Where(static entry => entry.Distance <= SpotRange)
            .OrderBy(static entry => entry.Distance)
            .Select(static entry => entry.Spot)
            .FirstOrDefault();

    /// <summary>Recorded places to stand, nearest first.</summary>
    public static IReadOnlyList<FishingWorldPosition> Stands(FishSpotSnapshot? spot, Vector3 player, float minimum = 0f) =>
        (spot?.WorldPositions ?? [])
            .Where(static at => at.Kind == FishingPositionKind.Stand)
            .Select(at => (At: at, Distance: Horizontal(at, player)))
            .Where(entry => entry.Distance <= StandRange && entry.Distance >= minimum)
            .OrderBy(static entry => entry.Distance)
            .Select(static entry => entry.At)
            .ToArray();

    /// <summary>Why not to wait for the fish's window, or null (<paramref name="wait"/> is how long to wait).</summary>
    public static string? WindowProblem(FishingWindowSnapshot? window, DateTimeOffset now, TimeSpan maximum, out TimeSpan wait)
    {
        wait = TimeSpan.Zero;
        if (window is null)
            return null;
        if (window.Start is not { } start)
            return "近期没有可钓的天气/时间";
        if (start <= now && (window.End is not { } end || now < end))
            return null;
        wait = start - now;
        if (wait <= TimeSpan.Zero)
            wait = TimeSpan.Zero;
        return wait > maximum ? $"现在钓不到，下一个时间窗 {start.ToLocalTime():MM-dd HH:mm} 开始" : null;
    }

    private static float Horizontal(FishingWorldPosition at, Vector3 player) =>
        Vector2.Distance(new Vector2(at.X, at.Z), new Vector2(player.X, player.Z));
}

/// <summary>Where, when and how a fish bites.</summary>
public sealed record FishOutlook(FishLocationSnapshot Location, FishProfile? Profile);

public sealed partial class FishingAutomationService
{
    private const int MaxInPlaceMoves = 3;
    private const int MaxInPlaceBaits = 2;
    private const float InPlaceStep = 12f;
    private static readonly TimeSpan InPlaceWatch = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Fishes at the present place: bait (bought when there is none, and back again), water in front, then until the
    /// request is satisfied, cancelled or out of time. Never travels to a spot of the fish guide.
    /// </summary>
    public async Task<ExternalRunResult> FishInPlaceAsync(InPlaceFishingRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (_fishingProvider is not (IInPlaceFishingService fisher and IFishingPositionService positions))
            return ExternalRunResult.Rejected("内置钓鱼不能在原地钓。");
        CancellationTokenSource active;
        lock (_sync)
        {
            if (_activeCancellation != null)
                return ExternalRunResult.Rejected("已经有钓鱼任务在进行。");
            active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeCancellation = active;
        }

        cancellationToken = active.Token;
        var dispatched = false;
        try
        {
            var provider = await _fishingProvider.ProbeAsync(cancellationToken).ConfigureAwait(false);
            if (!provider.IsAvailable)
                return ExternalRunResult.Rejected(provider.Detail ?? "内置钓鱼不可用。");
            if (provider.IsBusy)
                return ExternalRunResult.Rejected("内置钓鱼已经在运行。");
            if (_jobSwitcher is not null && !await _jobSwitcher.EnsureClassJobAsync(FisherClassJobId, cancellationToken).ConfigureAwait(false))
                return ExternalRunResult.Rejected("没能换成捕鱼人。");
            if (_inventoryProvider.GetSnapshot() is { IsAvailable: true, EmptySlots: 0 })
                return ExternalRunResult.Rejected("背包满了，钓上来的鱼放不下。");

            var fish = request.Fish;
            var profile = fish.ItemId == 0 ? null : await fisher.GetProfileAsync(fish.ItemId, cancellationToken).ConfigureAwait(false);
            if (profile is { IsSpearfish: true })
                return ExternalRunResult.Rejected($"{fish.Name} 要刺鱼，不能在原地钓。");
            var spot = await SpotHereAsync(positions, fish.ItemId, cancellationToken).ConfigureAwait(false);
            if (InPlaceSpots.WindowProblem(spot?.Window, UtcNow(), MaxWindowWait, out var wait) is { } closed)
                return ExternalRunResult.Rejected($"{fish.Name}：{closed}");
            _logger.Information(
                $"[Fishing] In place: item {fish.ItemId} '{fish.Name}', bait {fish.BaitId}, bites [{string.Join(",", fish.Bites)}], "
                + $"collectability {fish.MinimumCollectability}, guide {(profile is null ? "no" : $"bait {profile.InitialBaitId} tug {profile.Tug} mooch {profile.MoochChain.Count}")}, "
                + $"spot {spot?.SpotId ?? 0}, window wait {wait.TotalMinutes:0.0} min.");

            var moves = 0;
            var baits = 0;
            var bait = 0u;
            var started = MonotonicClock.UtcNow;
            for (var attempt = 1; ; attempt++)
            {
                if (bait == 0)
                {
                    (bait, var why) = await InPlaceBaitAsync(request, profile, cancellationToken).ConfigureAwait(false);
                    if (bait == 0)
                        return ExternalRunResult.Rejected(why ?? "没有鱼饵。");
                    baits++;
                }

                if (await ReadyHereAsync(fisher, positions, spot, cancellationToken).ConfigureAwait(false) is { } notReady)
                    return ExternalRunResult.Rejected($"钓不了{fish.Name}：{notReady}");
                for (var left = wait; left > TimeSpan.Zero;)
                {
                    OperationProgress.Report($"钓鱼：等 {fish.Name} 的天气/时间（还剩 {Math.Ceiling(left.TotalMinutes):0} 分钟）");
                    var pause = left < WindowPollInterval ? left : WindowPollInterval;
                    await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
                    left -= pause;
                }

                wait = TimeSpan.Zero;
                var rest = request.Timeout - (MonotonicClock.UtcNow - started);
                if (rest <= TimeSpan.Zero)
                    return ExternalRunResult.Indeterminate($"{request.Timeout.TotalMinutes:0} 分钟没有钓够{fish.Name}");
                OperationProgress.Report($"钓鱼：{fish.Name}");
                using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var watching = WatchInPlaceAsync(request, watch.Token);
                dispatched = true;
                var used = bait;
                var run = await fisher.FishPlanAsync(
                    (settings, resolve) => InPlaceFishPlanner.Build(fish, used, profile, resolve, settings), rest, cancellationToken).ConfigureAwait(false);
                await watch.CancelAsync().ConfigureAwait(false);
                var ended = await watching.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                _logger.Information($"[Fishing] In place attempt {attempt}: {run.Disposition} {run.Detail}{(ended is null ? string.Empty : $" ({ended})")}");
                if (ended == InPlaceEnd.Enough)
                    return ExternalRunResult.Completed(run.Detail);
                if (ended == InPlaceEnd.BagFull)
                    return ExternalRunResult.Indeterminate("背包满了，先清一下再钓");
                if (run.Detail?.Contains("鱼饵", StringComparison.Ordinal) == true && run.Disposition != ExternalRunDisposition.Completed && baits < MaxInPlaceBaits)
                {
                    bait = 0;
                    continue;
                }

                var alerted = run.Detail?.Contains("警惕", StringComparison.Ordinal) == true
                    || run.Detail?.Contains("无法抛竿", StringComparison.Ordinal) == true;
                if (!alerted || moves >= MaxInPlaceMoves)
                    return run.Disposition == ExternalRunDisposition.Completed
                        ? ExternalRunResult.Indeterminate("钓鱼被停下了")
                        : run;
                moves++;
                if (!await MoveOnAsync(fisher, positions, spot, cancellationToken).ConfigureAwait(false))
                    return run;
                await Task.Delay(SpotAlertSettleDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await StopAfterCancellationAsync(dispatched).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Fishing] Fishing in place failed.");
            return ExternalRunResult.Indeterminate($"钓鱼出错：{ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeCancellation, active))
                    _activeCancellation = null;
            }

            active.Dispose();
        }
    }

    /// <summary>0 = unknown.</summary>
    public uint CurrentTerritory => _gameStateProvider?.GetState().TerritoryId ?? 0;

    /// <summary>Null when the fish is in no guide.</summary>
    public async Task<FishOutlook?> OutlookAsync(uint itemId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var location = await _dataProvider.GetFishLocationAsync(new FishLocationQuery(itemId), cancellationToken).ConfigureAwait(false);
        if (!location.Success || location.Snapshot is not { } snapshot)
            return null;
        var profile = _fishingProvider is IInPlaceFishingService fisher
            ? await fisher.GetProfileAsync(itemId, cancellationToken).ConfigureAwait(false)
            : null;
        return new FishOutlook(snapshot, profile);
    }

    /// <summary>Goes to a place of this territory, mounted or flying when it is far. Null on arrival, else why not (Chinese).</summary>
    public async Task<string?> GoToAsync(Vector3 place, CancellationToken cancellationToken = default)
        => _fishingProvider is IFishingPositionService positions
            ? await WalkToAsync(positions, place, StandTolerance, cancellationToken).ConfigureAwait(false)
            : "内置钓鱼不可用";

    private enum InPlaceEnd
    {
        Enough,
        BagFull,
    }

    /// <summary>Stops the fisher once there is enough or no room; never throws.</summary>
    private async Task<InPlaceEnd?> WatchInPlaceAsync(InPlaceFishingRequest request, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(InPlaceWatch, cancellationToken).ConfigureAwait(false);
                InPlaceEnd? end = request.IsEnough is { } enough && await enough(cancellationToken).ConfigureAwait(false) ? InPlaceEnd.Enough
                    : _inventoryProvider.GetSnapshot() is { IsAvailable: true, EmptySlots: 0 } ? InPlaceEnd.BagFull
                    : null;
                if (end is null)
                    continue;
                await _fishingProvider.StopAsync(CancellationToken.None).ConfigureAwait(false);
                return end;
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Fishing] In place watch ended: {ex.Message}");
            return null;
        }
    }

    private async Task<FishSpotSnapshot?> SpotHereAsync(IFishingPositionService positions, uint itemId, CancellationToken cancellationToken)
    {
        if (itemId == 0 || _gameStateProvider?.GetState().TerritoryId is not (> 0 and var territory)
            || await positions.GetPlayerPositionAsync(cancellationToken).ConfigureAwait(false) is not { } player)
            return null;
        var location = await _dataProvider.GetFishLocationAsync(new FishLocationQuery(itemId), cancellationToken).ConfigureAwait(false);
        return InPlaceSpots.At(location.Success ? location.Snapshot : null, territory, player);
    }

    /// <summary>The bait to use; buys one when the player has none that fits. 0 with the reason when there is none.</summary>
    private async Task<(uint Bait, string? Why)> InPlaceBaitAsync(InPlaceFishingRequest request, FishProfile? profile, CancellationToken cancellationToken)
    {
        var inventory = _inventoryProvider.GetSnapshot();
        if (!inventory.IsAvailable)
            return (0, inventory.UnavailableReason ?? "读不到背包。");
        var (use, buy) = InPlaceFishPlanner.ChooseBait(InPlaceFishPlanner.Baits(request.Fish, profile), id => CountBait(inventory, id));
        if (use != 0)
            return (use, null);
        string? why = null;
        foreach (var bait in buy)
        {
            OperationProgress.Report("钓鱼：没有鱼饵，先去买");
            var bought = await StockBaitAsync(bait, string.Empty, BaitTarget(request.Quantity), new FishingExecutionOptions(), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _logger.Information($"[Fishing] In place: bait {bait}: {bought.Disposition} {bought.Detail}");
            if (bought.Disposition != ExternalRunDisposition.Completed)
            {
                why = $"没买到鱼饵：{bought.Detail}";
                // Whatever was bought or not is unknown: no second purchase on top.
                if (bought.Disposition == ExternalRunDisposition.Indeterminate)
                    return (0, why);
                continue;
            }

            if (request.GoBack is { } back && await back(cancellationToken).ConfigureAwait(false) is { } lost)
                return (0, $"买完鱼饵没能回到钓点：{lost}");
            return (bait, null);
        }

        return (0, why ?? "没有鱼饵。");
    }

    /// <summary>Null once a cast is possible: here, else at a recorded place to stand nearby.</summary>
    private async Task<string?> ReadyHereAsync(
        IInPlaceFishingService fisher, IFishingPositionService positions, FishSpotSnapshot? spot, CancellationToken cancellationToken)
    {
        var problem = await fisher.FaceWaterAsync(cancellationToken).ConfigureAwait(false);
        if (problem is null || await positions.GetPlayerPositionAsync(cancellationToken).ConfigureAwait(false) is not { } here)
            return problem;
        foreach (var stand in InPlaceSpots.Stands(spot, here).Take(MaxStandAttempts))
        {
            _logger.Information($"[Fishing] In place: no cast at {here:0.0} ({problem}); trying {ToVector3(stand):0.0}.");
            if (await WalkToAsync(positions, ToVector3(stand), StandTolerance, cancellationToken).ConfigureAwait(false) is null
                && await positions.PrepareToFishAsync(0, stand.Rotation, cancellationToken).ConfigureAwait(false) is null)
                return null;
        }

        return problem;
    }

    /// <summary>Spot alert: another recorded place to stand, else a few steps along the water.</summary>
    private async Task<bool> MoveOnAsync(
        IInPlaceFishingService fisher, IFishingPositionService positions, FishSpotSnapshot? spot, CancellationToken cancellationToken)
    {
        if (await positions.GetPlayerPositionAsync(cancellationToken).ConfigureAwait(false) is not { } from)
            return false;
        OperationProgress.Report("钓鱼：鱼群警惕，换个位置");
        foreach (var stand in InPlaceSpots.Stands(spot, from, RelocateDistance).Take(MaxStandAttempts))
        {
            if (await WalkToAsync(positions, ToVector3(stand), StandTolerance, cancellationToken).ConfigureAwait(false) is null
                && await positions.PrepareToFishAsync(0, stand.Rotation, cancellationToken).ConfigureAwait(false) is null)
                return true;
        }

        foreach (var angle in FishingFacings.Around(Random.Shared.NextSingle() * MathF.Tau).Take(4))
        {
            var to = from + (new Vector3(MathF.Sin(angle), 0f, MathF.Cos(angle)) * InPlaceStep);
            if (await positions.ResolveStandPointAsync(to, 0f, cancellationToken).ConfigureAwait(false) is not { } ground
                || Vector3.Distance(ground, from) is < RelocateDistance or > InPlaceStep * 2f)
                continue;
            if (!await _navigator.TravelTo(ground, cancellationToken: cancellationToken).ConfigureAwait(false))
                continue;
            if (await fisher.FaceWaterAsync(cancellationToken).ConfigureAwait(false) is null)
                return true;
        }

        // Back to where the rod worked; the alert may have passed meanwhile.
        _logger.Information($"[Fishing] In place: no other place found; back to {from:0.0}.");
        await _navigator.TravelTo(from, cancellationToken: cancellationToken).ConfigureAwait(false);
        return true;
    }
}
