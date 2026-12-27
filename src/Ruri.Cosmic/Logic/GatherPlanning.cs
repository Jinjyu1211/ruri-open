using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

/// <summary>Status ids used by cosmic gathering (CN Status sheet checked).</summary>
public static class GatherStatus
{
    public const uint GatherChanceUp = 218;
    public const uint GatherChanceUpLimited = 754;
    public const uint YieldUp = 219;
    public const uint BountifulMiner = 1286;
    public const uint BountifulBotanist = 756;
    public const uint GiftII = 759;
    public const uint GiftI = 2666;
    public const uint Tidings = 2667;
    public const uint EurekaMoment = 2765;
    public const uint Scrutiny = 757;
    public const uint CollectorsHighStandard = 3911;
    public const uint GreaterReachReady = 4437;
    public const uint CollectorsGlove = 805;
    public const uint WellFed = 48;
}

/// <summary>Action ids per skill (botanist, miner) from the CN Action sheet.</summary>
public static class CosmicGatherActions
{
    public static readonly IReadOnlyDictionary<CosmicGatherSkill, (uint Miner, uint Botanist, uint Status)> Ids = new Dictionary<CosmicGatherSkill, (uint, uint, uint)>
    {
        [CosmicGatherSkill.GiftII] = (25589, 25590, GatherStatus.GiftII),
        [CosmicGatherSkill.GiftI] = (21177, 21178, GatherStatus.GiftI),
        [CosmicGatherSkill.Tidings] = (21203, 21204, GatherStatus.Tidings),
        [CosmicGatherSkill.YieldII] = (241, 224, GatherStatus.YieldUp),
        [CosmicGatherSkill.YieldI] = (239, 222, GatherStatus.YieldUp),
        [CosmicGatherSkill.BountifulII] = (272, 273, 0),
        [CosmicGatherSkill.WiseToTheWorld] = (26521, 26522, GatherStatus.EurekaMoment),
        [CosmicGatherSkill.AgelessWords] = (232, 215, 0),
        [CosmicGatherSkill.FieldMasteryIII] = (295, 294, GatherStatus.GatherChanceUp),
        [CosmicGatherSkill.FieldMasteryII] = (237, 220, GatherStatus.GatherChanceUp),
        [CosmicGatherSkill.FieldMasteryI] = (235, 218, GatherStatus.GatherChanceUp),
        [CosmicGatherSkill.ClearVision] = (4072, 4086, GatherStatus.GatherChanceUpLimited),
    };

    public const uint CollectMiner = 240;
    public const uint CollectBotanist = 815;
    public const uint ScrutinyMiner = 22185;
    public const uint ScrutinyBotanist = 22189;
    public const uint MeticulousMiner = 22184;
    public const uint MeticulousBotanist = 22188;
    public const uint BrazenMiner = 22183;
    public const uint BrazenBotanist = 22187;

    /// <summary>GeneralAction 27 = the second duty-action slot ("任务指令2"), which carries the mission's temporary action.</summary>
    public const uint DutyActionSlot2 = 27;

    /// <summary>GeneralAction 26 = the first duty-action slot ("任务指令1"), Stellar Return in cosmic zones.</summary>
    public const uint DutyActionSlot1 = 26;

    public static uint For(CosmicGatherSkill s, byte job) => job == CosmicJobs.Botanist ? Ids[s].Botanist : Ids[s].Miner;
}

public enum GatherStepKind : byte
{
    UseAction,
    UseDutyAction,
    GatherSlot,
    Collect,
    Wait,
}

public readonly record struct GatherStep(GatherStepKind Kind, uint ActionId = 0, int Slot = -1, CosmicGatherSkill? Skill = null)
{
    public static readonly GatherStep Wait = new(GatherStepKind.Wait);
}

public readonly record struct NodeSlot(int Index, uint ItemId, int Chance, int BoonChance, bool Collectable, bool Available);

public sealed record NodeState(IReadOnlyList<NodeSlot> Slots, int Integrity, int MaxIntegrity)
{
    public bool Untouched => Integrity == MaxIntegrity;
}

public sealed class SkillContext
{
    public required byte Job { get; init; }
    public required int Gp { get; init; }
    public required int MaxGp { get; init; }
    public required int Level { get; init; }
    public required Func<uint, bool> HasStatus { get; init; }
    public required Func<uint, bool> ActionReady { get; init; }
    public required Func<uint, (int Level, int Cost)> ActionInfo { get; init; }

