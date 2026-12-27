using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Ruri.Core.Island;

/// <summary>Assumed amounts the client data does not give. They only weigh choices, nothing is ordered by them.</summary>
public sealed record IslandPlanOptions(
    IslandGranaryYield? GranaryYield = null,
    double CropsPerSlot = 10,
    double LeavingsPerAnimal = 14)
{
    public IslandGranaryYield Granary => GranaryYield ?? new IslandGranaryYield(20, 2);
}

public sealed record IslandPlan(
    WorkshopPlan Workshop,
    int UncertainProducts,
    IReadOnlyDictionary<int, int> Missing,
    IslandGranaryChoice? Granary,
    IslandCropPlan? Crops,
    IReadOnlyList<IslandAnimalSwap> Animals,
    IReadOnlyList<IslandGatherStop> Route,
    IReadOnlyList<string> Notes,
    TimeSpan Elapsed);

/// <summary>Turns a look at the island into a proposal. Nothing here acts.</summary>
public static class IslandPlanner
{
    public static IslandPlan Plan(IslandCatalog catalog, IslandState state, IslandDemandLog log, long season, IslandPlanOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(log);
        options ??= new IslandPlanOptions();
        var watch = Stopwatch.StartNew();
        var notes = new List<string>();
        var scarce = Scarce(catalog);
        var free = WorkshopPlan.Empty;
        var bounded = WorkshopPlan.Empty;
        var uncertain = 0;
        if (Problem(catalog, state, log, season, notes) is { } problem)
        {
            uncertain = problem.Products.Count(static p => p.Tracks.Count > 1);
            free = WorkshopSolver.Solve(problem);
            bounded = free;
            if (state.Pouch is { } pouch)
            {
                var stock = scarce.ToDictionary(static id => id, id => pouch.GetValueOrDefault(id));
                if (free.MaterialUse.Any(u => stock.TryGetValue(u.Key, out var have) && u.Value > have))
                    bounded = WorkshopSolver.Solve(problem with { Stock = stock });
            }
            else
            {
                notes.Add("背包没有读到，按材料足够来排。");
            }
        }

        // Gathered materials are wanted for the plan itself, scarce ones for the better plan they would allow.
        var missing = new Dictionary<int, int>();
        foreach (var id in free.MaterialUse.Keys.Union(bounded.MaterialUse.Keys))
        {
            var used = scarce.Contains(id) ? free.MaterialUse.GetValueOrDefault(id) : bounded.MaterialUse.GetValueOrDefault(id);
            var lack = used - (state.Pouch?.GetValueOrDefault(id) ?? 0);
            if (lack > 0)
                missing[id] = lack;
        }

        var worth = Worth(catalog, missing, free, bounded);
        var granaries = state.Granaries.Count(static g => g.Level > 0);
        var granary = granaries > 0
            ? IslandGranaryPlanner.Choose(catalog.Expeditions, granaries, 7, options.Granary, worth)
            : null;
        var crops = state.Farm is { Count: > 0 } farm && state.Pouch is { } bag
            ? IslandCropPlanner.Choose(
                farm.Select(static s => new IslandCropSlot(s.Slot, s.SeedPouchId, s.SeedPouchId != 0 && s.Growth > 0)).ToArray(),
                catalog.Pouch.Values.Where(static p => p.CropPouchId != 0).ToDictionary(static p => p.Id, static p => p.CropPouchId),
                bag,
                options.CropsPerSlot,
                worth)
            : null;
        var kinds = catalog.Animals.ToDictionary(static a => a.Id);
        IReadOnlyList<IslandAnimalSwap> swaps = [];
        if (state.Animals is { } animals && state.PastureSlots is { } slots and > 0)
        {
            swaps = IslandPasturePlanner.Swaps(
                animals.Where(a => kinds.ContainsKey(a.KindId)).Select(a => kinds[a.KindId]).ToArray(),
                slots,
                // Rare spawns cannot be planned on.
                catalog.Animals.Where(static a => a.Rarity < 3).ToArray(),
                options.LeavingsPerAnimal,
                worth);
        }

        var route = IslandGatherRoute.Plan(catalog.GatherAreas, missing, state.Position?.X ?? 0, state.Position?.Z ?? 0);
        return new IslandPlan(bounded, uncertain, missing, granary, crops, swaps, route, notes, watch.Elapsed);
    }

    /// <summary>Crops, leavings and expedition materials: what cannot simply be gathered.</summary>
    public static IReadOnlySet<int> Scarce(IslandCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Pouch.Values
            .Where(static p => p.Category is IslandPouchCategory.Produce or IslandPouchCategory.Leavings)
            .Select(static p => p.Id)
            .Concat(catalog.Expeditions.Select(static e => e.RarePouchId))
            .ToHashSet();
    }

