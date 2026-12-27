using System;
using System.Collections.Generic;

namespace Ruri.Fishing;

/// <summary>Tug the game shows when a fish bites (the value of the client's tug byte).</summary>
public enum FishTug : byte
{
    Unknown = 0,
    Weak = 36,
    Strong = 37,
    Legendary = 38,
}

/// <summary>Hookset to use under Patience. Unknown falls back to the tug default.</summary>
public enum FishHookset : byte
{
    Unknown,
    Precise,
    Powerful,
}

public enum FishLureKind : byte
{
    None,
    Ambitious,
    Modest,
}

/// <summary>Catch facts for one fish, independent of where they came from.</summary>
public sealed record FishProfile(uint ItemId, string Name)
{
    public FishTug Tug { get; init; }
    public FishHookset Hookset { get; init; }
    public uint InitialBaitId { get; init; }

    /// <summary>Fish caught and mooched in order after the initial bait, before this fish.</summary>
    public IReadOnlyList<uint> MoochChain { get; init; } = [];

    /// <summary>Fish to catch first to trigger Fisher's Intuition.</summary>
    public IReadOnlyList<(uint ItemId, int Count)> Predators { get; init; } = [];

    public FishLureKind Lure { get; init; }
    public bool IsCollectable { get; init; }
    public bool IsSpearfish { get; init; }

    /// <summary>Spearfishing shadow size: 1 small, 2 average, 3 large; 0 unknown (matches any).</summary>
    public byte SpearfishSize { get; init; }

    /// <summary>Spearfishing shadow speed as the client reports it (100–600); 0 unknown (matches any).</summary>
    public ushort SpearfishSpeed { get; init; }
}

/// <summary>
/// One bite worth hooking while the line carries a given bait or mooch fish. An Unknown
/// tug hooks every bite from that source (the fish's tug is not known).
/// </summary>
public readonly record struct HookRule(FishTug Tug, FishHookset Hookset, FishLureKind Lure, uint FishId = 0);

/// <summary>
/// One fishing mode (without or with Fisher's Intuition). Lookups are tiny arrays: a plan
/// rarely has more than three line sources or five fish, so scans beat dictionaries here.
/// </summary>
public sealed class FishingPhase
{
    public FishingPhase(
        uint baitId,
        LineRules[] lines,
        uint[] moochFish,
        bool wantsPatience,
        bool hookAnything,
        uint[]? plannedFish = null,
        bool multiHookEligible = false)
    {
        BaitId = baitId;
        Lines = lines;
        MoochFish = moochFish;
        WantsPatience = wantsPatience;
        HookAnything = hookAnything;
        PlannedFish = plannedFish ?? [];
        MultiHookEligible = multiHookEligible;
    }

    /// <summary>Every fish this phase means to land (targets and chain fish).</summary>
    public uint[] PlannedFish { get; }

    /// <summary>Double/Triple Hook allowed: no mooch chain and nothing collectable.</summary>
    public bool MultiHookEligible { get; }

    public bool IsPlanned(uint itemId)
    {
        foreach (var id in PlannedFish)
            if (id == itemId)
                return true;
        return false;
    }

    /// <summary>Bait to keep equipped (0 = leave current bait).</summary>
    public uint BaitId { get; }

    public LineRules[] Lines { get; }

    /// <summary>Catches that should be mooched right away.</summary>
    public uint[] MoochFish { get; }

    public bool WantsPatience { get; }

    /// <summary>No tug data: hook every bite (the safe fallback when the catalog has no facts).</summary>
    public bool HookAnything { get; }

    public bool ShouldMooch(uint caughtItemId)
    {
        foreach (var id in MoochFish)
            if (id == caughtItemId)
                return true;
        return false;
    }

    /// <summary>Rules for the bait or mooch fish on the line, or null when none were planned.</summary>
    public HookRule[]? RulesFor(uint lineSource)
    {
        foreach (var line in Lines)
            if (line.Source == lineSource)
                return line.Rules;
        return null;
    }
}

public sealed record LineRules(uint Source, HookRule[] Rules);

/// <summary>Everything the automaton needs to fish one target, built once per order.</summary>
public sealed class FishingPlan
{
    public FishingPlan(uint targetItemId, string targetName, FishingPhase normal, FishingPhase? intuition, bool collectable, FishingActionSettings settings)
    {
        TargetItemId = targetItemId;
        TargetName = targetName;
        Normal = normal;
        Intuition = intuition;
        Collectable = collectable;
        Settings = settings;
    }

    public uint TargetItemId { get; }
    public string TargetName { get; }

    /// <summary>Phase used without Fisher's Intuition (predators first when the target needs it).</summary>
    public FishingPhase Normal { get; }

    /// <summary>Phase used under Fisher's Intuition, or null when the target has no predators.</summary>
    public FishingPhase? Intuition { get; }

    public bool Collectable { get; }
    public FishingActionSettings Settings { get; }

    /// <summary>The fisher answers the collectable question itself (Cosmic Exploration answers it on its own).</summary>
    public bool AnswersCollectablePrompt { get; init; }

    /// <summary>Catches below this collectability are let go; 0 keeps all.</summary>
    public int MinimumCollectability { get; init; }

    public FishingPhase PhaseFor(bool hasIntuition)
        => hasIntuition && Intuition != null ? Intuition : Normal;
}

/// <summary>GP actions the automaton may use. Defaults follow GatherBuddyReborn's.</summary>
public sealed record FishingActionSettings
{
    public bool UsePatience { get; init; } = true;
    public bool UseThaliaksFavor { get; init; } = true;
    public bool UseCordial { get; init; }
    public bool UseChum { get; init; }
    public int ChumMinGp { get; init; } = 100;
    public bool UsePrizeCatch { get; init; }
    public int PrizeCatchMinGp { get; init; } = 200;
    public bool UseIdenticalCast { get; init; }
    public int IdenticalCastMinGp { get; init; } = 350;
    public bool UseSurfaceSlap { get; init; }
    public bool UseDoubleHook { get; init; }
    public bool UseTripleHook { get; init; }

    /// <summary>Half-width of the spear's hit zone in UI pixels (AutoHook's default is 25).</summary>
    public int GigHitbox { get; init; } = 25;

    /// <summary>Use Nature's Bounty once per spearfishing window.</summary>
    public bool UseNaturesBounty { get; init; }

    /// <summary>Reel in bites whose wait time is outside what Ruri has observed for the planned fish.</summary>
    public bool UseBiteTimers { get; init; }

    /// <summary>
    /// Action to use instead of every hook (normal, Patience hooksets, Double/Triple) on a bite
    /// the plan wants, e.g. Cosmic Exploration's 华丽提钩. 0 keeps the normal choice; when the
    /// override is not ready the normal choice is used. Rest decisions are never overridden.
    /// </summary>
    public uint HookActionOverride { get; init; }

    /// <summary>Delay range before hooking a bite, in milliseconds.</summary>
    public int HookDelayMinMs { get; init; } = 250;
    public int HookDelayMaxMs { get; init; } = 650;
}