    public bool Affordable(uint actionId, int minGp)
    {
        var (level, cost) = ActionInfo(actionId);
        return Level >= level && Gp >= Math.Max(cost, minGp) && ActionReady(actionId);
    }
}

/// <summary>Per-mission skill use counters (reset when a mission is accepted).</summary>
public sealed class SkillUseCounter
{
    private readonly Dictionary<CosmicGatherSkill, int> _uses = [];

    public int GreaterReachUses { get; set; }

    public int Get(CosmicGatherSkill s) => _uses.TryGetValue(s, out var v) ? v : 0;

    public void Add(CosmicGatherSkill s) => _uses[s] = Get(s) + 1;

    public void Reset()
    {
        _uses.Clear();
        GreaterReachUses = 0;
    }
}

public static class GatherPlanner
{
    /// <summary>Skill set for the built-in "default" profile, generated from mission traits.</summary>
    public static HashSet<CosmicGatherSkill> DefaultEnabled(MissionInfo m, RunMode mode)
    {
        if (mode == RunMode.Leveling)
            return Enum.GetValues<CosmicGatherSkill>().Where(s => s != CosmicGatherSkill.BountifulII).ToHashSet();
        var set = new HashSet<CosmicGatherSkill> { CosmicGatherSkill.WiseToTheWorld };
        if (m.Has(MissionTraits.GreaterReachBoonChain) || m.Has(MissionTraits.GreaterReachBoon))
            set.UnionWith([CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.AgelessWords]);
        else if (m.Has(MissionTraits.GreaterReachChain))
            set.Add(CosmicGatherSkill.AgelessWords);
        else if (m.Has(MissionTraits.GreaterReachQuantity))
            set.UnionWith([CosmicGatherSkill.YieldII, CosmicGatherSkill.AgelessWords]);
        else if (m.Has(MissionTraits.QuantityScored))
            set.UnionWith([CosmicGatherSkill.YieldII, CosmicGatherSkill.BountifulII]);
        else if (m.IsDualClass)
            set.UnionWith([CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.YieldII]);
        else if (m.Has(MissionTraits.BoonScored))
            set.UnionWith([CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.AgelessWords]);
        else if (m.Has(MissionTraits.ChainScored))
            set.Add(CosmicGatherSkill.AgelessWords);
        else
            set.UnionWith([CosmicGatherSkill.AgelessWords, CosmicGatherSkill.YieldII]);
        return set;
    }

    public static bool IsEnabled(CosmicGatherSkill s, GatherProfile profile, HashSet<CosmicGatherSkill>? generated)
        => generated != null ? generated.Contains(s) : profile.Skill(s).Enabled;

    /// <summary>The slot to gather: largest positive shortfall, else the first non-collectable slot.</summary>
    public static int ChooseSlot(NodeState node, IReadOnlyList<ItemAmount> minimums, Func<uint, int> held, bool firstNonEmpty = false)
    {
        if (!firstNonEmpty)
        {
            var bestGap = 0;
            var best = -1;
            foreach (var req in minimums)
            {
                var gap = req.Amount - held(req.ItemId);
                if (gap <= bestGap)
                    continue;
                var slot = node.Slots.FirstOrDefault(s => s.Available && s.ItemId == req.ItemId);
                if (slot.ItemId == 0)
                    continue;
                bestGap = gap;
                best = slot.Index;
            }

            if (best >= 0)
                return best;
        }

        foreach (var s in node.Slots)
            if (s.Available && s.ItemId != 0 && !s.Collectable)
                return s.Index;
        return -1;
    }

