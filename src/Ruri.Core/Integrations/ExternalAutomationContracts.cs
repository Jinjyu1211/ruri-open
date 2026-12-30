using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Core.Integrations;

/// <summary>
/// Last known health of an optional external automation integration.
/// Status is a cached observation and must not be treated as a reservation of the provider.
/// </summary>
public sealed record IntegrationStatus(
    string IntegrationName,
    bool IsAvailable,
    bool IsBusy,
    string? Version,
    string? Detail,
    DateTimeOffset ObservedAtUtc)
{
    public static IntegrationStatus Available(
        string integrationName,
        bool isBusy,
        string? version = null,
        string? detail = null)
        => new(integrationName, true, isBusy, version, detail, DateTimeOffset.UtcNow);

    public static IntegrationStatus Unavailable(
        string integrationName,
        string detail,
        string? version = null)
        => new(integrationName, false, false, version, detail, DateTimeOffset.UtcNow);
}

/// <summary>Outcome of attempting one external automation run.</summary>
public enum ExternalRunDisposition
{
    /// <summary>The provider was not invoked, so retrying after correcting the reason is safe.</summary>
    Rejected,

    /// <summary>
    /// The adapter observed the provider become busy and later return to idle. This is transport-level
    /// completion only; callers must still confirm the requested inventory/output delta before recording
    /// business success.
    /// </summary>
    Completed,

    /// <summary>The run was cancelled and the adapter observed or requested a safe stop.</summary>
    Cancelled,

    /// <summary>
    /// The provider may have accepted work, but the adapter could not prove a complete busy-to-idle cycle.
    /// The request must not be retried until inventory and game state have been reconciled.
    /// </summary>
    Indeterminate,
}

/// <summary>
/// Machine-readable purchase failure classification. Callers must not parse localized detail
/// text to decide whether an acquisition fallback is safe.
/// </summary>
public enum PurchaseFailureKind
{
    None,
    NoListings,
    PriceCeiling,
    ProviderUnavailable,
    Busy,
    Currency,
    Unknown,
}

/// <summary>Fail-closed result returned by an external automation service.</summary>
public readonly record struct ExternalRunResult(
    ExternalRunDisposition Disposition,
    string? Detail = null,
    PurchaseFailureKind PurchaseFailure = PurchaseFailureKind.None,
    bool Deferred = false)
{
    /// <summary>
    /// The provider stopped early on the caller's terms (the item waits for a timed node, or the
    /// run's time limit was reached) so the caller can do other work first and ask for the rest
    /// later. Items may already have been gathered: the caller reconciles with the inventory.
    /// </summary>
    public static ExternalRunResult Defer(string detail)
        => new(ExternalRunDisposition.Rejected, detail, PurchaseFailureKind.None, Deferred: true);

    public static ExternalRunResult Rejected(
        string detail,
        PurchaseFailureKind purchaseFailure = PurchaseFailureKind.Unknown)
        => new(ExternalRunDisposition.Rejected, detail, purchaseFailure);

    public static ExternalRunResult Completed(string? detail = null)
        => new(ExternalRunDisposition.Completed, detail);

    public static ExternalRunResult Cancelled(string? detail = null)
        => new(ExternalRunDisposition.Cancelled, detail);

    public static ExternalRunResult Indeterminate(string detail)
        => new(ExternalRunDisposition.Indeterminate, detail);
}

/// <summary>Execution shape required by an external gathering provider.</summary>
public enum GatherExecutionMode
{
    /// <summary>Ordinary miner/botanist bulk gathering.</summary>
    Simple,

    /// <summary>Collectable or otherwise constrained gathering that requires the provider's rotation logic.</summary>
    Complex,
}

/// <summary>
/// Complete gathering request passed across the planning/provider boundary. Providers must not
/// infer collectable intent from localized item names or status text.
/// </summary>
public sealed record GatherExecutionRequest(uint ItemId, int Quantity)
{
    public bool Collectable { get; init; }

    public int MinimumCollectability { get; init; }

    public GatheringSourceKind GatheringKind { get; init; } = GatheringSourceKind.Land;

    /// <summary>
    /// Other work is still queued: if the item has to wait for a timed node, the provider may stop
    /// (also in the middle of the request) and return <see cref="ExternalRunResult.Defer"/>.
    /// </summary>
    public bool MayDefer { get; init; }

    /// <summary>
    /// When the soonest other queued gather can start. The provider defers only when this item's
    /// own wait ends clearly later; re-checked on every wait, so a missed window is caught too.
    /// </summary>
    public DateTimeOffset? OtherGatherReadyAt { get; init; }

