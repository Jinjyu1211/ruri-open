using System;
using System.Diagnostics;
using System.Numerics;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Ruri.Gathering.Data;
using Ruri.Core.Models;
using Ruri.Gathering.Fishing;
using Ruri.Gathering.Game;
using Ruri.Gathering.Runtime;

namespace Ruri.Gathering;

/// <summary>
/// Ruri's built-in land gathering engine and fish data. Written for Ruri; GatherBuddyReborn
/// served as the behaviour reference and its node coordinates, stand offsets and fish
/// database are bundled as data (see NOTICE.md). Every member must be called on the framework
/// thread. One gather target runs at a time; callers own inventory verification and timeouts.
/// </summary>
public sealed partial class GatheringEngine : IDisposable
{
    private readonly GatheringEngineServices _services;
    private readonly GatheringCatalog  _catalog;
    private readonly NodePositions     _positions;
    private readonly FishCatalog       _fish;
    private readonly FishingSpotPositions _fishingPositions;
    private readonly GatherController  _controller;
    private readonly Vnavmesh          _nav;
    private GatheringSettings          _settings;
    private bool                       _disposed;
    private bool                       _subscribed;

    private GatheringEngine(IDalamudPluginInterface pluginInterface, GatheringEngineServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        var watch = Stopwatch.StartNew();
        var data  = _services.Data;
        _settings  = GatheringSettings.Load(pluginInterface.ConfigDirectory);
        _catalog   = GatheringCatalog.Load(data);
        _positions = NodePositions.Load(pluginInterface.ConfigDirectory);
        _fishingPositions = FishingSpotPositions.Load(pluginInterface.ConfigDirectory);
        _fish      = FishCatalog.Load(data, _catalog, WeatherForecast.Load(data), _positions, _fishingPositions);
        var skills = new SkillBook(data);
        _nav       = new Vnavmesh(pluginInterface);
        var client = new GameClient(_services.ClientState, _services.Objects, _services.Condition, _services.GameGui, _services.Targets);
        _controller = new GatherController(_catalog, _positions, skills, client, _nav, _services.Log, () => _settings,
            new LifestreamBridge(pluginInterface), new AutoRetainerBridge(pluginInterface));
        _services.Log.Information(
            $"[RuriGather] Loaded {_catalog.Items.Count} gatherables, {_catalog.Nodes.Count} nodes, {_positions.PointCount} point positions, "
          + $"{_fish.Count} fish ({_fish.StandSpotCount}/{_fish.LineSpotCount} fishing spots with stand positions) in {watch.ElapsedMilliseconds} ms; "
          + $"{skills.MissingCount} skill rows missing.");
    }

