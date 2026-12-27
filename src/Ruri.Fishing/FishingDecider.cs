using System;

namespace Ruri.Fishing;

/// <summary>Where the line is, collapsed from the client's fishing state.</summary>
public enum LineState : byte
{
    /// <summary>Not fishing at all (rod away).</summary>
    Off,

    /// <summary>Rod out and ready for the next cast or mooch.</summary>
    Ready,

    /// <summary>Casting, reeling or another animation that accepts no input.</summary>
    Busy,

    /// <summary>Line in the water, waiting for a bite (lures are allowed here).</summary>
    Waiting,

    /// <summary>A fish is biting.</summary>
    Bite,
}

[Flags]
public enum FishingBuffs : ushort
{
    None = 0,
    Intuition = 1 << 0,
    Patience = 1 << 1,
    Chum = 1 << 2,
    CollectorsGlove = 1 << 3,
    IdenticalCast = 1 << 4,
    SurfaceSlap = 1 << 5,
    PrizeCatch = 1 << 6,
    MakeshiftBait = 1 << 7,
    NaturesBounty = 1 << 8,
    FishEyes = 1 << 9,
    Snagging = 1 << 10,
    VitalSight = 1 << 11,
}

/// <summary>One frame of game state. A value type so reading it every frame allocates nothing.</summary>
public struct FishingSnapshot
{
    public LineState State;
    public FishTug Tug;
    public int Gp;
    public int MaxGp;
    public int Level;
    public FishingBuffs Buffs;
    public int AnglersArt;
    public int LureStacks;
    public uint CurrentBait;

    /// <summary>Weather row id now and in the previous weather period (0 = unknown).</summary>
    public uint Weather;
    public uint PreviousWeather;

    /// <summary>On the ocean fishing boat (no travel, bait bought on board, pauses between zones).</summary>
    public bool InOceanFishing;
    public bool SpectralCurrent;

    public readonly bool Has(FishingBuffs buff) => (Buffs & buff) != 0;
}

/// <summary>Queries the decider makes only when it is about to act.</summary>
public interface IFishingActionProbe
{
    bool IsActionReady(uint actionId);

    bool IsItemReady(uint itemId);

    /// <summary>Count in the bags; ids at or above 1,000,000 count the HQ copy.</summary>
    int ItemCount(uint itemId);
}

public enum FishingCommandKind : byte
{
    None,
    Action,
    Item,
    ChangeBait,
    Fault,

    /// <summary>Nothing to do yet on purpose (outside the method's window, saving GP); not a stuck cast.</summary>
    Wait,
}

public readonly record struct FishingCommand(FishingCommandKind Kind, uint Id, string Label)
{
    public static readonly FishingCommand None = new(FishingCommandKind.None, 0, string.Empty);

    public static FishingCommand Act(uint actionId, string label) => new(FishingCommandKind.Action, actionId, label);

    public static FishingCommand Fault(string reason) => new(FishingCommandKind.Fault, 0, reason);
}

/// <summary>
/// Pure fishing decisions. Mirrors AutoHook's choices: hook only planned tugs (Rest
/// otherwise), use the Patience hooksets when Patience is up, mooch planned catches, keep GP
/// buffs and the right bait in place, then cast.
/// </summary>
public static class FishingDecider
{
    private const int PatienceCost = 200;
    private const int PatienceIICost = 560;
    private const int PatienceIILevel = 60;
    private const int ThaliakRestore = 150;
    private const int LureCost = 100;
    private const int MaxLureStacks = 3;
    private const int DoubleHookCost = 400;
    private const int TripleHookCost = 700;
    private const int SurfaceSlapCost = 200;

