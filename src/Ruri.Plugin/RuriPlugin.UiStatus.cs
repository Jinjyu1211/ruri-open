using System;
using System.Collections.Generic;
using System.Threading;
using Ruri.Core.Integrations;
using Ruri.Core.Timing;
using Ruri.Ui.Policy;

namespace Ruri;

// Read-only status the main window shows for modules and plugins that have no IntegrationStatus
// of their own. The main window reads these every frame, so IPC / plugin-list probes are cached.
public sealed partial class RuriPlugin
{
    private static readonly TimeSpan UiStatusCacheInterval = TimeSpan.FromSeconds(1);

    private sealed record CachedStatus(IntegrationStatus Status, DateTime ProbedAt);

    private CachedStatus? _promeRotationStatusCache;
    private CachedStatus? _autoRetainerStatusCache;

    internal IntegrationStatus PromeRotationStatus
        => Cached(ref _promeRotationStatusCache, () => IntegrationOverviewPolicy.FromCombat(_promeRotationService.GetStatus()));

    internal IntegrationStatus LifestreamStatus => _lifestreamNavigator.GetStatus();

    internal IntegrationStatus AutoRetainerStatus
        => Cached(ref _autoRetainerStatusCache, () => PluginLoadedStatus("AutoRetainer", "雇员探险到点时由 AutoRetainer 处理"));

    internal CosmicUiStatus? CosmicStatus
    {
        get
        {
            if (_cosmicHost?.Module is not { } module)
                return null;
            var engine = module.Engine;
            var dependencies = new List<CosmicDependency>();
            foreach (var (name, purpose, required, available, status) in module.Dependencies())
                dependencies.Add(new CosmicDependency(name, purpose, required, available, status));
            return new CosmicUiStatus(engine.IsRunning, engine.LiveEnabled, engine.StatusText, engine.DisplayStopReason, dependencies);
        }
    }

    internal void OpenCosmicPage(string page) => _cosmicHost?.OpenPage(page);

    internal void StopCosmic(string reason) => _cosmicHost?.Stop(reason);

    private IntegrationStatus PluginLoadedStatus(string internalName, string detail)
    {
        try
        {
            foreach (var plugin in _pluginInterface.InstalledPlugins)
            {
                if (plugin.IsLoaded && string.Equals(plugin.InternalName, internalName, StringComparison.OrdinalIgnoreCase))
                    return IntegrationStatus.Available(internalName, false, plugin.Version?.ToString(), detail);
            }
        }
        catch (Exception ex)
        {
            return IntegrationStatus.Unavailable(internalName, $"无法读取插件列表：{ex.GetType().Name}");
        }

        return IntegrationStatus.Unavailable(internalName, "未安装或未启用");
    }

    private static IntegrationStatus Cached(ref CachedStatus? cache, Func<IntegrationStatus> probe)
    {
        var now = MonotonicClock.UtcNow;
        if (Volatile.Read(ref cache) is { } cached && now - cached.ProbedAt < UiStatusCacheInterval)
            return cached.Status;

        var status = probe();
        Volatile.Write(ref cache, new CachedStatus(status, now));
        return status;
    }
}
