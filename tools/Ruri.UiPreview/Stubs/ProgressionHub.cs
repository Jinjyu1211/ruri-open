using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Inventory;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

internal sealed record GainPreviewRow(string Name, int Quantity, GainDisposition Action, string Reason);

internal sealed record RetainerOrganizePreview(
    IReadOnlyList<string> Moves,
    IReadOnlyList<string> Skipped,
    IReadOnlyList<string> Holdings,
    IReadOnlyList<string> Uncached);

/// <summary>
/// Offline-preview stand-in for the plugin's ProgressionHub (which needs the game). Same surface
/// the 练级 / 票据 pages use; the fake host returns null for it, so the pages show their
/// "not loaded" states.
/// </summary>
internal sealed class ProgressionHub
{
    public sealed record CollectableRouteRequest(uint JobId, uint ScripItemId, int TargetScrips, uint AppraiserTerritory, uint ExchangeItemId);

    public sealed record GatheringLogRequest(uint JobId, bool IncludeTimed, bool IncludeFolklore, bool Discard, int MinFreeSlots, IReadOnlyCollection<uint> KeepItems)
    {
        public int MaxItems { get; init; } = 200;
    }

    public sealed record GatheringLogPreview(int Total, int Done, GatheringLogPlan Plan)
    {
        public uint JobId { get; init; }
    }

    public sealed record LogRunProgress(
        string Kind, uint JobId, int Index, int Total, string Current, int Completed, int Failed, int Discarded, bool Finished);

    public LogRunProgress? LogRun { get; set; }

    public void RefreshCraftingLogPreview(CraftingLogRequest request)
    {
    }

    public void RefreshGatheringLogPreview(GatheringLogRequest request)
    {
    }

    public sealed record CraftingLogRequest(uint JobId, bool IncludeExpert, bool IncludeMasterBooks, bool Discard, int MinFreeSlots, IReadOnlyCollection<uint> KeepItems)
    {
        public int MaxItems { get; init; } = 20;
    }

    public sealed record CraftingLogPreview(int Total, int Done, CraftingLogPlan Plan)
    {
        public uint JobId { get; init; }
    }

    public CraftingLogPreview? LastCraftingLogPreview => null;

    public Task<CraftingLogPreview> PreviewCraftingLogAsync(CraftingLogRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<string> RunCraftingLogAsync(CraftingLogRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public string Status => "空闲";

    public Task<string> TrackGainsAsync(string name, Func<CancellationToken, Task<string>> work, CancellationToken cancellationToken)
        => work(cancellationToken);

    public IReadOnlyList<CurrencyBalance> Balances => [];
    public ProgressionCatalogs Catalogs => ProgressionCatalogs.Empty;
    public bool CatalogsReady => true;
    public string? CatalogError => null;
    public GatheringLogPreview? LastLogPreview => null;

    public int Balance(uint itemId) => 0;

    public Task<ProgressionCatalogs> CatalogsAsync() => Task.FromResult(ProgressionCatalogs.Empty);

    public Task<IReadOnlyList<CurrencyBalance>> RefreshBalancesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<CurrencyBalance>>([]);

    public Task<string> RunDohDolLevelingAsync(DohDolLevelingSettings settings, bool buyGear, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<GatheringLogPreview> PreviewGatheringLogAsync(GatheringLogRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<string> RunGatheringLogAsync(GatheringLogRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<string> RunCollectableRouteAsync(CollectableRouteRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<int> HandInCollectablesAsync(ProgressionCatalogs catalogs, uint jobId, uint territory, CancellationToken cancellationToken, bool dryRun = false)
        => throw new NotSupportedException();

    public Task<string> ExchangeAsync(ExchangeOffer offer, int quantity, CancellationToken cancellationToken, uint vendorOverride = 0)
        => throw new NotSupportedException();

    // ---- 传承录与秘籍 ----
    public sealed record BookRunRequest(IReadOnlyCollection<string> Keys, bool EarnScrips, uint CrafterJob, uint GathererJob, uint AppraiserTerritory);

    public Task<IReadOnlyList<Ruri.Core.Progression.BookEntry>> ReadBooksAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Ruri.Core.Progression.BookEntry>>([]);

    public Task<string> RunBooksAsync(BookRunRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    // ---- 老主顾 ----
    public Ruri.Core.Dailies.CustomDeliveryView? LastCustomDeliveries { get; set; }

    public Task<string> PreviewCustomDeliveriesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<string> RunCustomDeliveriesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    // ---- 改价 ----
    public bool RepriceAvailable { get; set; }
    public RepriceReport? LastReprice { get; set; }

    public Task<string> RepriceAsync(bool go, RepriceFilter filter, int maxChanges, CancellationToken cancellationToken) => throw new NotSupportedException();

    // ---- 清理新物品 ----
    public IReadOnlyList<GainPreviewRow> LastGainPreview { get; set; } = [];

    public Task<string> CleanGainsAsync(bool go, CancellationToken cancellationToken, string? startingRun = null) => throw new NotSupportedException();

    // ---- 整理 ----
    public bool RetainersAvailable { get; set; }
    public RetainerOrganizePreview? LastRetainerPreview => null;
    public string CategoryName(uint categoryId) => $"分类 {categoryId}";

    public Task<RetainerOrganizePreview> PreviewRetainerOrganizeAsync(RetainerOrganizeSettings settings, IReadOnlySet<uint> orderMaterials, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<string> RunRetainerOrganizeAsync(RetainerOrganizeSettings settings, IReadOnlySet<uint> orderMaterials, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}
