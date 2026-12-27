using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Integrations;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Gathering;

namespace Ruri.Adapters.Dalamud;

/// <summary>Fish catch data from the built-in engine (fish database ported from GatherBuddyReborn).</summary>
public interface IBuiltInFishCatalog
{
    /// <summary>Framework thread only. Creates the engine if needed; never picks a best window.</summary>
    bool TryGetFish(uint itemId, out FishInfo? info, out string detail);

    /// <summary>Framework thread only. Remembers where a fish was landed at a line-fishing spot; no-op without an engine.</summary>
    void LearnFishingStandPoint(uint spotId, System.Numerics.Vector3 position, float rotation);
}

/// <summary>Production wiring: real engine and live GatherBuddyReborn conflict check.</summary>
public sealed partial class BuiltInGatheringAdapter
{
    /// <summary>Current engine settings (read from disk if the engine has not started yet).</summary>
    public GatheringSettings GetSettings()
        => ((LazyGatheringEngine)_engine).GetSettings();

    /// <summary>Saves settings; a running engine picks them up for its next decision.</summary>
    public void SaveSettings(GatheringSettings settings)
        => ((LazyGatheringEngine)_engine).SaveSettings(settings);

    /// <summary>Fish catch data from the same engine instance this adapter gathers with.</summary>
    public IBuiltInFishCatalog? FishCatalog
        => _engine as IBuiltInFishCatalog;

    public BuiltInGatheringAdapter(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IInventoryProvider inventory,
        IPluginLog log,
        LifestreamIpcNavigator lifestream,
        Func<GatherCompletionDestination> getReturnDestination,
        IGatheringUiCloser? gatheringUiCloser = null)
        : this(
            framework,
            inventory,
            log,
            new LazyGatheringEngine(pluginInterface, log),
            CreateExternalGatherBuddyProbe(pluginInterface),
            DefaultPollInterval,
            getReturnDestination,
            lifestream.ReturnAfterGatherAsync,
            gatheringUiCloser)
    {
    }

    private static Func<bool> CreateExternalGatherBuddyProbe(IDalamudPluginInterface pluginInterface)
    {
        ICallGateSubscriber<bool> isEnabled = pluginInterface.GetIpcSubscriber<bool>($"{GatherBuddyInternalName}.IsAutoGatherEnabled");
        return () =>
        {
            var plugin = pluginInterface.InstalledPlugins.FirstOrDefault(p =>
                string.Equals(p.InternalName, GatherBuddyInternalName, StringComparison.Ordinal));
            if (plugin is not { IsLoaded: true })
                return false;
            try
            {
                return isEnabled.InvokeFunc();
            }
            catch
            {
                // Older builds without the IPC cannot be checked; treat as idle.
                return false;
            }
        };
    }
}

