using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

public readonly record struct WheelPrize(uint ItemId, int Quantity);

public static class LotteryPicker
{
    public const int CostPerSpin = 1000;

    /// <summary>0 = left wheel, 1 = right wheel.</summary>
    public static int Choose(IReadOnlyList<WheelPrize> left, IReadOnlyList<WheelPrize> right, IReadOnlyDictionary<uint, int> weights, bool preferSmall, Random rng)
    {
        if (left.Count == 0)
            return 0;
        if (right.Count == 0)
            return 1;
        double Sum(IReadOnlyList<WheelPrize> w) => w.Sum(p => weights.TryGetValue(p.ItemId, out var v) ? v : 0);
        double l = Sum(left), r = Sum(right);
        if (preferSmall)
        {
            l /= left.Count;
            r /= right.Count;
            if (Math.Abs(l - r) < 1e-9 && l > 0)
            {
                l += 1.0 / left.Count;
                r += 1.0 / right.Count;
            }
        }

        if (Math.Abs(l - r) < 1e-9)
            return rng.Next(2);
        return l > r ? 0 : 1;
    }

    public static bool ContinueSpinning(int planetCredits, int reserve) => planetCredits >= CostPerSpin + Math.Max(0, reserve);

    public static IReadOnlyList<WheelPrize> ValidPrizes(IEnumerable<WheelPrize> raw) => raw.Where(p => p.ItemId != 0).ToArray();
}

public enum ShopRound : byte
{
    BuyCount,
    KeepStock,
    Continuous,
}

public readonly record struct ShopPurchase(ShopEntry Entry, ShopRound Round, int Quantity, int UnitPrice);

/// <summary>
/// Cosmocredit shop planning. One unified priority for both shops (buy-count, then keep-stock, then
/// continuous); available balance is clamped so a reserve above the balance never underflows.
/// </summary>
public static class ShopPlanner
{
    public static int Available(int balance, int reserve) => Math.Max(0, balance - Math.Max(0, reserve));

    public static ShopPurchase? Next(IReadOnlyList<ShopEntry> list, Func<uint, int> price, Func<uint, int> held, int balance, int reserve, int maxPerOrder)
    {
        var avail = Available(balance, reserve);
        foreach (var round in new[] { ShopRound.BuyCount, ShopRound.KeepStock, ShopRound.Continuous })
        {
            foreach (var e in list)
            {
                var unit = price(e.ItemId);
                if (unit <= 0 || avail < unit)
                    continue;
                var affordable = avail / unit;
                var want = round switch
                {
                    ShopRound.BuyCount => e.BuyCount,
                    ShopRound.KeepStock => e.KeepStock - held(e.ItemId),
                    _ => e.Continuous ? affordable : 0,
                };
                if (want <= 0)
                    continue;
                var qty = Math.Min(Math.Min(want, affordable), maxPerOrder);
                if (qty > 0)
                    return new ShopPurchase(e, round, qty, unit);
            }
        }

        return null;
    }

    public static bool HasWork(IReadOnlyList<ShopEntry> list, Func<uint, int> price, Func<uint, int> held, int balance, int reserve)
        => Next(list, price, held, balance, reserve, 99) != null;

    /// <summary>Only one entry across both lists may be "continuous".</summary>
    public static void SetContinuous(ShopSettings shop, ShopEntry entry, bool on)
    {
        if (on)
            foreach (var e in shop.GearList.Concat(shop.MaterialList))
                e.Continuous = false;
        entry.Continuous = on;
    }

    /// <summary>Booklet exchange: token count ≥ 100 and ≥ threshold. Mount: booklets ≥ 60 and ≥ threshold, skipped when unlocked.</summary>
    public static bool CanExchangeBooklet(ShopSettings s, MoonInfo moon, int tokens)
        => s.TokenToBooklet && moon.TokenItemId != 0 && tokens >= 100 && tokens >= s.TokenThreshold;

    public static bool CanExchangeMount(ShopSettings s, MoonInfo moon, int booklets, bool mountUnlocked, int mountItemsHeld)
        => s.BookletToMount && moon.BookletItemId != 0 && booklets >= 60 && booklets >= s.BookletThreshold && !mountUnlocked && mountItemsHeld == 0;

    public static int BookletQuantity(int tokens, int unitPrice) => unitPrice <= 0 ? 0 : Math.Min(9, tokens / unitPrice);
}

public sealed record HubNeeds(bool NpcRepair, bool SelfRepair, bool Extract, bool BuyDrones, bool Lottery, bool Shop, bool Research)
{
    public bool AnyHubTrip => NpcRepair || BuyDrones || Lottery || Shop || Research;

    public string Describe()
        => string.Join("、", new[] { NpcRepair ? "修理" : "", Research ? "交付研究" : "", Shop ? "购物" : "", Lottery ? "抽奖" : "", BuyDrones ? "买能源包" : "" }
            .Where(static name => name.Length > 0));
}

