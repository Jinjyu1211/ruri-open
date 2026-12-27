using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Ruri.Core.Progression;

namespace Ruri.Core.Inventory;

public readonly record struct BagKey(uint ItemId, bool Hq, bool Collectable);

/// <summary>An item a ruri task run brought in: none was owned before that run.</summary>
public sealed record RunGain(uint ItemId, bool Hq, bool Collectable, int Quantity, string Run, DateTimeOffset At)
{
    public BagKey Key => new(ItemId, Hq, Collectable);
}

/// <summary>
/// What ruri's own task runs brought into the bag (a full bag may only be cleaned of
/// items gained by recent runs, never of anything owned before). An item counts only when none of
/// it (either quality) was owned when the run started; as soon as the player's own actions change
/// the count upwards it stops counting.
/// </summary>
public sealed class RunGainLedger
{
    /// <summary>Runs that make / gather / buy things for a task. Withdrawals, exchanges and orders the player asked for are not here.</summary>
    public static readonly IReadOnlySet<string> TaskRuns = new HashSet<string>(StringComparer.Ordinal)
    {
        "军队筹备", "老主顾", "理符", "天穹街", "友好部族日常", "天穹同庆", "收藏品路线",
        "制作笔记补全", "采集笔记补全", "生产/采集练级", OrderRun,
    };

    /// <summary>
    /// Craft / purchase orders (2026-11-29): what they buy, make and gather beyond the ordered items (a whole
    /// market stack for 2, intermediates left over) counts; the ordered items themselves never do.
    /// </summary>
    public const string OrderRun = "订单";

    /// <summary>Older entries no longer count: their item may have been used up and bought again by the player.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private readonly object _gate = new();
    private readonly Dictionary<BagKey, RunGain> _gains = [];
    private readonly HashSet<uint> _excluded = [];
    private Dictionary<BagKey, int>? _before;
    private HashSet<uint> _ownedBefore = [];

    public RunGainLedger(IEnumerable<RunGain>? saved = null)
    {
        foreach (var gain in saved ?? [])
            _gains[gain.Key] = gain;
    }

    public IReadOnlyList<RunGain> Gains
    {
        get
        {
            lock (_gate)
                return _gains.Values.ToArray();
        }
    }

    public static Dictionary<BagKey, int> Count(IEnumerable<BagStack> stacks)
        => stacks.GroupBy(static s => new BagKey(s.ItemId, s.Hq, s.Collectable))
            .ToDictionary(static g => g.Key, static g => g.Sum(static s => s.Quantity));

    /// <summary>Start of a run: drops entries the player has since added to or used up, then remembers what is owned.</summary>
    public void Begin(IReadOnlyCollection<BagStack> owned)
    {
        lock (_gate)
        {
            ReconcileCore(owned);
            _before = Count(owned);
            _ownedBefore = owned.Select(static s => s.ItemId).ToHashSet();
            _excluded.Clear();
        }
    }

    /// <summary>Run name of items the player handed to the cleanup by hand (bag pages they named).</summary>
    public const string HandedOver = "指定清理";

    /// <summary>
    /// The player hands these items to the cleanup . Only items of which every
    /// owned stack is among <paramref name="stacks"/> are taken: a copy elsewhere is the player's and keeps the item.
    /// Returns the items taken.
    /// </summary>
    public IReadOnlyList<RunGain> Adopt(IReadOnlyCollection<BagStack> stacks, IReadOnlyCollection<BagStack> owned, DateTimeOffset at)
    {
        var named = Count(stacks);
        var all = Count(owned);
        var taken = new List<RunGain>();
        lock (_gate)
        {
            foreach (var (key, quantity) in named)
            {
                if (all.GetValueOrDefault(key) != quantity || all.Keys.Any(k => k.ItemId == key.ItemId && k != key && !named.ContainsKey(k)))
                    continue;
                var gain = new RunGain(key.ItemId, key.Hq, key.Collectable, quantity, HandedOver, at);
                _gains[key] = gain;
                taken.Add(gain);
            }
        }

        return taken;
    }

    /// <summary>The run's bag could not be followed to the end: nothing is recorded for it.</summary>
    public void Abandon()
    {
        lock (_gate)
            _before = null;
    }

    /// <summary>
    /// Lowers entries for good to what is owned now (a count that dropped and rose again is the
    /// player's own) and drops those the player added to. While a run is being followed only the
    /// lowering happens: the run itself may be adding.
    /// </summary>
    public void Reconcile(IReadOnlyCollection<BagStack> owned)
    {
        lock (_gate)
            ReconcileCore(owned);
    }

    /// <summary>True when the item came from somewhere other than the current run (retainer, exchange).</summary>
    public bool IsExcluded(uint itemId)
    {
        lock (_gate)
            return _excluded.Contains(itemId);
    }