    /// <summary>How this run fits around timed nodes of other queued gathering; null without any.</summary>
    public GatherSchedule? Schedule { get; init; }

    /// <summary>False when another gather step follows; the post-gather return is skipped.</summary>
    public bool ReturnWhenDone { get; init; } = true;

    /// <summary>
    /// Other (non-collectable) items worth one gather each when a node visited for this item
    /// also offers them: the gathering log takes every missing entry of a node in one visit
    /// instead of leaving after the first (2026-11-22). Never extends the trip by itself.
    /// </summary>
    public System.Collections.Generic.IReadOnlyCollection<uint> BonusItemIds { get; init; } = [];

    /// <summary>
    /// Items that count the same as <see cref="ItemId"/> (云冠群岛 materials of one tier): the quantity is
    /// reached by all of them together, and nodes of any of them are visited.
    /// </summary>
    public System.Collections.Generic.IReadOnlyCollection<uint> AlternativeItemIds { get; init; } = [];

    /// <summary>More gathering follows in the duty the items grow in (云冠群岛): do not leave it at the end.</summary>
    public bool StayInDuty { get; init; }

    public GatherExecutionMode Mode
        => Collectable || MinimumCollectability > 0
            ? GatherExecutionMode.Complex
            : GatherExecutionMode.Simple;
}

/// <summary>How an engine run differs from a plain "n more of this item".</summary>
public sealed record GatherStartOptions
{
    public static readonly GatherStartOptions Default = new();

    public System.Collections.Generic.IReadOnlyCollection<uint> BonusItemIds { get; init; } = [];
    public System.Collections.Generic.IReadOnlyCollection<uint> AlternativeItemIds { get; init; } = [];
    public bool StayInDuty { get; init; }
}

/// <summary>Limits the order layer puts on one gather run so it fits around other queued timed nodes.</summary>
public sealed record GatherSchedule
{
    /// <summary>Stop (and return what was gathered so far) at the next safe moment after this.</summary>
    public DateTimeOffset? YieldAt { get; init; }

    /// <summary>The timed item this run fills the wait for, for the status text; 0 = none.</summary>
    public uint WaitingForItemId { get; init; }

    public DateTimeOffset? WaitingForOpensAt { get; init; }

    /// <summary>Waits up to this are sat out; null uses the provider's default.</summary>
    public TimeSpan? DeferThreshold { get; init; }

    /// <summary>Hand back for a wait of at least this: other work (a craft, fishing) fits into it whole.</summary>
    public TimeSpan? DeferIfWaitAtLeast { get; init; }

    /// <summary>"等待限时采集点 X（还有 n 分钟），先采 Y", or null when this run fills no wait.</summary>
    public string? DescribeFill(uint itemId, DateTimeOffset now)
    {
        if (WaitingForItemId == 0)
            return null;
        var left = WaitingForOpensAt is { } at && at > now
            ? $"（还有 {(int)Math.Ceiling((at - now).TotalMinutes)} 分钟）"
            : string.Empty;
        return $"等待限时采集点 物品 {WaitingForItemId}{left}，先采 物品 {itemId}";
    }
}

/// <summary>Whether a running gather can be stopped right now without wasting a node or breaking a routine.</summary>
public enum GatherInterruptState
{
    /// <summary>Between nodes: travelling, planning or waiting.</summary>
    Free,

    /// <summary>At an open node.</summary>
    AtNode,

    /// <summary>Teleporting, repairing, on a retainer break or inside the Diadem: do not stop here.</summary>
    Busy,
}