    /// <summary>Next step while the rod is ready (or put away). <paramref name="lastCatch"/> is 0 when nothing was landed since the last cast.</summary>
    public static FishingCommand OnReady(in FishingSnapshot s, FishingPlan plan, IFishingActionProbe game, uint lastCatch)
    {
        var settings = plan.Settings;
        var phase = plan.PhaseFor(s.Has(FishingBuffs.Intuition));

        // Collector's Glove must match the order: on for collectables, off otherwise.
        if (plan.Collectable != s.Has(FishingBuffs.CollectorsGlove) && game.IsActionReady(FishingActions.Collect))
            return FishingCommand.Act(FishingActions.Collect, plan.Collectable ? "收藏品模式开" : "收藏品模式关");

        var cordial = settings.UseCordial ? PickCordial(s, game) : 0;
        if (cordial != 0)
            return new FishingCommand(FishingCommandKind.Item, cordial, "强心剂");

        if (settings.UseThaliaksFavor
            && s.AnglersArt >= 3
            && s.Gp + ThaliakRestore <= s.MaxGp
            && game.IsActionReady(FishingActions.ThaliaksFavor))
            return FishingCommand.Act(FishingActions.ThaliaksFavor, "沙利亚克的恩宠");

        if (settings.UsePatience
            && phase.WantsPatience
            && !s.Has(FishingBuffs.Patience | FishingBuffs.PrizeCatch | FishingBuffs.MakeshiftBait)
            && PickPatience(s, game) is var patience and not 0)
            return FishingCommand.Act(patience, "耐心");

        if (lastCatch != 0 && phase.ShouldMooch(lastCatch))
        {
            if (game.IsActionReady(FishingActions.MoochII))
                return FishingCommand.Act(FishingActions.MoochII, "以小钓大II");
            if (game.IsActionReady(FishingActions.Mooch))
                return FishingCommand.Act(FishingActions.Mooch, "以小钓大");
        }

        // Landed something off-plan that shares the target's tug: Surface Slap keeps it from
        // biting again (only planned tugs are hooked, so anything else here is that kind).
        if (settings.UseSurfaceSlap
            && lastCatch != 0
            && lastCatch != plan.TargetItemId
            && !phase.HookAnything
            && !phase.IsPlanned(lastCatch)
            && s.Gp >= SurfaceSlapCost
            && !s.Has(FishingBuffs.SurfaceSlap | FishingBuffs.IdenticalCast)
            && game.IsActionReady(FishingActions.SurfaceSlap))
            return FishingCommand.Act(FishingActions.SurfaceSlap, "拍击水面");

        if (settings.UseIdenticalCast
            && lastCatch == plan.TargetItemId
            && s.Gp >= settings.IdenticalCastMinGp
            && !s.Has(FishingBuffs.IdenticalCast | FishingBuffs.SurfaceSlap)
            && game.IsActionReady(FishingActions.IdenticalCast))
            return FishingCommand.Act(FishingActions.IdenticalCast, "专一垂钓");

        if (settings.UseChum
            && s.Gp >= settings.ChumMinGp
            && !s.Has(FishingBuffs.Chum)
            && game.IsActionReady(FishingActions.Chum))
            return FishingCommand.Act(FishingActions.Chum, "撒饵");

        if (settings.UsePrizeCatch
            && phase.MoochFish.Length > 0
            && s.Gp >= settings.PrizeCatchMinGp
            && !s.Has(FishingBuffs.Patience | FishingBuffs.PrizeCatch | FishingBuffs.MakeshiftBait)
            && game.IsActionReady(FishingActions.PrizeCatch))
            return FishingCommand.Act(FishingActions.PrizeCatch, "大鱼猎手");

        // On the boat the bait comes from the deck vendor; never stop for a missing land bait.
        var needBait  = phase.BaitId != 0 && s.CurrentBait != phase.BaitId;
        var baitCount = needBait ? game.ItemCount(phase.BaitId) : 0;
        if (needBait && !(s.InOceanFishing && baitCount <= 0))
        {
            if (baitCount > 0)
                return new FishingCommand(FishingCommandKind.ChangeBait, phase.BaitId, "换饵");
            if (s.CurrentBait != FishingItems.VersatileLure && game.ItemCount(FishingItems.VersatileLure) > 0)
                return new FishingCommand(FishingCommandKind.ChangeBait, FishingItems.VersatileLure, "换万能拟饵");
            if (s.CurrentBait != FishingItems.VersatileLure)
                return FishingCommand.Fault($"背包里没有鱼饵 {phase.BaitId}，也没有万能拟饵。");
        }
        else if (s.CurrentBait != 0 && game.ItemCount(s.CurrentBait) <= 0)
        {
            return FishingCommand.Fault($"鱼饵 {s.CurrentBait} 已用完。");
        }

        return game.IsActionReady(FishingActions.Cast)
            ? FishingCommand.Act(FishingActions.Cast, "抛竿")
            : FishingCommand.None;
    }