    /// <summary>The workshop problem for the days that are still open, or null with the reason in the notes.</summary>
    public static WorkshopProblem? Problem(IslandCatalog catalog, IslandState state, IslandDemandLog log, long season, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(notes);
        var ratios = Usable(catalog, state).Select(static w => w.Ratio).ToArray();
        if (ratios.Length == 0)
        {
            notes.Add(state.Workshops.Any(static w => w.AwaitsConfirmation)
                ? "没有可用的开拓工房：有一间建好了，要去据点设施管理板确认。"
                : "没有可用的开拓工房。");
            return null;
        }

        if (state.Day is not { } day || state.Popularity is not { } popularity)
        {
            notes.Add("工房数据没有载入：打开一次开拓工房的面板（点「预览」）再试。");
            return null;
        }

        var seen = log.Read(season, static (_, d) => d == 0 ? 0 : null);
        if (seen.Count == 0)
        {
            notes.Add("这一季的供需表还没有看到。");
            return null;
        }

        if (state.Groove is null)
            notes.Add("干劲没有读到，按 0 计算。");
        if (state.RestDays is null)
            notes.Add("休息日没有读到，按全部开工来排。");
        var days = Enumerable.Range(day + 1, Math.Max(0, IslandDemand.DaysPerSeason - day - 1))
            .Where(d => state.RestDays?.Contains(d) != true)
            .ToArray();
        if (days.Length == 0)
        {
            notes.Add("这一季没有剩下的工作日。");
            return null;
        }

        if (state.Today is null)
            notes.Add("今天的工房日程没有读到，没有算进今天的产量。");
        var tracks = IslandDemand.Tracks(seen);
        var products = new List<WorkshopProduct>();
        foreach (var product in catalog.Products.Where(p => p.RankRequired <= state.Rank))
        {
            var ratio = catalog.PopularityRatio(popularity, product.Id);
            if (ratio <= 0 || !tracks.TryGetValue(product.Id, out var track))
                continue;
            products.Add(new WorkshopProduct(
                product, ratio, track, Exported(track, seen[product.Id]) + (state.Today?.Output.GetValueOrDefault(product.Id) ?? 0)));
        }

        return new WorkshopProblem(
            products,
            ratios,
            days,
            (state.Groove ?? 0) + (state.Today?.GrooveToCome ?? 0),
            catalog.Rates.GrooveCap(state.Landmarks),
            catalog.Rates,
            Stock: null,
            MaterialValue: catalog.Pouch.Values.Where(static p => p.ExportValue > 0 && !p.ExportsForIslander)
                .ToDictionary(static p => p.Id, static p => (double)p.ExportValue));
    }

    /// <summary>Agenda row of each workshop of <see cref="Problem"/>, in its order; null when it is not sure which row is which.</summary>
    public static IReadOnlyList<int>? WorkshopRows(IslandCatalog catalog, IslandState state)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(state);
        var rows = Usable(catalog, state).Select(static w => w.Slot).ToArray();
        return rows.Length > 0 && rows.Max() == rows.Length - 1 ? rows : null;
    }

    private static List<(int Slot, int Ratio)> Usable(IslandCatalog catalog, IslandState state)
        => state.Workshops
            .Where(static w => w.Level > 0)
            .Select(w => (w.Slot, Ratio: catalog.Rates.WorkshopRatio(w.Level)))
            .Where(static w => w.Ratio > 0)
            .OrderByDescending(static w => w.Ratio)
            .ThenBy(static w => w.Slot)
            .ToList();

    /// <summary>The fewest exports that explain the latest board entry for the likeliest track.</summary>
    public static int Exported(IReadOnlyList<IslandSupplyTrack> tracks, IReadOnlyList<IslandDemandObservation> seen)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(seen);
        var track = tracks.MaxBy(static t => t.Weight);
        if (track?.Cycle is null || seen.Count == 0)
            return 0;
        var last = seen.MaxBy(static o => o.Day)!;
        for (var made = 0; made <= 64; made++)
        {
            if (IslandDemand.Level(track.Supply[last.Day] + made) >= last.Supply)
                return made;
        }

        return 0;
    }

    private static Dictionary<int, IslandMaterialWorth> Worth(
        IslandCatalog catalog, Dictionary<int, int> missing, WorkshopPlan free, WorkshopPlan bounded)
    {
        // What the missing scarce materials would add to the workshops, spread over them.
        var scarce = Scarce(catalog);
        var units = missing.Where(m => scarce.Contains(m.Key)).Sum(static m => m.Value);
        var extra = units > 0 ? Math.Max(0, free.Net - bounded.Net) / units : 0;
        return catalog.Pouch.Values
            .Where(static p => p.Category is IslandPouchCategory.Material or IslandPouchCategory.RareMaterial
                or IslandPouchCategory.Produce or IslandPouchCategory.Leavings)
            .ToDictionary(
                static p => p.Id,
                p =>
                {
                    // A gathered material is cheap (绿岛币), only a missing one counts for something.
                    var spare = p.ExportsForIslander ? 0.1 : p.ExportValue;
                    var lack = scarce.Contains(p.Id) ? spare + extra : 3;
                    return new IslandMaterialWorth(missing.GetValueOrDefault(p.Id), Math.Max(lack, spare), spare);
                });
    }
}