    /// <summary>The item came from a place that is not a task gain (retainer withdrawal, exchange).</summary>
    public void Exclude(uint itemId)
    {
        lock (_gate)
        {
            _excluded.Add(itemId);
            foreach (var key in _gains.Keys.Where(k => k.ItemId == itemId).ToArray())
                _gains.Remove(key);
        }
    }

    /// <summary>
    /// End of a run: records what appeared and what ruri's own history shows it bought / made / gathered
    /// during the run (<paramref name="produced"/>, item id to count). A count above that is not all
    /// from ruri, so the item is left out. Without a matching <see cref="Begin"/> nothing is recorded.
    /// </summary>
    public void End(IReadOnlyCollection<BagStack> owned, string run, DateTimeOffset at, IReadOnlyDictionary<uint, int> produced)
    {
        lock (_gate)
            EndCore(owned, run, at, produced);
    }

    private void EndCore(IReadOnlyCollection<BagStack> owned, string run, DateTimeOffset at, IReadOnlyDictionary<uint, int> produced)
    {
        if (_before is not { } before)
            return;
        _before = null;
        foreach (var (key, quantity) in Count(owned))
        {
            if (_excluded.Contains(key.ItemId))
                continue;
            var added = quantity - before.GetValueOrDefault(key);
            if (added <= 0)
                continue;
            if (added > produced.GetValueOrDefault(key.ItemId))
            {
                _gains.Remove(key);
                continue;
            }

            if (_gains.TryGetValue(key, out var known))
            {
                // Already a gain at the start of this run: more of it is this run's doing, unless some
                // was used in between and there is more now than what was left plus what was made.
                if (quantity > known.Quantity + produced.GetValueOrDefault(key.ItemId))
                    _gains.Remove(key);
                else
                    _gains[key] = known with { Quantity = quantity, Run = run, At = at };
            }
            else if (!before.ContainsKey(key) && !_ownedBefore.Contains(key.ItemId))
            {
                _gains[key] = new RunGain(key.ItemId, key.Hq, key.Collectable, quantity, run, at);
            }
        }

        ReconcileCore(owned);
    }

    private void ReconcileCore(IReadOnlyCollection<BagStack> owned)
    {
        var now = Count(owned);
        foreach (var (key, gain) in _gains.ToArray())
        {
            if (!now.TryGetValue(key, out var quantity) || (quantity > gain.Quantity && _before is null))
                _gains.Remove(key);
            else if (quantity < gain.Quantity)
                _gains[key] = gain with { Quantity = quantity };
        }
    }

    /// <summary>The gains that are still exactly (or fewer than) what the runs brought in.</summary>
    public IReadOnlyList<RunGain> Current(IReadOnlyCollection<BagStack> owned, DateTimeOffset? at = null)
    {
        var now = Count(owned);
        var oldest = (at ?? DateTimeOffset.UtcNow) - MaxAge;
        lock (_gate)
            return _gains.Values.Where(g => g.At >= oldest && now.TryGetValue(g.Key, out var q) && q <= g.Quantity)
            .Select(g => g with { Quantity = now[g.Key] }).ToArray();
    }
}

public enum GainDisposition
{
    Keep,
    TurnIn,
    List,
    Discard,
}

/// <summary>Market state of an item on the data center. Null = could not be read (never "none").</summary>
/// <param name="LowestPrice">Lowest listing, 0 = nobody sells it.</param>
/// <param name="SoldRecently">Any sale within <see cref="Window"/>.</param>
public sealed record GainMarket(int? LowestPrice, bool? SoldRecently)
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);

    /// <summary>Older uploads say nothing about what is not there.</summary>
    public static readonly TimeSpan MaxUploadAge = TimeSpan.FromDays(3);

    /// <summary>Reads a Universalis answer (listings and sales history). Items it does not cover are absent.</summary>
    public static Dictionary<uint, GainMarket> Parse(JsonElement root, DateTimeOffset now)
    {
        var result = new Dictionary<uint, GainMarket>();
        var items = root.TryGetProperty("items", out var map) && map.ValueKind == JsonValueKind.Object
            ? map.EnumerateObject().Select(static p => p.Value).ToArray()
            : [root];
        foreach (var item in items)
        {
            if (!item.TryGetProperty("itemID", out var idElement) || !idElement.TryGetUInt32(out var id))
                continue;
            var fresh = item.TryGetProperty("lastUploadTime", out var upload) && upload.TryGetInt64(out var at)
                        && now - DateTimeOffset.FromUnixTimeMilliseconds(at) <= MaxUploadAge;
            int? price = null;
            if (item.TryGetProperty("listings", out var listings) && listings.ValueKind == JsonValueKind.Array)
            {
                var prices = listings.EnumerateArray()
                    .Select(static l => l.TryGetProperty("pricePerUnit", out var p) && p.TryGetInt32(out var value) ? value : 0)
                    .Where(static p => p > 0).ToArray();
                price = prices.Length > 0 ? prices.Min() : fresh ? 0 : null;
            }

            bool? sold = null;
            if (item.TryGetProperty("recentHistory", out var history) && history.ValueKind == JsonValueKind.Array)
            {
                var recent = history.EnumerateArray().Any(sale => sale.TryGetProperty("timestamp", out var t) && t.TryGetInt64(out var seconds)
                    && now - DateTimeOffset.FromUnixTimeSeconds(seconds) <= Window);
                // An empty list says nothing (an item nobody uploaded a history for).
                sold = recent ? true : fresh && history.GetArrayLength() > 0 ? false : null;
            }

            result[id] = new GainMarket(price, sold);
        }

        return result;
    }
}