    /// <summary>Hook action for a bite on the line that carries <paramref name="lineSource"/> (bait or mooch fish).</summary>
    public static uint OnBite(
        in FishingSnapshot s,
        FishingPlan plan,
        IFishingActionProbe game,
        uint lineSource,
        BiteTimeBook? bites = null,
        double waitSeconds = 0)
    {
        var phase = plan.PhaseFor(s.Has(FishingBuffs.Intuition));
        var hookset = FishHookset.Unknown;
        var source = SourceFor(phase, lineSource);

        var rules = phase.HookAnything ? null : phase.RulesFor(source);
        if (rules != null && s.Tug != FishTug.Unknown)
        {
            var matched = false;
            var timed = plan.Settings.UseBiteTimers && bites != null && waitSeconds > 0;
            var insideWindow = false;
            foreach (var rule in rules)
            {
                if (rule.Tug != s.Tug && rule.Tug != FishTug.Unknown)
                    continue;
                if (!matched)
                    hookset = rule.Hookset;
                matched = true;

                // Filter by wait time only when every candidate fish has a learned window.
                if (timed)
                {
                    if (rule.FishId != 0 && bites!.TryGetWindow(lineSource, rule.FishId, out var min, out var max))
                        insideWindow |= waitSeconds >= min && waitSeconds <= max;
                    else
                        timed = false;
                }
            }

            // Not the tug of anything planned from this bait: reel in and recast.
            if (!matched)
                return FishingActions.Rest;

            // Right tug, but the wait is outside every planned fish's observed window.
            if (timed && !insideWindow)
                return FishingActions.Rest;

            if (Override(plan, game) is var custom and not 0)
                return custom;

            // A confirmed target tug on a plain (no mooch, not collectable) plan: land several.
            var settings = plan.Settings;
            if (phase.MultiHookEligible && !plan.Collectable)
            {
                if (settings.UseTripleHook && s.Gp >= TripleHookCost && game.IsActionReady(FishingActions.TripleHook))
                    return FishingActions.TripleHook;
                if (settings.UseDoubleHook && s.Gp >= DoubleHookCost && game.IsActionReady(FishingActions.DoubleHook))
                    return FishingActions.DoubleHook;
            }
        }

        if (Override(plan, game) is var overridden and not 0)
            return overridden;

        if (s.Has(FishingBuffs.Patience))
        {
            if (hookset == FishHookset.Unknown)
                hookset = s.Tug == FishTug.Weak ? FishHookset.Precise : FishHookset.Powerful;
            var action = hookset == FishHookset.Precise ? FishingActions.PrecisionHookset : FishingActions.PowerfulHookset;
            if (s.Tug != FishTug.Unknown && game.IsActionReady(action))
                return action;
        }

        return FishingActions.Hook;
    }

    /// <summary>Lure to throw while waiting, or 0. Only fish that need a lure get one.</summary>
    public static uint OnWaiting(in FishingSnapshot s, FishingPlan plan, IFishingActionProbe game, uint lineSource)
    {
        if (s.LureStacks >= MaxLureStacks || s.Gp < LureCost)
            return 0;

        var phase = plan.PhaseFor(s.Has(FishingBuffs.Intuition));
        var rules = phase.RulesFor(SourceFor(phase, lineSource));
        if (rules == null)
            return 0;

        foreach (var rule in rules)
        {
            var action = rule.Lure switch
            {
                FishLureKind.Ambitious => FishingActions.AmbitiousLure,
                FishLureKind.Modest => FishingActions.ModestLure,
                _ => 0u,
            };
            if (action != 0 && game.IsActionReady(action))
                return action;
        }

        return 0;
    }

    private static uint Override(FishingPlan plan, IFishingActionProbe game)
    {
        var id = plan.Settings.HookActionOverride;
        if (id == 0)
            return 0;
        if (game.IsActionReady(id))
            return id;

        // The passed 华丽提钩 variant is not granted right now: try the other one.
        var other = id switch
        {
            FishingActions.StellarHook => FishingActions.StellarHookAlt,
            FishingActions.StellarHookAlt => FishingActions.StellarHook,
            _ => 0u,
        };
        return other != 0 && game.IsActionReady(other) ? other : 0;
    }

    /// <summary>Versatile Lure stands in for the planned bait, so it uses that bait's rules.</summary>
    private static uint SourceFor(FishingPhase phase, uint lineSource)
        => lineSource == FishingItems.VersatileLure && phase.BaitId != 0 ? phase.BaitId : lineSource;

    internal static uint PickPatience(in FishingSnapshot s, IFishingActionProbe game)
    {
        if (s.Level >= PatienceIILevel && s.Gp >= PatienceIICost && game.IsActionReady(FishingActions.PatienceII))
            return FishingActions.PatienceII;
        if (s.Gp >= PatienceCost && game.IsActionReady(FishingActions.Patience))
            return FishingActions.Patience;
        return 0;
    }

    internal static uint PickCordial(in FishingSnapshot s, IFishingActionProbe game)
    {
        foreach (var (itemId, gp) in FishingItems.Cordials)
        {
            if (s.Gp + gp > s.MaxGp)
                continue;
            if (game.ItemCount(itemId) > 0 && game.IsItemReady(itemId))
                return itemId;
        }

        return 0;
    }
}