public sealed class HubFacts
{
    public required byte CurrentJob { get; init; }
    public required MoonInfo? Moon { get; init; }
    public required EffectiveSettings Effective { get; init; }
    public required bool RedAlertActive { get; init; }
    public required int LowestEquippedCondition { get; init; }
    public required int LowestAnyCondition { get; init; }
    public required bool SpiritbondReady { get; init; }
    public required bool MateriaUnlocked { get; init; }
    public int Dronebits { get; init; }
    public int DroneBoxes { get; init; }
    public int PlanetCredits { get; init; }
    public int Cosmocredits { get; init; }
    public bool ShopHasWork { get; init; }
    public bool BookletExchangeReady { get; init; }
    public bool MountExchangeReady { get; init; }
    public ResearchInfo? Research { get; init; }

    /// <summary>Whether this run hands research in (null = the configured value).</summary>
    public bool? AutoResearchTurnIn { get; init; }
}

public static class HubPlanner
{
    public static bool NeedsRepair(int lowestPercent, int threshold) => lowestPercent <= threshold;

    public static bool CanBuyDroneBoxes(DroneSettings d, int dronebits, int boxesHeld)
        => d.AutoBuyBoxes && dronebits >= d.BuyThreshold && (d.BoxCap <= 0 || boxesHeld < d.BoxCap);

    public static int DroneBoxQuantity(int dronebits, int unitPrice, int cap, int held)
    {
        if (unitPrice <= 0)
            return 0;
        var q = dronebits / unitPrice;
        if (cap > 0)
            q = Math.Min(q, cap - held);
        return Math.Max(0, q);
    }

    /// <summary>
    /// Hub needs between missions. Effective (character override) values are used throughout.
    /// <paramref name="suppressReentry"/> masks lottery and drones once after a recent hub trip.
    /// </summary>
    public static HubNeeds Evaluate(CosmicConfiguration cfg, HubFacts f, bool suppressReentry)
    {
        if (cfg.NoHubDuringRedAlert && f.RedAlertActive)
            return new(false, false, false, false, false, false, false);

        var e = f.Effective;
        var repairNeeded = NeedsRepair(e.RepairAllGear ? f.LowestAnyCondition : f.LowestEquippedCondition, e.RepairThreshold);
        var npcRepair = repairNeeded && e.NpcRepair;
        var selfRepair = repairNeeded && !e.NpcRepair
            && ((CosmicJobs.IsCrafter(f.CurrentJob) && e.SelfRepairCrafter) || (!CosmicJobs.IsCrafter(f.CurrentJob) && e.SelfRepairGatherer));
        var extract = e.AutoExtractMateria && !CosmicJobs.IsCrafter(f.CurrentJob) && f.SpiritbondReady && f.MateriaUnlocked;
        var drones = f.Moon is { HasCosmodrome: true } && CanBuyDroneBoxes(cfg.Drone, f.Dronebits, f.DroneBoxes) && !suppressReentry;
        var lottery = cfg.Lottery.BetweenRuns && f.PlanetCredits >= cfg.Lottery.StartThreshold && !suppressReentry;
        var shop = (cfg.Shop.BuyItems && f.Cosmocredits >= cfg.Shop.BuyThreshold && f.ShopHasWork) || f.BookletExchangeReady || f.MountExchangeReady;
        var research = (f.AutoResearchTurnIn ?? cfg.AutoResearchTurnIn) && f.Research is { CanTurnIn: true };
        return new(npcRepair, selfRepair, extract, drones, lottery, shop, research);
    }

    /// <summary>Whether hub activities may use Stellar Return.</summary>
    public static bool HubReturnAllowed(MovementSettings m) => m.UseHubReturn && (!m.AvoidHubReturn || m.HubActivityExempt);

    /// <summary>Research hand-in menu index: unlocked jobs (level &gt; 0) before the hand-in job in 8..18 order.</summary>
    public static int ResearchMenuIndex(byte job, Func<byte, int> level)
    {
        var index = 0;
        for (byte j = CosmicJobs.Carpenter; j < job; j++)
            if (level(j) > 0)
                index++;
        return index;
    }
}

public enum PathKind : byte
{
    Direct,
    Aethernet,
    HubThenDirect,
    HubThenAethernet,
    RedAlertNpc,
    HubThenRedAlertNpc,
}

public readonly record struct PathOption(PathKind Kind, float Length, Aethernet? From = null, Aethernet? To = null);

public static class PathPlanner
{
    public static bool UsesHubReturn(PathKind k) => k is PathKind.HubThenDirect or PathKind.HubThenAethernet or PathKind.HubThenRedAlertNpc;

    /// <summary>Shortest available option. Options with length 0 or disallowed by settings are dropped.</summary>
    public static PathOption? Best(IEnumerable<PathOption> options, MovementSettings s)
    {
        PathOption? best = null;
        foreach (var o in options)
        {
            if (o.Length <= 0)
                continue;
            if (UsesHubReturn(o.Kind) && (!s.UseHubReturn || s.AvoidHubReturn))
                continue;
            if (o.Kind is PathKind.Aethernet or PathKind.HubThenAethernet && !s.UseAethernet)
                continue;
            if (o.Kind is PathKind.RedAlertNpc or PathKind.HubThenRedAlertNpc && !s.UseRedAlertNpc)
                continue;
            if (best == null || o.Length < best.Value.Length)
                best = o;
        }

        return best;
    }
}