/// <summary>What is known about one gained item.</summary>
public sealed record GainFacts(bool Tradable, bool Protected, bool CanTurnIn, GainMarket? Market = null)
{
    /// <summary>Vendor price in gil.</summary>
    public long VendorPrice { get; init; }

    /// <summary>1 = ordinary (white).</summary>
    public int Rarity { get; init; } = 1;

    /// <summary>Item level of equipment, 0 for anything else.</summary>
    public int GearItemLevel { get; init; }

    /// <summary>A collectable of which every copy is below the lowest tier of everyone known to take it.</summary>
    public bool BelowEveryTier { get; init; }
}

public sealed record GainDecision(RunGain Gain, GainDisposition Action, string Reason);

/// <summary>
/// Collectables are handed in (useless ones thrown away), sellable things are listed; only ordinary
/// things nobody sells and nobody bought for a month are thrown away. Unknown means keep.
/// </summary>
public static class GainCleanupPolicy
{
    public const long ValuableVendorPrice = 500;

    public const int ValuableGearItemLevel = 600;

    /// <summary>A listing worth less than this (unit price times quantity) is thrown away instead.</summary>
    public const long ListMinimumWorth = 300;

    public static GainDecision Decide(RunGain gain, GainFacts facts)
    {
        GainDecision Result(GainDisposition action, string reason) => new(gain, action, reason);
        if (facts.Protected)
            return Result(GainDisposition.Keep, "套装或保留名单要用");
        if (gain.Collectable)
        {
            return facts.BelowEveryTier ? Result(GainDisposition.Discard, "收藏价值不到最低一档，没人收，丢弃")
                : facts.CanTurnIn ? Result(GainDisposition.TurnIn, "收藏品，交掉")
                : Result(GainDisposition.Keep, "交易员不收的收藏品");
        }

        if (!facts.Tradable)
            return Result(GainDisposition.Keep, "不能交易");
        if (facts.Market?.LowestPrice is > 0 and var price)
        {
            // A retainer has 20 market slots: a whole stack worth a few gil is not worth one (2026-11-29: 水牛豆 at 1 gil).
            return (long)price * gain.Quantity < ListMinimumWorth && !IsValuable(facts)
                ? Result(GainDisposition.Discard, $"市场价 {price}，整组不到 {ListMinimumWorth} 金币，不占雇员格，丢弃")
                : Result(GainDisposition.List, $"市场价 {price}，上架");
        }
        if (facts.Market?.SoldRecently == true)
            return Result(GainDisposition.List, "最近 30 天有成交，上架");
        if (IsValuable(facts))
            return Result(GainDisposition.List, "值钱的东西，上架");
        if (facts.Market is null or { LowestPrice: null, SoldRecently: null })
            return Result(GainDisposition.Keep, "查不到市场数据");
        return facts.Market is { LowestPrice: 0, SoldRecently: false }
            ? Result(GainDisposition.Discard, "没人卖，最近 30 天也没有成交，丢弃")
            : Result(GainDisposition.List, "成交记录不全，先上架");
    }

    private static bool IsValuable(GainFacts facts)
        => facts.VendorPrice >= ValuableVendorPrice || facts.Rarity > 1 || facts.GearItemLevel >= ValuableGearItemLevel;
}

/// <summary>Lowest collectability each known taker of a collectable accepts.</summary>
public sealed class CollectableTierBook
{
    private readonly Dictionary<uint, int> _lowest = [];

    /// <summary>Adds one taker's lowest tier; 0 (no tier known) means the taker may accept any copy.</summary>
    public void Add(uint itemId, int lowest)
    {
        if (itemId == 0)
            return;
        lowest = Math.Max(0, lowest);
        _lowest[itemId] = _lowest.TryGetValue(itemId, out var known) ? Math.Min(known, lowest) : lowest;
    }

    /// <summary>The lowest collectability anyone accepts, or null when no taker is known or one takes anything.</summary>
    public int? Lowest(uint itemId) => _lowest.TryGetValue(itemId, out var lowest) && lowest > 0 ? lowest : null;
}
