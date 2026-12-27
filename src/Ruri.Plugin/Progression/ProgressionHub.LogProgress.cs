using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.ProgressionRuns;

/// <summary>
/// Log cards show progress without a manual check: previews refresh in the background and runs
/// publish where they are (otherwise the card shows no progress).
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Where a crafting/gathering log run is. Kind is "craft" or "gather".</summary>
    public sealed record LogRunProgress(
        string Kind, uint JobId, int Index, int Total, string Current, int Completed, int Failed, int Discarded, bool Finished);

    private volatile LogRunProgress? _logRun;
    public LogRunProgress? LogRun => _logRun;

    private int _previewInFlight;
    private long _previewRetryAt;
    private static readonly TimeSpan PreviewMaxAge = TimeSpan.FromSeconds(60);

    /// <summary>Reads the crafting log state in the background unless a fresh one for these settings exists.</summary>
    public void RefreshCraftingLogPreview(CraftingLogRequest request)
    {
        if (_craftingLogPreview is { } current && current.Matches(request) && DateTimeOffset.UtcNow - current.ReadAt < PreviewMaxAge)
            return;
        StartPreview(ct => PreviewCraftingLogAsync(request, ct));
    }

    /// <summary>Reads the gathering log state in the background unless a fresh one for these settings exists.</summary>
    public void RefreshGatheringLogPreview(GatheringLogRequest request)
    {
        if (_logPreview is { } current && current.Matches(request) && DateTimeOffset.UtcNow - current.ReadAt < PreviewMaxAge)
            return;
        StartPreview(ct => PreviewGatheringLogAsync(request, ct));
    }

    private void StartPreview(Func<CancellationToken, Task> read)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref _previewRetryAt)
            || Interlocked.CompareExchange(ref _previewInFlight, 1, 0) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await read(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Not logged in yet, catalog still loading...: try again a little later.
                Interlocked.Exchange(ref _previewRetryAt, Environment.TickCount64 + 10_000);
                _log.Debug($"[Progression] Background log preview failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _previewInFlight, 0);
            }
        });
    }
}