    /// <summary>Next step at a normal node: one skill or one gather per call.</summary>
    public static GatherStep NextNormal(
        MissionInfo mission,
        NodeState node,
        int slot,
        SkillContext sk,
        GatherProfile profile,
        HashSet<CosmicGatherSkill>? generated,
        SkillUseCounter uses,
        bool greaterReachSlotReady)
    {
        if (slot < 0)
            return GatherStep.Wait;
        var target = node.Slots[slot];

        bool Usable(CosmicGatherSkill s)
        {
            if (!IsEnabled(s, profile, generated))
                return false;
            var cfg = profile.Skill(s);
            if (cfg.MaxUses >= 0 && uses.Get(s) >= cfg.MaxUses)
                return false;
            return sk.Affordable(CosmicGatherActions.For(s, sk.Job), cfg.MinGp);
        }

        GatherStep Use(CosmicGatherSkill s) => new(GatherStepKind.UseAction, CosmicGatherActions.For(s, sk.Job), slot, s);

        // Gather chance: cheapest tier that reaches 100, else the best affordable one.
        if (target.Chance is > 0 and < 100 && !sk.HasStatus(GatherStatus.GatherChanceUp))
        {
            var gap = 100 - target.Chance;
            CosmicGatherSkill? pick = null;
            if (gap <= 5 && Usable(CosmicGatherSkill.FieldMasteryI)) pick = CosmicGatherSkill.FieldMasteryI;
            else if (gap <= 15 && Usable(CosmicGatherSkill.FieldMasteryII)) pick = CosmicGatherSkill.FieldMasteryII;
            else if (gap <= 50 && Usable(CosmicGatherSkill.FieldMasteryIII)) pick = CosmicGatherSkill.FieldMasteryIII;
            else if (Usable(CosmicGatherSkill.FieldMasteryIII)) pick = CosmicGatherSkill.FieldMasteryIII;
            else if (Usable(CosmicGatherSkill.FieldMasteryII)) pick = CosmicGatherSkill.FieldMasteryII;
            else if (Usable(CosmicGatherSkill.FieldMasteryI)) pick = CosmicGatherSkill.FieldMasteryI;
            if (pick is { } p)
                return Use(p);
        }

        if (target.Chance is > 0 and < 100 && !sk.HasStatus(GatherStatus.GatherChanceUpLimited) && Usable(CosmicGatherSkill.ClearVision))
            return Use(CosmicGatherSkill.ClearVision);

        if (greaterReachSlotReady && sk.HasStatus(GatherStatus.GreaterReachReady) && sk.Gp < sk.MaxGp
            && (node.Integrity == 1 || node.Integrity == node.MaxIntegrity - 4))
            return new GatherStep(GatherStepKind.UseDutyAction, CosmicGatherActions.DutyActionSlot2, slot);

        var full = node.Untouched;
        if (target.BoonChance < 100 && full && !sk.HasStatus(GatherStatus.GiftII) && !sk.HasStatus(GatherStatus.GiftI))
        {
            if (Usable(CosmicGatherSkill.GiftII))
                return Use(CosmicGatherSkill.GiftII);
            if (Usable(CosmicGatherSkill.GiftI))
                return Use(CosmicGatherSkill.GiftI);
        }

        if (full && !sk.HasStatus(GatherStatus.Tidings) && Usable(CosmicGatherSkill.Tidings))
            return Use(CosmicGatherSkill.Tidings);
        if (full && !sk.HasStatus(GatherStatus.YieldUp))
        {
            if (node.MaxIntegrity >= profile.Skill(CosmicGatherSkill.YieldII).MinIntegrity && Usable(CosmicGatherSkill.YieldII))
                return Use(CosmicGatherSkill.YieldII);
            if (node.MaxIntegrity >= profile.Skill(CosmicGatherSkill.YieldI).MinIntegrity && Usable(CosmicGatherSkill.YieldI))
                return Use(CosmicGatherSkill.YieldI);
        }

        if (!sk.HasStatus(GatherStatus.BountifulMiner) && !sk.HasStatus(GatherStatus.BountifulBotanist) && Usable(CosmicGatherSkill.BountifulII))
            return Use(CosmicGatherSkill.BountifulII);
        if (node.Integrity == 1 && sk.HasStatus(GatherStatus.EurekaMoment) && Usable(CosmicGatherSkill.WiseToTheWorld))
            return Use(CosmicGatherSkill.WiseToTheWorld);
        if (node.Integrity == 1 && node.MaxIntegrity >= profile.Skill(CosmicGatherSkill.AgelessWords).MinIntegrity
            && uses.GreaterReachUses < 4 && Usable(CosmicGatherSkill.AgelessWords))
            return Use(CosmicGatherSkill.AgelessWords);

        return new GatherStep(GatherStepKind.GatherSlot, 0, slot);
    }

    public sealed record CollectableState(int Collectability, int MaxCollectability, int Integrity, int MaxIntegrity, int HighThreshold, int MeticulousGain);

