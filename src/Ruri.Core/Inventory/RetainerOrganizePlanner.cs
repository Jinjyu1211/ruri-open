using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Progression;

namespace Ruri.Core.Inventory;

/// <summary>A retainer the organize plan may use, with what is known about it.</summary>
public sealed record RetainerSeat(ulong RetainerId, string Name, bool Available, int FreeSlots);

/// <summary>One retainer to open: what goes in and what comes out.</summary>
public sealed record RetainerOrganizeVisit(
    ulong RetainerId,
    string Name,
    IReadOnlyList<RetainerEntrustMove> Entrust,
    IReadOnlyList<RetainerWithdrawAssignment> Withdraw);

public sealed record RetainerOrganizePlan(
    IReadOnlyList<RetainerOrganizeVisit> Visits,
    IReadOnlyList<string> Skipped)
{
    public int Moves => Visits.Sum(static v => v.Entrust.Count + v.Withdraw.Count);
}

/// <summary>
/// Plans 雇员整理 so that as few retainers as possible are opened and no stack moves twice: what the
/// rules and 合并同类 put away goes to a retainer that already holds the item (else to one that is
/// opened anyway), and bag top-ups come from the retainers covering most. 合并同类 is done stack by
/// stack here, with the same protections as the rules: the game's own button also takes protected items.
/// </summary>
public static class RetainerOrganizePlanner
{
    public static RetainerOrganizePlan Plan(
        IReadOnlyList<BagStack> bag,
        RetainerOrganizeSettings settings,
        RetainerEntrustProtection protection,
        Func<uint, RetainerItemFacts?> facts,
        IReadOnlyList<RetainerSeat> seats,
        IReadOnlyList<RetainerHolding> holdings)
    {
        ArgumentNullException.ThrowIfNull(bag);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(protection);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(seats);
        ArgumentNullException.ThrowIfNull(holdings);
        var targets = settings.WithdrawTargets.Where(static t => t.ItemId != 0 && t.Quantity > 0).ToArray();
        var guarded = protection with
        {
            BagTargets = targets.GroupBy(static t => t.ItemId).ToDictionary(static g => g.Key, static g => g.Sum(static t => t.Quantity)),
        };
        var open = seats.Where(static s => s.Available).ToArray();
        var held = open.ToDictionary(static s => s.RetainerId, s => holdings.Where(h => h.RetainerId == s.RetainerId)
            .SelectMany(static h => h.Items).Where(static i => i.Quantity > 0)
            .GroupBy(static i => (i.ItemId, i.Hq)).ToDictionary(static g => g.Key, static g => g.Sum(static i => i.Quantity)));
        var free = open.ToDictionary(static s => s.RetainerId, static s => s.FreeSlots);
        var skipped = new List<string>();

        // Top-ups first: those retainers are opened anyway and can take things in.
        var withdraw = RetainerWithdrawPlanner.Plan(
            RetainerWithdrawPlanner.Shortfall(
                targets.Select(static t => new RetainerMaterialNeed(t.ItemId, t.HqOnly, t.Quantity)).ToArray(),
                (id, hq) => bag.Where(s => s.ItemId == id && s.Hq == hq && !s.Collectable).Sum(static s => s.Quantity)),
            holdings.Where(h => held.ContainsKey(h.RetainerId)).ToArray());
        var visited = withdraw.Retainers.ToList();

        var byRules = settings.EntrustByRules
            ? RetainerEntrustPlanner.Plan(bag, settings.EntrustRules, guarded, facts, int.MaxValue)
            : RetainerEntrustPlan.Empty;
        skipped.AddRange(byRules.Skipped);
        var entrust = new Dictionary<ulong, List<RetainerEntrustMove>>();
        void Place(RetainerEntrustMove move, ulong retainerId, bool needsSlot)
        {
            if (!entrust.TryGetValue(retainerId, out var list))
                entrust[retainerId] = list = [];
            list.Add(move);
            if (needsSlot)
                free[retainerId]--;
            if (!visited.Contains(retainerId))
                visited.Add(retainerId);
        }

        // Items at home somewhere are placed first, so the others can join a retainer opened for them.
        var groups = byRules.Moves.GroupBy(static m => (m.Stack.ItemId, m.Stack.Hq))
            .OrderByDescending(g => open.Any(s => held[s.RetainerId].ContainsKey(g.Key)))
            .ThenBy(static g => g.Key.ItemId).ThenBy(static g => g.Key.Hq);
        foreach (var group in groups)
        {
            var crystal = facts(group.Key.ItemId)?.IsCrystal == true;
            foreach (var move in group)
            {
                var seat = open
                    .Where(s => crystal || free[s.RetainerId] > 0)
                    .OrderByDescending(s => held[s.RetainerId].GetValueOrDefault(group.Key))
                    .ThenBy(s => visited.Contains(s.RetainerId) ? visited.IndexOf(s.RetainerId) : int.MaxValue)
                    .FirstOrDefault();
                if (seat is null)
                {
                    skipped.Add($"{move.Name}：没有雇员有空格");
                    break;
                }

                Place(move, seat.RetainerId, !crystal);
            }
        }

        if (settings.MergeDuplicates)
        {
            var ruled = byRules.Moves.Select(static m => m.Stack.ItemId).ToHashSet();
            foreach (var group in bag.Where(static s => s.ItemId != 0 && s.Quantity > 0 && !s.Collectable)
                         .GroupBy(static s => (s.ItemId, s.Hq)).OrderBy(static g => g.Key.ItemId).ThenBy(static g => g.Key.Hq))
            {
                // A rule (with its keep count) or a top-up decides about its item alone.
                if (facts(group.Key.ItemId) is not { StackSize: > 1 } info || ruled.Contains(info.ItemId) || guarded.BagTargets.ContainsKey(info.ItemId)
                    || (settings.EntrustByRules && settings.EntrustRules.Any(r => r.Matches(info))))
                    continue;
                var home = open.Where(s => held[s.RetainerId].ContainsKey(group.Key))
                    .OrderByDescending(s => visited.Contains(s.RetainerId)).ThenByDescending(s => held[s.RetainerId][group.Key]).FirstOrDefault();
                if (home is null)
                    continue;
                if (RetainerEntrustPlanner.ProtectionReason(info, guarded) is { } reason)
                {
                    skipped.Add($"{info.Name}：{reason}");
                    continue;
                }

                foreach (var stack in group.OrderBy(static s => s.Container).ThenBy(static s => s.Slot))
                {
                    // Whether it fits into the retainer's started stacks is only known once he is open.
                    Place(new RetainerEntrustMove(stack, info.Name), home.RetainerId, needsSlot: false);
                }
            }
        }

        // Putting away first: it frees the bag slots the top-ups need.
        var visits = visited.Select(id => open.First(s => s.RetainerId == id))
            .Select(s => new RetainerOrganizeVisit(s.RetainerId, s.Name, entrust.GetValueOrDefault(s.RetainerId) ?? [],
                withdraw.Assignments.Where(a => a.RetainerId == s.RetainerId).ToArray()))
            .OrderBy(static v => v.Withdraw.Count > 0 ? 1 : 0)
            .ToArray();
        return new RetainerOrganizePlan(visits, skipped.Distinct().ToArray());
    }

    /// <summary>Whether a bag stack fits into the open retainer: into started stacks of the same item, or into a free slot.</summary>
    public static bool Fits(BagStack stack, int stackSize, bool crystal, IReadOnlyList<BagStack> retainer, int freeSlots)
    {
        ArgumentNullException.ThrowIfNull(retainer);
        var same = retainer.Where(s => s.ItemId == stack.ItemId && s.Hq == stack.Hq && !s.Collectable).ToArray();
        if (crystal)
            return same.Sum(static s => s.Quantity) + stack.Quantity <= 9999;
        return freeSlots > 0 || (stackSize > 1 && same.Sum(s => Math.Max(0, stackSize - s.Quantity)) >= stack.Quantity);
    }
}