    /// <summary>
    /// Resolves the Dalamud services the engine needs. Call this at plugin load, never on the framework
    /// thread: <see cref="IDalamudPluginInterface.Create{T}"/> blocks on Dalamud's async service
    /// container, and doing that from a framework callback froze the game (2026-10-20).
    /// </summary>
    public static GatheringEngineServices ResolveServices(IDalamudPluginInterface pluginInterface)
        => (pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface))).Create<GatheringEngineServices>()
           ?? throw new InvalidOperationException("Dalamud services unavailable.");

    /// <summary>Loads game data; the framework tick runs only while a target is active. Throws on failure.</summary>
    public static GatheringEngine Create(IDalamudPluginInterface pluginInterface, GatheringEngineServices services)
        => new(pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface)), services);

    public bool IsEnabled
        => !_disposed && _controller.Enabled;

    /// <summary>True while the engine idles because its target node is not up yet (timed node).</summary>
    public bool IsWaiting
        => !_disposed && _controller.Waiting;

    /// <summary>Whether the current run can be stopped right now.</summary>
    public Ruri.Core.Integrations.GatherInterruptState InterruptState
        => _disposed ? Ruri.Core.Integrations.GatherInterruptState.Busy : _controller.InterruptState;

    public string StatusText
        => _disposed ? "已释放" : _controller.Status;

    /// <summary>Zero when the item can be gathered now, the wait for its next window, or null.</summary>
    public TimeSpan? TimeUntilGatherable(uint itemId)
        => _disposed ? null : _controller.TimeUntilGatherable(itemId);

    /// <summary>Wait, same-zone and same-job flags for the item's best node, or null.</summary>
    public Ruri.Core.Integrations.GatherAvailability? PreviewGather(uint itemId)
        => _disposed ? null : _controller.PreviewGather(itemId);

    /// <summary>The run is inside the Diadem and leaves it by itself before it ends.</summary>
    public bool LeavesDutyBeforeEnding
        => !_disposed && _controller.LeavesDutyBeforeEnding;

    /// <summary>Why the last run stopped early, or null.</summary>
    public string? LastError
        => _controller.LastError;

    /// <summary>Why the running item's timed node is skipped for its current window, or null.</summary>
    public string? UnavailableReason
        => _disposed ? null : _controller.UnavailableReason;

    /// <summary>Navex or vnavmesh is required for movement.</summary>
    public bool IsNavigationAvailable
        => _nav.IsLoaded;

    public int GatherableCount
        => _catalog.Items.Count;

    public GatheringSettings Settings
        => _settings;

    /// <summary>
    /// Starts gathering <paramref name="quantity"/> more of <paramref name="itemId"/> on top of the
    /// current bag count. Returns false, with nothing started, when the engine refuses.
    /// </summary>
    public bool TryStart(uint itemId, int quantity, int minimumCollectability, out string detail)
        => TryStart(itemId, quantity, minimumCollectability, [], out detail);

    /// <summary>As above; <paramref name="bonusItemIds"/> are taken once each from nodes visited anyway.</summary>
    public bool TryStart(uint itemId, int quantity, int minimumCollectability, IReadOnlyCollection<uint> bonusItemIds, out string detail)
        => TryStart(itemId, quantity, minimumCollectability, new Ruri.Core.Integrations.GatherStartOptions { BonusItemIds = bonusItemIds }, out detail);

    public bool TryStart(uint itemId, int quantity, int minimumCollectability, Ruri.Core.Integrations.GatherStartOptions options, out string detail)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (quantity < 1)
        {
            detail = $"采集数量无效：{quantity}。";
            return false;
        }

        if (!_controller.Start(itemId, quantity, minimumCollectability, options, out detail))
            return false;
        Subscribe();
        return true;
    }

    /// <summary>Stops the engine and clears the target. Safe to call repeatedly.</summary>
    public void Stop()
    {
        if (_disposed)
            return;
        _controller.Stop();
        Unsubscribe();
    }

    /// <summary>Fish metadata (spots, bait, catch data); framework thread only.</summary>
    public bool TryGetFish(uint itemId, bool preferBestWindow, out FishInfo? info, out string detail)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _fish.TryGet(itemId, preferBestWindow, DateTimeOffset.UtcNow, out info, out detail);
    }

    /// <summary>Remembers where a fish was landed at a line-fishing spot (tried first next time); framework thread only.</summary>
    public void LearnFishingStandPoint(uint spotId, Vector3 position, float rotation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_fishingPositions.Learn(spotId, position, rotation))
            _fishingPositions.SaveLearned();
    }

    public void SaveSettings(GatheringSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.Save(_services.PluginInterface.ConfigDirectory);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Unsubscribe();
        _controller.Stop();
        _positions.SaveLearned();
        _fishingPositions.SaveLearned();
    }

    /// <summary>The framework tick only runs while a target is active.</summary>
    private void Subscribe()
    {
        if (_subscribed)
            return;
        _subscribed = true;
        _services.Framework.Update += OnUpdate;
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
            return;
        _subscribed = false;
        _services.Framework.Update -= OnUpdate;
    }

    private void OnUpdate(IFramework framework)
    {
        _controller.Tick();
        if (!_controller.Enabled)
            Unsubscribe();
    }
}

/// <summary>Dalamud services for <see cref="GatheringEngine"/>; resolve with <see cref="GatheringEngine.ResolveServices"/>.</summary>
// Constructor injection: Dalamud injects [PluginService] properties before running the
// constructor, so "= null!" property initializers would wipe them back to null.
public sealed class GatheringEngineServices(
    IDalamudPluginInterface pluginInterface,
    IDataManager            data,
    IClientState            clientState,
    IObjectTable            objects,
    ICondition              condition,
    IGameGui                gameGui,
    ITargetManager          targets,
    IFramework              framework,
    IPluginLog              log)
{
    internal IDalamudPluginInterface PluginInterface { get; } = pluginInterface;
    internal IDataManager            Data            { get; } = data;
    internal IClientState            ClientState     { get; } = clientState;
    internal IObjectTable            Objects         { get; } = objects;
    internal ICondition              Condition       { get; } = condition;
    internal IGameGui                GameGui         { get; } = gameGui;
    internal ITargetManager          Targets         { get; } = targets;
    internal IFramework              Framework       { get; } = framework;
    internal IPluginLog              Log             { get; } = log;
}