/// <summary>
/// Creates the engine on first use (on the framework thread) instead of at plugin load, so a
/// game-data failure only disables gathering and is retried at most every 30 seconds.
/// </summary>
internal sealed class LazyGatheringEngine : IBuiltInGatheringEngine, IBuiltInFishCatalog
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IPluginLog _log;
    private readonly GatheringEngineServices? _services;
    private readonly string? _servicesError;
    private GatheringEngine? _engine;
    private string? _createError;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private bool _disposed;
    private GatheringSettings? _settings;

    public LazyGatheringEngine(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        _pluginInterface = pluginInterface;
        _log = log;
        // Resolved here, at plugin load: Create<T> must not run on the framework thread, where the
        // lazy engine creation below happens (it froze the game when it did).
        try
        {
            _services = GatheringEngine.ResolveServices(pluginInterface);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[BuiltInGather] Service resolution failed.");
            _servicesError = $"采集引擎服务初始化失败：{ex.GetType().Name}: {ex.Message}";
        }
    }

    public TimeSpan? TimeUntilGatherable(uint itemId)
        => _disposed ? null : _engine?.TimeUntilGatherable(itemId);

    public GatherAvailability? PreviewGather(uint itemId)
        => _disposed ? null : _engine?.PreviewGather(itemId);

    public bool TryEnsureCreated(out string detail)
    {
        if (_disposed)
        {
            detail = "采集引擎已释放。";
            return false;
        }

        if (_engine != null)
        {
            detail = $"已载入 {_engine.GatherableCount} 种可采集物品。";
            return true;
        }

        var now = MonotonicClock.UtcNowOffset;
        if (_createError != null && now - _lastAttempt < RetryDelay)
        {
            detail = _createError;
            return false;
        }

        if (_services == null)
        {
            detail = _servicesError ?? "采集引擎服务不可用。";
            return false;
        }

        _lastAttempt = now;
        try
        {
            _engine = GatheringEngine.Create(_pluginInterface, _services);
            _createError = null;
            detail = $"已载入 {_engine.GatherableCount} 种可采集物品。";
            _log.Information($"[BuiltInGather] Engine created: {detail}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[BuiltInGather] Engine creation failed.");
            _createError = $"采集引擎初始化失败：{ex.GetType().Name}: {ex.Message}";
            detail = _createError;
            return false;
        }
    }

    public bool IsEnabled => _engine?.IsEnabled == true;

    public bool IsWaiting => _engine?.IsWaiting == true;

    public GatherInterruptState InterruptState => _engine?.InterruptState ?? GatherInterruptState.Busy;

    public string StatusText => _engine?.StatusText ?? "未初始化";

    public string? LastError => _engine?.LastError;

    public string? UnavailableReason => _engine?.UnavailableReason;

    public bool IsNavigationAvailable => _engine?.IsNavigationAvailable == true;

    public bool TryStart(uint itemId, int quantity, int minimumCollectability, out string detail)
        => TryStart(itemId, quantity, minimumCollectability, [], out detail);

    public bool TryStart(uint itemId, int quantity, int minimumCollectability, IReadOnlyCollection<uint> bonusItemIds, out string detail)
    {
        if (_engine == null)
        {
            detail = _createError ?? "采集引擎未初始化。";
            return false;
        }

        return _engine.TryStart(itemId, quantity, minimumCollectability, bonusItemIds, out detail);
    }

    public bool TryStart(uint itemId, int quantity, int minimumCollectability, GatherStartOptions options, out string detail)
    {
        if (_engine == null)
        {
            detail = _createError ?? "采集引擎未初始化。";
            return false;
        }

        return _engine.TryStart(itemId, quantity, minimumCollectability, options, out detail);
    }

    public bool LeavesDutyBeforeEnding => _engine?.LeavesDutyBeforeEnding == true;

    public void Stop()
        => _engine?.Stop();

    public GatheringSettings GetSettings()
        => _engine?.Settings ?? (_settings ??= GatheringSettings.Load(_pluginInterface.ConfigDirectory));

    public void SaveSettings(GatheringSettings settings)
    {
        _settings = settings;
        if (_engine != null)
            _engine.SaveSettings(settings);
        else
            settings.Save(_pluginInterface.ConfigDirectory);
    }

    public bool TryGetFish(uint itemId, out FishInfo? info, out string detail)
    {
        info = null;
        if (!TryEnsureCreated(out detail))
            return false;
        return _engine!.TryGetFish(itemId, preferBestWindow: false, out info, out detail);
    }

    public void LearnFishingStandPoint(uint spotId, System.Numerics.Vector3 position, float rotation)
    {
        if (!_disposed)
            _engine?.LearnFishingStandPoint(spotId, position, rotation);
    }

    public FishLocationResult GetFishLocation(FishLocationQuery query)
    {
        if (_engine == null)
            return FishLocationResult.Unavailable(_createError ?? "采集引擎未初始化。");
        if (!_engine.TryGetFish(query.ItemId, query.PreferBestCurrentWindow, out var fish, out var detail) || fish == null)
            return FishLocationResult.Unavailable(detail);

        var spots = fish.Spots.Select(ToSnapshot).ToArray();
        var best = fish.BestSpot == null ? null : spots.FirstOrDefault(s => s.SpotId == fish.BestSpot.SpotId);

        // Predators (Fisher's Intuition) are fished first, often with their own bait.
        var extraBaits = fish.Predators
            .Select(p => _engine.TryGetFish(p.ItemId, false, out var predator, out _) ? predator?.InitialBaitId ?? 0 : 0)
            .Where(id => id != 0 && id != fish.InitialBaitId)
            .Distinct()
            .ToArray();
        return FishLocationResult.Available(new FishLocationSnapshot(
            fish.ItemId,
            fish.Name,
            fish.InitialBaitId,
            fish.InitialBaitName,
            best ?? spots.FirstOrDefault(),
            spots)
        {
            AdditionalBaitIds = extraBaits,
        });
    }

    private static FishSpotSnapshot ToSnapshot(FishSpotInfo spot)
    {
        // Stand points where players fished this spot first (line fishing), then recorded node
        // points (spearfishing), else the map marker (centre of the water, Y=0).
        var positions = spot.StandPoints
            .Select(p => new FishingWorldPosition(p.Position.X, p.Position.Y, p.Position.Z, p.Rotation,
                p.Learned ? "本机钓鱼记录" : "GBR 钓鱼记录") { Kind = FishingPositionKind.Stand })
            .ToList();
        if (positions.Count == 0)
            positions.AddRange(spot.RecordedPositions
                .Select(p => new FishingWorldPosition(p.X, p.Y, p.Z, 0, "鱼类数据") { Kind = FishingPositionKind.Node }));
        if (spot.MapMarkerPosition is { } marker)
            positions.Add(new FishingWorldPosition(marker.X, 0, marker.Z, 0, "鱼类数据 map marker") { Kind = FishingPositionKind.Marker });

        return new FishSpotSnapshot(
            spot.SpotId,
            spot.Name,
            spot.TerritoryId,
            spot.MapId,
            spot.IntegralX,
            spot.IntegralY,
            spot.Radius,
            spot.AetheryteId,
            spot.AetheryteName,
            positions,
            spot.Window is not { } window || window.IsAlways
                ? null
                : new FishingWindowSnapshot(
                    window.IsNever ? null : window.Start,
                    window.IsNever ? null : window.End,
                    window.Contains(DateTimeOffset.UtcNow)))
        {
            TerritoryName = spot.TerritoryName,
        };
    }

    public void Dispose()
    {
        _disposed = true;
        _engine?.Dispose();
        _engine = null;
    }
}
