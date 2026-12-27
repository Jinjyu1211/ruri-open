using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Core.Integrations;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Fish spots, initial bait and best-window spot from the built-in engine's ported fish
/// database, so fishing no longer needs GatherBuddyReborn installed. Ruri's built-in fisher does the
/// actual fishing. Shares the engine owned by <see cref="BuiltInGatheringAdapter"/> and never
/// disposes it.
/// </summary>
public sealed class BuiltInFishingDataProvider : IFishingDataProvider
{
    private const string IntegrationName = "鱼类数据";
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly IBuiltInGatheringEngine _engine;
    private IntegrationStatus _status = IntegrationStatus.Unavailable(IntegrationName, "尚未检测鱼类数据。");
    private bool _disposed;

    internal BuiltInFishingDataProvider(IFramework framework, IPluginLog log, IBuiltInGatheringEngine engine)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public IntegrationStatus GetStatus() => Volatile.Read(ref _status);

    public async Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            var status = await _framework.Run(
                    () => _engine.TryEnsureCreated(out var detail)
                        ? IntegrationStatus.Available(IntegrationName, isBusy: false, detail: detail)
                        : IntegrationStatus.Unavailable(IntegrationName, detail),
                    cancellationToken)
                .ConfigureAwait(false);
            Volatile.Write(ref _status, status);
            return status;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[BuiltInFishData] Probe failed.");
            var status = IntegrationStatus.Unavailable(IntegrationName, $"鱼类数据检测失败：{ex.GetType().Name}: {ex.Message}");
            Volatile.Write(ref _status, status);
            return status;
        }
    }

    public async Task<FishLocationResult> GetFishLocationAsync(
        FishLocationQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            return await _framework.Run(
                    () => _engine.TryEnsureCreated(out var detail)
                        ? _engine.GetFishLocation(query)
                        : FishLocationResult.Unavailable(detail),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[BuiltInFishData] Fish location query failed.");
            return FishLocationResult.Unavailable($"鱼类数据读取失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Volatile.Write(ref _status, IntegrationStatus.Unavailable(IntegrationName, "已释放。"));
    }
}
