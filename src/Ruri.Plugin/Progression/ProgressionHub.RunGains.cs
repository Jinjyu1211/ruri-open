using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Inventory;
using Ruri.Core.Models;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>One item of the 清理新物品 preview.</summary>
internal sealed record GainPreviewRow(string Name, int Quantity, GainDisposition Action, string Reason);

/// <summary>
/// Keeps the list of items ruri's task runs brought in and, when the bag is nearly full, clears only
/// those: collectables to the appraiser, sellable things to a retainer, the rest thrown away.
/// </summary>
internal sealed partial class ProgressionHub
{
    private RunGainLedger? _gainLedger;
    private string? _gainLedgerOwner;

    /// <summary>Directory of the ledger files (null = not kept, nothing is ever cleaned).</summary>
    public string? GainLedgerDirectory { get; set; }

    /// <summary>Name@world of the current character: one ledger each.</summary>
    public Func<CancellationToken, Task<string?>>? GainLedgerOwner { get; set; }

    private string? GainLedgerPath => GainLedgerDirectory is { } dir && _gainLedgerOwner is { Length: > 0 } owner
        ? Path.Combine(dir, $"run-gains-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(owner)))[..12]}.json")
        : null;

    /// <summary>Switches to the current character's ledger; false when the character is unknown.</summary>
    private async Task<bool> UseLedgerAsync(CancellationToken cancellationToken)
    {
        var owner = GainLedgerOwner is { } read ? await read(cancellationToken).ConfigureAwait(false) : null;
        if (string.IsNullOrEmpty(owner))
            return false;
        if (owner != _gainLedgerOwner)
        {
            _gainLedgerOwner = owner;
            _gainLedger = null;
        }

        return GainLedgerPath is not null;
    }

    public Func<bool> GainCleanupEnabled { get; set; } = static () => false;

    /// <summary>Cleaning starts below this many free slots.</summary>
    public int GainCleanupFreeSlots { get; set; } = 5;

    /// <summary>Listings and recent sales on the player's data center.</summary>
    public Func<IReadOnlyCollection<uint>, CancellationToken, Task<IReadOnlyDictionary<uint, GainMarket>>>? GainMarkets { get; set; }

    public Func<IReadOnlyList<RetainerListingLine>, CancellationToken, Task<RetainerListingResult>>? ListOnRetainer { get; set; }

    /// <summary>Item id to the count ruri's production history recorded (bought, made, gathered) since a time.</summary>
    public Func<DateTimeOffset, IReadOnlyDictionary<uint, int>>? ProducedSince { get; set; }

    /// <summary>Items wanted by workbench orders and the keep list.</summary>
    public Func<CancellationToken, Task<IReadOnlySet<uint>>>? GainKeepItems { get; set; }

    private RunGainLedger Ledger
    {
        get
        {
            if (_gainLedger is not null)
                return _gainLedger;
            try
            {
                if (GainLedgerPath is { } path && File.Exists(path))
                    return _gainLedger = new RunGainLedger(JsonSerializer.Deserialize<RunGain[]>(File.ReadAllText(path)));
            }
            catch (Exception ex)
            {
                _log.Warning($"[RunGains] Ledger unreadable, starting empty: {ex.Message}");
            }

            return _gainLedger = new RunGainLedger();
        }
    }