    /// <summary>
    /// Collectable window. Raise phase while below the top threshold with integrity &gt; 1 and not
    /// stalled; then collect (Wise to the World / Ageless Words to extend when integrity is 1).
    /// </summary>
    public static GatherStep NextCollectable(
        CollectableState s,
        SkillContext sk,
        int highStandardCharges,
        int chargesAtNodeEntry,
        bool alwaysUseHighStandard,
        bool stalled)
    {
        var miner = sk.Job != CosmicJobs.Botanist;
        var target = s.HighThreshold > 0 ? Math.Min(s.HighThreshold, s.MaxCollectability > 0 ? s.MaxCollectability : s.HighThreshold) : s.MaxCollectability;
        var scrutinyId = miner ? CosmicGatherActions.ScrutinyMiner : CosmicGatherActions.ScrutinyBotanist;
        var canScrutiny = !sk.HasStatus(GatherStatus.Scrutiny) && sk.Gp >= 200 && sk.ActionReady(scrutinyId);
        var meticulous = miner ? CosmicGatherActions.MeticulousMiner : CosmicGatherActions.MeticulousBotanist;
        var brazen = miner ? CosmicGatherActions.BrazenMiner : CosmicGatherActions.BrazenBotanist;

        var raise = s.Integrity > 1 && s.Collectability < target && !stalled;
        if (raise)
        {
            if (!sk.HasStatus(GatherStatus.CollectorsHighStandard))
            {
                if (highStandardCharges > 0 && (highStandardCharges >= chargesAtNodeEntry || alwaysUseHighStandard))
                    return new GatherStep(GatherStepKind.UseDutyAction, CosmicGatherActions.DutyActionSlot2);
                if (canScrutiny)
                    return new GatherStep(GatherStepKind.UseAction, scrutinyId);
                return new GatherStep(GatherStepKind.UseAction, meticulous);
            }

            if (canScrutiny)
                return new GatherStep(GatherStepKind.UseAction, scrutinyId);
            if (target - s.Collectability <= s.MeticulousGain)
                return new GatherStep(GatherStepKind.UseAction, meticulous);
            return new GatherStep(GatherStepKind.UseAction, brazen);
        }

        if (s.Integrity == 1 && s.Integrity < s.MaxIntegrity && sk.HasStatus(GatherStatus.EurekaMoment))
            return new GatherStep(GatherStepKind.UseAction, CosmicGatherActions.For(CosmicGatherSkill.WiseToTheWorld, sk.Job));
        if (s.Integrity == 1 && sk.Gp >= 300 && sk.ActionReady(CosmicGatherActions.For(CosmicGatherSkill.AgelessWords, sk.Job)))
            return new GatherStep(GatherStepKind.UseAction, CosmicGatherActions.For(CosmicGatherSkill.AgelessWords, sk.Job));
        return new GatherStep(GatherStepKind.Collect, miner ? CosmicGatherActions.CollectMiner : CosmicGatherActions.CollectBotanist);
    }

    /// <summary>
    /// Stall detection for collectables: stalled when two finished raise actions in a row did not
    /// change collectability, with a 5 s no-change fallback.
    /// </summary>
    public sealed class CollectableStallTracker
    {
        private int _lastValue = -1;
        private int _unchanged;
        private DateTime _changedAt = DateTime.MinValue;

        public void Reset()
        {
            _lastValue = -1;
            _unchanged = 0;
            _changedAt = DateTime.MinValue;
        }

        /// <summary>Call after each completed action (not while executing).</summary>
        public void ActionCompleted(int collectability, DateTime now)
        {
            if (collectability != _lastValue)
            {
                _lastValue = collectability;
                _unchanged = 0;
                _changedAt = now;
            }
            else
            {
                _unchanged++;
            }
        }

        public bool IsStalled(DateTime now)
            => _unchanged >= 2 || (_changedAt != DateTime.MinValue && now - _changedAt > TimeSpan.FromSeconds(5));
    }

    private static readonly (uint Id, bool Hq, int Restore)[] CordialOrder =
    [
        (12669, false, 400),
        (6141, true, 350),
        (6141, false, 300),
        (16911, true, 200),
        (16911, false, 150),
    ];

    /// <summary>Cordial choice (Hi, HQ, NQ, HQ watered, NQ watered; reversible), respecting overcap.</summary>
    public static (uint ItemId, bool Hq)? ChooseCordial(int gp, int maxGp, bool reverse, bool preventOvercap, Func<uint, bool, bool> has)
    {
        for (var i = 0; i < CordialOrder.Length; i++)
        {
            var c = CordialOrder[reverse ? CordialOrder.Length - 1 - i : i];
            if (!has(c.Id, c.Hq))
                continue;
            if (preventOvercap && gp + c.Restore > maxGp)
                continue;
            return (c.Id, c.Hq);
        }

        return null;
    }
}