/// <summary>
/// Executes one isolated gather request through an optional external gathering plugin.
/// Completed still requires the caller to reconcile its own inventory snapshot.
/// </summary>
public interface IExternalGatheringService : IDisposable
{
    Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default);

    IntegrationStatus GetStatus();

    Task<ExternalRunResult> ExecuteGatherAsync(
        GatherExecutionRequest request,
        CancellationToken cancellationToken = default);

    Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional on a gathering service: when an item can next be gathered (zero = now, null =
/// unknown). The order layer uses it to gather other items first instead of waiting on a
/// timed node.
/// </summary>
public interface IGatheringAvailability
{
    Task<TimeSpan?> TimeUntilGatherableAsync(uint itemId, CancellationToken cancellationToken = default);

    /// <summary>Wait plus whether the best node is in the player's current zone and for the current job.</summary>
    async Task<GatherAvailability?> PreviewGatherAsync(uint itemId, CancellationToken cancellationToken = default)
        => await TimeUntilGatherableAsync(itemId, cancellationToken).ConfigureAwait(false) is { } wait
            ? new GatherAvailability(wait, false, false)
            : null;
}

/// <summary>
/// When an item can next be gathered and whether going there needs a teleport or a job change,
/// so the order layer can chain gathering in the same zone and for the same job.
/// </summary>
public readonly record struct GatherAvailability(TimeSpan Wait, bool InCurrentZone, bool CurrentJob)
{
    /// <summary>End of the current (or next) window; null when the node is always up.</summary>
    public DateTimeOffset? WindowEnd { get; init; }

    /// <summary>The run cannot be stopped in the middle (the Diadem is a duty).</summary>
    public bool Uninterruptible { get; init; }
}

/// <summary>
/// Gathering service the plugin must stop synchronously on unload: <see cref="BeginUnload"/>
/// cancels any run, <see cref="StopOwnedRequestForUnload"/> stops owned work on the framework thread.
/// </summary>
public interface IUnloadAwareGatheringService : IExternalGatheringService
{
    void BeginUnload();

    void StopOwnedRequestForUnload();
}

/// <summary>
/// Reads fishing metadata from the installed GatherBuddyReborn instance. Implementations must
/// preserve missing world positions as unavailable data instead of inventing navigation targets.
/// </summary>
public interface IFishingDataProvider : IDisposable
{
    Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default);

    IntegrationStatus GetStatus();

    Task<FishLocationResult> GetFishLocationAsync(
        FishLocationQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Executes a fishing request through an external fishing provider after navigation and bait
/// preparation have completed. Provider idle is transport state only; callers verify inventory.
/// </summary>
public interface IExternalFishingService : IDisposable
{
    Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default);

    IntegrationStatus GetStatus();

    Task<ExternalRunResult> ExecuteFishingAsync(
        uint itemId,
        int quantity,
        FishingExecutionOptions options,
        CancellationToken cancellationToken = default);

    Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Complete Ruri fishing workflow: bait preparation, location resolution, navigation,
/// provider execution, and inventory-confirmed fish output.
/// </summary>
public interface IFishingAutomationService : IDisposable
{
    Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default);

    IntegrationStatus GetStatus();

    Task<ExternalRunResult> ExecuteFishingOrderAsync(
        uint itemId,
        int quantity,
        FishingExecutionOptions options,
        CancellationToken cancellationToken = default);

    Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Executes one purchase through an installed, user-authorized purchase provider.
/// A completed result must be backed by an observed inventory increase.
/// </summary>
public interface IExternalPurchaseService : IDisposable
{
    Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default);

    IntegrationStatus GetStatus();

    Task<ExternalRunResult> ExecutePurchaseAsync(
        uint itemId,
        int quantity,
        MaterialSourceType source,
        bool isHq,
        int maxUnitPrice,
        CancellationToken cancellationToken = default);

    Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Purchase provider whose readiness depends on the source: Omni Toolbox's market board
/// module (VoidMarketBoard) and NPC shop module (VoidNPCShop) are enabled independently, so
/// the plain <see cref="IExternalPurchaseService.ProbeAsync"/> (market board) must not gate
/// an NPC shop step.
/// </summary>
public interface ISourceAwarePurchaseProbe
{
    Task<IntegrationStatus> ProbeAsync(
        MaterialSourceType source,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Executes one bounded native quick-synthesis batch. Implementations own all client addon
/// callbacks, wait for observable completion, and close their windows before returning.
/// </summary>
public interface IQuickSynthesisService : IDisposable
{
    Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default);

    Task<ExternalRunResult> ExecuteBatchAsync(
        uint recipeId,
        uint classJobId,
        int craftCount,
        CancellationToken cancellationToken = default);

    Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Purchase service capable of honoring a specific same-data-center market world.
/// The base interface remains available for vendor and bait calls without a target.
/// </summary>
public interface ITargetedExternalPurchaseService : IExternalPurchaseService
{
    Task<ExternalRunResult> ExecutePurchaseAsync(
        uint itemId,
        int quantity,
        MaterialSourceType source,
        bool isHq,
        int maxUnitPrice,
        MarketPurchaseTarget? target,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps a sequence of targeted purchases in one travel session and reconciles the player
/// back to the world observed when the batch started.
/// </summary>
public interface IExternalPurchaseBatchService : ITargetedExternalPurchaseService
{
    Task<ExternalRunResult> BeginPurchaseBatchAsync(
        CancellationToken cancellationToken = default);

    Task<ExternalRunResult> CompletePurchaseBatchAsync(
        CancellationToken cancellationToken = default);
}