    private void SaveLedger()
    {
        if (GainLedgerPath is not { } path)
            return;
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(Ledger.Gains));
        }
        catch (Exception ex)
        {
            _log.Warning($"[RunGains] Ledger not saved: {ex.Message}");
        }
    }

    /// <summary>The item is being taken from a retainer or an exchange: never a gain, never thrown away.</summary>
    public void ExcludeFromGains(uint itemId)
    {
        Ledger.Exclude(itemId);
        SaveLedger();
    }

    public bool IsExcludedFromGains(uint itemId) => Ledger.IsExcluded(itemId);

    /// <summary>Takes the gains whose name contains <paramref name="namePart"/> out of the cleanup; returns their names.</summary>
    public IReadOnlyList<string> SkipGains(string namePart)
    {
        var ids = Ledger.Gains.Select(static g => g.ItemId).Distinct().Where(id => uint.TryParse(namePart, out var wanted) ? id == wanted : ItemName(id).Contains(namePart, StringComparison.Ordinal)).ToArray();
        foreach (var id in ids)
            Ledger.Exclude(id);
        SaveLedger();
        return ids.Select(ItemName).ToArray();
    }

    /// <summary>Hands everything in the given bag pages (InventoryType 0..3) to the cleanup; the cleanup still keeps what it protects.</summary>
    public async Task<string> HandOverBagPagesAsync(IReadOnlyCollection<int> pages, CancellationToken cancellationToken)
    {
        if (!await UseLedgerAsync(cancellationToken).ConfigureAwait(false))
            return "读不到角色。";
        var bag = await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false);
        var owned = await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false);
        var stacks = bag.Where(s => pages.Contains(s.Container)).ToArray();
        var taken = Ledger.Adopt(stacks, owned, DateTimeOffset.UtcNow);
        SaveLedger();
        var skipped = stacks.Select(static s => s.ItemId).Distinct().Count() - taken.Select(static g => g.ItemId).Distinct().Count();
        return $"第 {string.Join("、", pages.Select(static p => p + 1))} 页交给清理 {taken.Count} 种"
            + (skipped > 0 ? $"，{skipped} 种别处也有，没交" : string.Empty);
    }

    /// <summary>Runs a task; for the listed task runs the bag is cleaned first if needed and what the run brings in is recorded.</summary>
    public Task<string> TrackGainsAsync(string name, Func<CancellationToken, Task<string>> work, CancellationToken cancellationToken)
        => TrackGainsAsync<string>(name, work, cancellationToken);

    /// <summary>
    /// An order run: tracked like a task run, except that the ordered items (<paramref name="ordered"/>) are what
    /// the player asked for and are never recorded as gains.
    /// </summary>
    public Task<T> TrackOrderGainsAsync<T>(IReadOnlyCollection<uint> ordered, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        => TrackGainsAsync(RunGainLedger.OrderRun, ct =>
        {
            foreach (var id in ordered)
                Ledger.Exclude(id);
            return work(ct);
        }, cancellationToken);

    public async Task<T> TrackGainsAsync<T>(string name, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var inPlace = Ruri.Core.Execution.CraftInPlace.Runs.Contains(name) ? Ruri.Core.Execution.CraftInPlace.Begin(name) : null;
        if (!RunGainLedger.TaskRuns.Contains(name))
            return await work(cancellationToken).ConfigureAwait(false);

        // Bookkeeping only: whatever fails in here is logged and the run goes on without the ledger.
        RunGainLedger? ledger = null;
        var startedAt = DateTimeOffset.UtcNow;
        try
        {
            if (await UseLedgerAsync(cancellationToken).ConfigureAwait(false))
            {
                await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
                if (GainCleanupEnabled()
                    && await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < GainCleanupFreeSlots)
                {
                    try
                    {
                        Report(await CleanGainsAsync(go: true, cancellationToken, startingRun: name).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        _log.Warning(ex, "[RunGains] Cleanup failed; the run goes on.");
                    }
                }

                startedAt = DateTimeOffset.UtcNow;
                var current = Ledger;
                current.Begin(await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false));
                ledger = current;
                SaveLedger();
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Warning($"[RunGains] {name} runs without the ledger: {ex.Message}");
        }

        try
        {
            return await work(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (ledger is not null)
                await EndLedgerAsync(ledger, name, startedAt).ConfigureAwait(false);
        }
    }

    private async Task EndLedgerAsync(RunGainLedger ledger, string name, DateTimeOffset startedAt)
    {
        try
        {
            // Another character by now: its bag says nothing about this run.
            if (!await UseLedgerAsync(CancellationToken.None).ConfigureAwait(false) || !ReferenceEquals(Ledger, ledger))
            {
                _log.Warning($"[RunGains] Character changed during {name}; nothing recorded.");
                return;
            }

            ledger.End(await _game.ReadOwnedAsync(CancellationToken.None).ConfigureAwait(false), name, DateTimeOffset.UtcNow,
                ProducedSince?.Invoke(startedAt) ?? new Dictionary<uint, int>());
            SaveLedger();
        }
        catch (Exception ex)
        {
            _log.Warning($"[RunGains] Bag not readable after {name}: {ex.Message}");
        }
        finally
        {
            // No-op after a successful End; otherwise the next run must not start from this one's bag.
            ledger.Abandon();
        }
    }

    private CollectableTierBook? _collectableTiers;

    /// <summary>The lowest collectability every known taker accepts: 收藏品交易员 and the other collectables shops, 天穹街, 老主顾.</summary>
    private CollectableTierBook CollectableTierBookFor(ProgressionCatalogs catalogs)
    {
        if (_collectableTiers is { } known)
            return known;
        var book = new CollectableTierBook();
        foreach (var rows in _data.GetSubrowExcelSheet<Lumina.Excel.Sheets.CollectablesShopItem>())
        {
            foreach (var row in rows)
                book.Add(row.Item.RowId, row.CollectablesShopRefine.ValueNullable?.LowCollectability ?? 0);
        }

        foreach (var entry in catalogs.Collectables.Entries)
            book.Add(entry.ItemId, entry.LowCollectability);
        foreach (var entry in FirmamentEntries)
            book.Add(entry.ItemId, entry.Thresholds.Where(static t => t > 0).DefaultIfEmpty(0).Min());
        foreach (var rows in _data.GetSubrowExcelSheet<Lumina.Excel.Sheets.SatisfactionSupply>())
        {
            foreach (var row in rows)
                book.Add(row.Item.RowId, row.CollectabilityLow);
        }

        return catalogs.Collectables.Entries.Count > 0 ? _collectableTiers = book : book;
    }

    /// <summary>Gained collectables nobody takes (below every known lowest tier): the stacks, only when that is every copy.</summary>
    private async Task<IReadOnlyDictionary<BagKey, IReadOnlyList<BagStack>>> ReadUselessCollectablesAsync(
        IReadOnlyList<RunGain> gains, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        var result = new Dictionary<BagKey, IReadOnlyList<BagStack>>();
        var tiers = CollectableTierBookFor(catalogs);
        foreach (var gain in gains.Where(static g => g.Collectable))
        {
            if (tiers.Lowest(gain.ItemId) is not { } lowest)
                continue;
            var low = (await _game.ReadLowCollectablesAsync(gain.ItemId, lowest, cancellationToken).ConfigureAwait(false))
                .Where(s => s.Hq == gain.Hq).ToArray();
            if (low.Length > 0 && low.Sum(static s => s.Quantity) == gain.Quantity)
                result[gain.Key] = low;
        }

        return result;
    }

    /// <summary>What the last preview would do with each item (empty after a cleanup).</summary>
    public IReadOnlyList<GainPreviewRow> LastGainPreview { get; private set; } = [];

    /// <summary>Plans (and with <paramref name="go"/> carries out) the cleanup of items gained by task runs.</summary>
    /// <param name="startingRun">The run about to start: what it brought in itself in the last day is its own material and stays.</param>
    /// <param name="alsoKeep">Items the caller still needs (the leves of the round), kept whatever run brought them.</param>
    public async Task<string> CleanGainsAsync(bool go, CancellationToken cancellationToken, string? startingRun = null, IReadOnlySet<uint>? alsoKeep = null)
    {
        LastGainPreview = [];
        if (!await UseLedgerAsync(cancellationToken).ConfigureAwait(false))
            return "读不到角色，没有清理。";
        var owned = await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false);
        Ledger.Reconcile(owned);
        SaveLedger();
        var gains = Ledger.Current(owned);
        if (gains.Count == 0)
            return "没有可清理的新物品（只算任务开跑前一个都没有的）。";
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var gearsets = await _game.ReadGearsetItemIdsAsync(cancellationToken).ConfigureAwait(false);
        if (GainKeepItems is not { } readKeep)
            return "读不到保留名单，没有清理。";
        var keep = await readKeep(cancellationToken).ConfigureAwait(false);
        var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        IReadOnlyDictionary<uint, GainMarket>? markets = null;
        try
        {
            if (GainMarkets is { } lookup)
            {
                // Only what the market board lists: a request of nothing but unlisted ids answers 404.
                var listed = gains.Select(static g => g.ItemId).Distinct()
                    .Where(id => items.GetRowOrDefault(id) is { } listedItem && listedItem.ItemSearchCategory.RowId != 0).ToArray();
                markets = listed.Length == 0
                    ? new Dictionary<uint, GainMarket>()
                    : await lookup(listed, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Warning($"[RunGains] Market not readable, nothing is thrown away for lack of sales: {ex.Message}");
        }

        IReadOnlyDictionary<BagKey, IReadOnlyList<BagStack>> useless = new Dictionary<BagKey, IReadOnlyList<BagStack>>();
        try
        {
            useless = await ReadUselessCollectablesAsync(gains, catalogs, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Warning($"[RunGains] Collectability not readable, no collectable is thrown away: {ex.Message}");
        }

        var decisions = gains.Select(gain =>
        {
            var row = items.GetRowOrDefault(gain.ItemId);
            var tradable = row is { } item && !item.IsUntradable && !item.IsUnique && item.ItemSearchCategory.RowId != 0;
            return GainCleanupPolicy.Decide(gain, new GainFacts(
                tradable,
                gearsets.Contains(gain.ItemId) || keep.Contains(gain.ItemId) || alsoKeep?.Contains(gain.ItemId) == true
                || (gain.Run == startingRun && DateTimeOffset.UtcNow - gain.At < TimeSpan.FromHours(24)),
                catalogs.Collectables.Entries.Any(e => e.ItemId == gain.ItemId),
                markets?.GetValueOrDefault(gain.ItemId))
            {
                VendorPrice = Math.Max(row?.PriceLow ?? 0, row?.PriceMid ?? 0),
                Rarity = row?.Rarity ?? byte.MaxValue,
                GearItemLevel = row is { EquipSlotCategory.RowId: > 0 } gear ? (int)gear.LevelItem.RowId : 0,
                BelowEveryTier = useless.ContainsKey(gain.Key),
            });
        }).ToArray();
        string Line(GainDecision d) => $"{ItemName(d.Gain.ItemId)}{(d.Gain.Hq ? "HQ" : "")}×{d.Gain.Quantity}：{d.Reason}";
        var text = string.Join("；", decisions.Select(Line));
        _log.Information($"[RunGains] {(go ? "清理" : "预览")}：{text}");
        if (!go)
        {
            LastGainPreview = decisions.Select(d => new GainPreviewRow(
                ItemName(d.Gain.ItemId) + (d.Gain.Hq ? "HQ" : string.Empty), d.Gain.Quantity, d.Action, d.Reason)).ToArray();
            return $"预览：{text}";
        }

        var summary = new List<string>();
        foreach (var job in decisions.Where(static d => d.Action == GainDisposition.TurnIn)
                     .SelectMany(d => catalogs.Collectables.Entries.Where(e => e.ItemId == d.Gain.ItemId).Select(static e => e.ClassJobId)).Distinct())
        {
            // Only when every collectable this hands in is a gain of a run: the appraiser takes the whole tab.
            var tab = catalogs.Collectables.Entries.Where(e => e.ClassJobId == job).Select(static e => e.ItemId).ToHashSet();
            var mine = gains.Where(static g => g.Collectable).Select(static g => g.ItemId).ToHashSet();
            if (owned.Any(s => s.Collectable && tab.Contains(s.ItemId) && !mine.Contains(s.ItemId)))
            {
                summary.Add($"{JobNames.Name(job)}的收藏品里有原来就有的，没交");
                continue;
            }

            summary.Add($"交收藏品 {await HandInCollectablesAsync(catalogs, job, AppraiserAetherytes.Keys.First(), cancellationToken).ConfigureAwait(false)} 个");
        }

        var toList = decisions.Where(static d => d.Action == GainDisposition.List).ToArray();
        if (toList.Length > 0 && ListOnRetainer is { } list)
        {
            // Still a gain now (handing in took a while), and only what lies in the main bag: retainers take nothing from elsewhere.
            var still = Ledger.Current(await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(static g => g.Key, static g => g.Quantity);
            var inBag = RunGainLedger.Count(await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false));
            var lines = toList.Where(d => still.ContainsKey(d.Gain.Key))
                .Select(d => new RetainerListingLine(d.Gain.ItemId, ItemName(d.Gain.ItemId),
                    Math.Min(Math.Min(d.Gain.Quantity, still[d.Gain.Key]), inBag.GetValueOrDefault(d.Gain.Key)), d.Gain.Hq))
                .Where(static l => l.Quantity > 0).ToArray();
            // What could not be listed stays in the bag.
            summary.Add(lines.Length == 0 ? "没有能上架的" : $"上架：{(await list(lines, cancellationToken).ConfigureAwait(false)).Message}");
        }

        var waste = decisions.Where(static d => d.Action == GainDisposition.Discard).Select(static d => d.Gain.Key).ToHashSet();
        if (waste.Any(static key => key.Collectable))
        {
            // Read again: a copy that came since may be worth handing in.
            useless = await ReadUselessCollectablesAsync(
                Ledger.Current(await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false)), catalogs, cancellationToken).ConfigureAwait(false);
            waste.RemoveWhere(key => key.Collectable && !useless.ContainsKey(key));
        }

        if (waste.Count > 0)
        {
            // Read again: only stacks of items still at (or under) the gained count go.
            var now = await _game.ReadBagAndArmouryAsync(cancellationToken).ConfigureAwait(false);
            var still = Ledger.Current(await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false)).Select(static g => g.Key).Where(waste.Contains).ToHashSet();
            var stacks = now.Where(s => still.Contains(new BagKey(s.ItemId, s.Hq, s.Collectable))
                                        && (!s.Collectable || useless[new BagKey(s.ItemId, s.Hq, true)].Contains(s))
                                        && Ruri.Adapters.Dalamud.ProgressionGame.IsDiscardable(s)).ToArray();
            summary.Add($"丢弃 {await _game.DiscardAsync(stacks, cancellationToken).ConfigureAwait(false)}/{stacks.Length} 组");
        }

        // What went is gone from the ledger for good, even if the player gets the same item again.
        Ledger.Reconcile(await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false));
        SaveLedger();
        return summary.Count == 0 ? "没有需要处理的新物品。" : "清理新物品：" + string.Join("；", summary);
    }
}
