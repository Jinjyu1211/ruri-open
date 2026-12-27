using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Inventory;

namespace Ruri.ProgressionRuns;

/// <summary>Preview of 雇员整理 for the 整理 page (bag side live, retainer side from the cache).</summary>
internal sealed record RetainerOrganizePreview(
    IReadOnlyList<string> Moves,
    IReadOnlyList<string> Skipped,
    IReadOnlyList<string> Holdings,
    IReadOnlyList<string> Uncached);

/// <summary>雇员整理 (merge / entrust / withdraw / sort) and withdrawing order materials.</summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Set by the plugin once the retainer services exist; null disables the 整理 cards.</summary>
    public DalamudRetainerInventoryService? RetainerInventory { get; set; }

    public bool RetainersAvailable => RetainerInventory is not null;

    private RetainerOrganizePreview? _lastRetainerPreview;

    public RetainerOrganizePreview? LastRetainerPreview => _lastRetainerPreview;

    /// <summary>ItemUICategory name (for rule rows).</summary>
    public string CategoryName(uint categoryId)
        => _data.GetExcelSheet<Lumina.Excel.Sheets.ItemUICategory>().GetRowOrDefault(categoryId)?.Name.ExtractText() is { Length: > 0 } name
            ? name
            : $"分类 {categoryId}";

    private async Task<RetainerEntrustProtection> BuildProtectionAsync(RetainerOrganizeSettings settings, IReadOnlySet<uint> orderMaterials, CancellationToken cancellationToken)
        => new()
        {
            GearsetItems = await _game.ReadGearsetItemIdsAsync(cancellationToken).ConfigureAwait(false),
            OrderMaterials = orderMaterials,
            KeepItems = settings.KeepItems.ToHashSet(),
            ProtectConsumables = settings.ProtectConsumables,
            ProtectMateria = settings.ProtectMateria,
        };

    public async Task<RetainerOrganizePreview> PreviewRetainerOrganizeAsync(
        RetainerOrganizeSettings settings, IReadOnlySet<uint> orderMaterials, CancellationToken cancellationToken)
    {
        var service = RetainerInventory ?? throw new ProgressionException("雇员功能没有加载。");
        var protection = await BuildProtectionAsync(settings, orderMaterials, cancellationToken).ConfigureAwait(false);
        var plan = await service.PlanOrganizeAsync(settings, protection, cancellationToken).ConfigureAwait(false);
        var (holdings, uncached) = await _game.RunOnFramework(() => (service.CachedHoldings(), service.UncachedRetainers()), cancellationToken).ConfigureAwait(false);
        var preview = new RetainerOrganizePreview(
            plan.Visits.SelectMany(visit => visit.Entrust.GroupBy(static m => (m.Stack.ItemId, m.Name, m.Stack.Hq))
                    .Select(g => $"存入 {visit.Name}：{g.Key.Name}{(g.Key.Hq ? "（HQ）" : string.Empty)} ×{g.Sum(static m => m.Stack.Quantity)}（{g.Count()} 组）")
                    .Concat(visit.Withdraw.Select(a => $"从 {visit.Name} 取出：{ItemName(a.ItemId)}{(a.Hq ? "（HQ）" : string.Empty)} ×{a.Quantity}（整组取，可能多拿）")))
                .ToArray(),
            plan.Skipped,
            holdings.Select(static h => $"{h.Name}{(h.Available ? string.Empty : "（不可用）")}：{h.Items.Count} 种物品").ToArray(),
            uncached);
        _lastRetainerPreview = preview;
        return preview;
    }

    public async Task<string> RunRetainerOrganizeAsync(RetainerOrganizeSettings settings, IReadOnlySet<uint> orderMaterials, CancellationToken cancellationToken)
    {
        var service = RetainerInventory ?? throw new ProgressionException("雇员功能没有加载。");
        var protection = await BuildProtectionAsync(settings, orderMaterials, cancellationToken).ConfigureAwait(false);
        // What comes out of a retainer was the player's before: never a task gain.
        await ExcludeWithdrawnAsync(settings.WithdrawTargets.Select(static t => t.ItemId), cancellationToken).ConfigureAwait(false);
        Report("雇员整理开始");
        var result = await service.OrganizeAsync(settings, protection, cancellationToken).ConfigureAwait(false);
        var text = Describe(result);
        if (!result.Success)
            throw new ProgressionException(text);
        Report(result.Message);
        return text;
    }

    /// <summary>Takes the bag's shortfall of <paramref name="needs"/> out of the retainers.</summary>
    public async Task<RetainerRunResult> WithdrawFromRetainersAsync(IReadOnlyList<RetainerMaterialNeed> needs, bool visitUncached, CancellationToken cancellationToken)
    {
        var service = RetainerInventory ?? throw new ProgressionException("雇员功能没有加载。");
        await ExcludeWithdrawnAsync(needs.Select(static n => n.ItemId), cancellationToken).ConfigureAwait(false);
        Report("从雇员取材料");
        var result = await service.WithdrawAsync(needs, visitUncached, cancellationToken).ConfigureAwait(false);
        Report(result.Message);
        return result;
    }

    private async Task ExcludeWithdrawnAsync(IEnumerable<uint> itemIds, CancellationToken cancellationToken)
    {
        var ids = itemIds.Where(static id => id != 0).Distinct().ToArray();
        if (ids.Length == 0 || !await UseLedgerAsync(cancellationToken).ConfigureAwait(false))
            return;
        foreach (var id in ids)
            ExcludeFromGains(id);
    }

    /// <summary>Test step: one stack of one item into one retainer.</summary>
    public async Task<RetainerRunResult> EntrustOneAsync(
        RetainerOrganizeSettings settings, IReadOnlySet<uint> orderMaterials, uint itemId, string retainerName, CancellationToken cancellationToken)
    {
        var service = RetainerInventory ?? throw new ProgressionException("雇员功能没有加载。");
        var protection = await BuildProtectionAsync(settings, orderMaterials, cancellationToken).ConfigureAwait(false);
        return await service.EntrustOneAsync(itemId, retainerName, protection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Test step: opens one retainer and leaves again, moving nothing.</summary>
    public Task<RetainerRunResult> DumpRetainerAsync(string retainerName, CancellationToken cancellationToken)
        => (RetainerInventory ?? throw new ProgressionException("雇员功能没有加载。")).DumpAsync(retainerName, cancellationToken);

    // ---- 改价 ----

    /// <summary>Set by the plugin; null disables the 改价 card.</summary>
    public DalamudRetainerRepriceService? RetainerReprice { get; set; }

    public bool RepriceAvailable => RetainerReprice is not null;

    /// <summary>The last preview or run; a run needs a fitting preview here.</summary>
    public RepriceReport? LastReprice { get; private set; }

    /// <summary>Looks every listing up, and with <paramref name="go"/> sets the prices of those the last preview showed.</summary>
    public async Task<string> RepriceAsync(bool go, RepriceFilter filter, int maxChanges, CancellationToken cancellationToken)
    {
        var service = RetainerReprice ?? throw new ProgressionException("改价没有加载。");
        IReadOnlySet<RepriceKey>? approved = null;
        if (go)
        {
            var preview = LastReprice;
            if (RepriceRunPolicy.BlockReason(preview, filter, DateTimeOffset.UtcNow) is { } blocked)
                throw new ProgressionException(blocked);
            approved = RepriceRunPolicy.Approved(preview!);
        }

        Report(go ? "改价开始" : "改价预览开始");
        var result = await service.RunAsync(go, filter.ItemId, filter.Retainer, Math.Clamp(maxChanges, 1, RepriceRunPolicy.MaxChangesLimit),
            new RepriceRules(), cancellationToken, approved).ConfigureAwait(false);
        LastReprice = new RepriceReport(go, filter, result.Success, result.Decisions, result.Changed, DateTimeOffset.UtcNow);
        if (!result.Success)
            throw new ProgressionException(result.Message);
        Report(result.Message);
        return result.Message;
    }

    private static string Describe(RetainerRunResult result)
    {
        var notes = result.Notes.Distinct().Take(12).ToArray();
        return notes.Length == 0 ? result.Message : result.Message + "\n" + string.Join("\n", notes);
    }
}
