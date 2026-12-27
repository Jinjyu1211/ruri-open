using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Island;

/// <summary>What the owner allows. Everything defaults to off.</summary>
public sealed record IslandActionOptions
{
    /// <summary>允许操作无人岛. Off: plans are made and shown, nothing runs.</summary>
    public bool Enabled { get; init; }

    public bool Schedule { get; init; }

    /// <summary>Coming working days to schedule.</summary>
    public int ScheduleDays { get; init; } = 1;

    public bool CollectGranary { get; init; }

    public bool CollectPasture { get; init; }

    public bool CollectFarm { get; init; }

    /// <summary>Harvest and sow by hand.</summary>
    public bool ManualFarm { get; init; }

    public bool SpendCowries { get; init; }

    public int CowryReserve { get; init; }

    public bool Expeditions { get; init; }

    public bool FarmCare { get; init; }

    public bool Export { get; init; }

    public int ExportReserve { get; init; }

    public bool ExportProduce { get; init; }

    public bool ExportLeavings { get; init; }
}

/// <summary>One craft to put into the agenda.</summary>
/// <param name="Workshop">Agenda row, 0-3.</param>
/// <param name="StartSlot">Hour of the cycle, 0-23.</param>
public sealed record IslandCraft(int Day, int Workshop, int StartSlot, int ProductId, int Hours);

/// <summary>One entry the agenda shows.</summary>
/// <param name="Locked">Running or past.</param>
public sealed record IslandAgendaEntry(int Workshop, int StartSlot, int ProductId, int Hours, bool Locked);

/// <summary>The agenda of one cycle as the open workshop panel shows it.</summary>
public sealed record IslandAgenda(int Cycle, int CycleInProgress, IReadOnlyList<IslandAgendaEntry> Entries);

public sealed record IslandExpeditionStep(int Granary, IslandExpedition Area, int Days, int Cost);

public sealed record IslandPlanting(int Slot, int SeedPouchId, bool Care);

public sealed record IslandExport(int PouchId, int Amount, int UnitValue, bool Islander);

/// <param name="Harvest">Plots to look at in harvest mode (only ripe ones can be targeted there).</param>
public sealed record IslandActionPlan(
    IReadOnlyList<IslandCraft> Crafts,
    IReadOnlyList<int> CollectGranaries,
    IReadOnlyList<IslandExpeditionStep> Expeditions,
    int Leavings,
    int CareYield,
    IReadOnlyList<int> Harvest,
    IReadOnlyList<IslandPlanting> Plantings,
    IReadOnlyList<IslandExport> Exports,
    IReadOnlyList<string> Skipped)
{
    public static IslandActionPlan Empty { get; } = new([], [], [], 0, 0, [], [], [], []);

    /// <summary>青船币 the plan would spend now.</summary>
    public int Cost => Expeditions.Sum(static e => e.Cost) + (Plantings.Count(static p => p.Care) * IslandCosts.CarePerDay);

    public bool IsEmpty => Crafts.Count == 0 && CollectGranaries.Count == 0 && Expeditions.Count == 0 && Leavings == 0 && CareYield == 0
        && Harvest.Count == 0 && Plantings.Count == 0 && Exports.Count == 0;
}

/// <summary>CN client 2026.11 numbers (read from its code).</summary>
public static class IslandCosts
{
    /// <summary>青船币 for each day an expedition gets longer.</summary>
    public const int ExpeditionPerDay = 50;

    /// <summary>青船币 a day for one plot or animal under care.</summary>
    public const int CarePerDay = 5;

    public const int ExpeditionDays = 7;

    public const int PouchCap = 999;

    /// <summary>谢尔达莱青船币.</summary>
    public const uint SeafarerCowry = 37549;

    /// <summary>谢尔达莱绿岛币.</summary>
    public const uint IslanderCowry = 37550;
}

/// <summary>Workshop agenda rules.</summary>
public static class IslandSchedule
{
    public const int HoursPerDay = 24;

    /// <summary>Hour of the agenda (0 = start of the cycle) as ScheduleCraft wants it.</summary>
    public static byte StartHour(int slot)
    {
        if (slot is < 0 or >= HoursPerDay)
            throw new ArgumentOutOfRangeException(nameof(slot));
        return (byte)((slot + 17) % 24);
    }

    /// <summary>The crafts of one planned day. Null when the plan does not fit the agenda.</summary>
    /// <param name="rows">Agenda row of each planned workshop (<see cref="IslandPlanner.WorkshopRows"/>).</param>
    public static IReadOnlyList<IslandCraft>? Crafts(IslandCatalog catalog, WorkshopDayPlan day, IReadOnlyList<int> rows)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(day);
        ArgumentNullException.ThrowIfNull(rows);
        if (day.Workshops.Count != rows.Count)
            return null;
        var products = catalog.Products.ToDictionary(static p => p.Id);
        var result = new List<IslandCraft>();
        for (var w = 0; w < rows.Count; w++)
        {
            var slot = 0;
            foreach (var id in day.Workshops[w])
            {
                if (!products.TryGetValue(id, out var product) || product.Hours <= 0 || slot + product.Hours > HoursPerDay)
                    return null;
                result.Add(new IslandCraft(day.Day, rows[w], slot, id, product.Hours));
                slot += product.Hours;
            }
        }

        return result;
    }

    /// <summary>
    /// What still has to be entered. An agenda that already holds anything else is left alone: ruri does
    /// not delete what the player planned.
    /// </summary>
    public static (IReadOnlyList<IslandCraft> Missing, string? Conflict) Compare(IReadOnlyList<IslandCraft> wanted, IslandAgenda agenda)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(agenda);
        var open = wanted.ToList();
        foreach (var entry in agenda.Entries)
        {
            var at = open.FindIndex(c => c.Day == agenda.Cycle && c.Workshop == entry.Workshop && c.StartSlot == entry.StartSlot
                && c.ProductId == entry.ProductId && c.Hours == entry.Hours);
            if (at < 0)
                return ([], $"第 {agenda.Cycle + 1} 天的工房 {entry.Workshop + 1} 已经有别的安排，没有动。");
            open.RemoveAt(at);
        }

        return (open, null);
    }

    /// <summary>Materials of crafts (pouch row → amount).</summary>
    public static Dictionary<int, int> Materials(IslandCatalog catalog, IEnumerable<int> productIds)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(productIds);
        var products = catalog.Products.ToDictionary(static p => p.Id);
        var result = new Dictionary<int, int>();
        foreach (var id in productIds)
        {
            if (!products.TryGetValue(id, out var product))
                continue;
            foreach (var material in product.Materials)
                result[material.PouchId] = result.GetValueOrDefault(material.PouchId) + material.Amount;
        }

        return result;
    }

    /// <summary>Materials that are not there for <paramref name="crafts"/> beside what is already planned.</summary>
    public static IReadOnlyDictionary<int, int> Shortage(
        IslandCatalog catalog, IEnumerable<IslandCraft> crafts, IReadOnlyDictionary<int, int> pouch, IReadOnlyDictionary<int, int> allocated)
    {
        ArgumentNullException.ThrowIfNull(pouch);
        ArgumentNullException.ThrowIfNull(allocated);
        return Materials(catalog, crafts.Select(static c => c.ProductId))
            .Select(m => (m.Key, Lack: m.Value + allocated.GetValueOrDefault(m.Key) - pouch.GetValueOrDefault(m.Key)))
            .Where(static m => m.Lack > 0)
            .ToDictionary(static m => m.Key, static m => m.Lack);
    }
}

/// <summary>Turns a proposal into the steps the owner's settings allow, with the reason for every step that is left out.</summary>
public static class IslandActionPlanner
{
    /// <param name="cowries">青船币 on hand, null when not read (then nothing is spent).</param>
    public static IslandActionPlan Build(IslandCatalog catalog, IslandState state, IslandPlan plan, IslandActionOptions options, int? cowries)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(options);
        var skipped = new List<string>();
        var crafts = options.Schedule ? Crafts(catalog, state, plan, options, skipped) : [];
        var budget = options.SpendCowries && cowries is { } have ? Math.Max(0, have - Math.Max(0, options.CowryReserve)) : 0;

        var collect = new List<int>();
        if (options.CollectGranary)
        {
            if (state.GranaryRuns is not { } runs)
                skipped.Add("仓库没有读到，没有收取。");
            else
                collect.AddRange(runs.Where(static r => r.HasResources).Select(static r => r.Slot));
        }

        var expeditions = options.Expeditions ? Expeditions(state, plan, options, cowries, collect, ref budget, skipped) : [];

        var leavings = 0;
        if (options.CollectPasture)
        {
            if (state.Animals is not { } animals)
            {
                skipped.Add("牧场没有读到，没有收取。");
            }
            else
            {
                leavings = animals.Sum(static a => a.Leavings1 + a.Leavings2);
                if (animals.Any(static a => a.ManualLeavings))
                    skipped.Add("有动物要手动收获，这一版不做。");
            }
        }

        var yield = 0;
        var harvest = new List<int>();
        List<IslandPlanting> plantings = [];
        if (options.CollectFarm || options.ManualFarm || options.FarmCare)
        {
            if (state.Farm is not { } farm)
            {
                skipped.Add("耕地没有读到，没有处理。");
            }
            else
            {
                if (options.CollectFarm)
                    yield = farm.Sum(static s => s.Yield);
                if (options.ManualFarm)
                    harvest.AddRange(farm.Where(static s => s.SeedPouchId != 0 && !s.UnderCare).Select(static s => s.Slot));
                plantings = Plantings(farm, plan, options, cowries, ref budget, skipped);
            }
        }

        var exports = options.Export ? Exports(catalog, state, plan, options, skipped) : [];
        return new IslandActionPlan(crafts, collect, expeditions, leavings, yield, harvest, plantings, exports, skipped);
    }

    private static List<IslandCraft> Crafts(IslandCatalog catalog, IslandState state, IslandPlan plan, IslandActionOptions options, List<string> skipped)
    {
        var result = new List<IslandCraft>();
        if (plan.Workshop.Days.Count == 0)
        {
            skipped.Add("没有可以安排的工房日。");
            return result;
        }

        if (state.Day is not { } today || state.RestDays is not { } rest)
        {
            skipped.Add("工房日或休息日没有读到，没有排班。");
            return result;
        }

        if (state.Pouch is not { } pouch)
        {
            skipped.Add("开拓包没有读到，没有排班。");
            return result;
        }

        if (IslandPlanner.WorkshopRows(catalog, state) is not { } rows)
        {
            skipped.Add("开拓工房的位置不连续（有工房还没建好），没有排班。");
            return result;
        }

        foreach (var day in plan.Workshop.Days.Take(Math.Clamp(options.ScheduleDays, 1, IslandDemand.DaysPerSeason)))
        {
            if (day.Day <= today || day.Day >= IslandDemand.DaysPerSeason || rest.Contains(day.Day))
            {
                skipped.Add($"第 {day.Day + 1} 天不能安排。");
                break;
            }

            if (IslandSchedule.Crafts(catalog, day, rows) is not { } crafts)
            {
                skipped.Add($"第 {day.Day + 1} 天的方案放不进日程。");
                break;
            }

            // Later days go without when the materials end; the run checks again with what is already planned.
            var lack = IslandSchedule.Shortage(catalog, result.Concat(crafts), pouch, new Dictionary<int, int>());
            if (lack.Count > 0)
            {
                skipped.Add($"第 {day.Day + 1} 天材料不够，没有排：{string.Join("，", lack.Select(l => $"{catalog.PouchName(l.Key)} 差 {l.Value}"))}");
                break;
            }

            result.AddRange(crafts);
        }

        return result;
    }

    private static List<IslandExpeditionStep> Expeditions(
        IslandState state, IslandPlan plan, IslandActionOptions options, int? cowries, List<int> collect, ref int budget, List<string> skipped)
    {
        var result = new List<IslandExpeditionStep>();
        if (!options.SpendCowries)
        {
            skipped.Add("探索要花青船币，没有开「允许花青船币」。");
            return result;
        }

        if (cowries is null)
        {
            skipped.Add("青船币数量没有读到，没有派探索。");
            return result;
        }

        if (state.GranaryRuns is not { } runs || plan.Granary is not { } choice)
        {
            skipped.Add("仓库没有读到，没有派探索。");
            return result;
        }

        var built = state.Granaries.Where(static g => g.Level > 0).Select(static g => g.Slot).ToHashSet();
        var ready = runs.Where(r => built.Contains(r.Slot)).OrderBy(static r => r.Slot).ToList();
        // A run that already goes where the plan wants keeps going there.
        var left = choice.Areas.ToList();
        var picks = new Dictionary<int, IslandExpedition>();
        foreach (var run in ready.Where(static r => r.DaysLeft > 0))
        {
            if (left.Find(a => a.Id == run.AreaId) is not { } same)
                continue;
            picks[run.Slot] = same;
            left.Remove(same);
        }

        foreach (var run in ready)
        {
            if (!picks.TryGetValue(run.Slot, out var area))
            {
                if (left.Count == 0)
                    continue;
                area = left[0];
                left.RemoveAt(0);
            }

            if (run.HasResources && !collect.Contains(run.Slot))
            {
                skipped.Add($"仓库 {run.Slot + 1} 还有没领的素材，没有派探索。");
                continue;
            }

            if (run.DaysLeft >= IslandCosts.ExpeditionDays && run.AreaId == area.Id)
                continue;
            var cost = (IslandCosts.ExpeditionDays - Math.Min(run.DaysLeft, IslandCosts.ExpeditionDays)) * IslandCosts.ExpeditionPerDay;
            if (cost > budget)
            {
                skipped.Add($"仓库 {run.Slot + 1} 的探索要 {cost} 青船币，扣掉保留数不够。");
                continue;
            }

            budget -= cost;
            result.Add(new IslandExpeditionStep(run.Slot, area, IslandCosts.ExpeditionDays, cost));
        }

        return result;
    }

    private static List<IslandPlanting> Plantings(
        IReadOnlyList<IslandFarmSlot> farm, IslandPlan plan, IslandActionOptions options, int? cowries, ref int budget, List<string> skipped)
    {
        var result = new List<IslandPlanting>();
        if (!options.FarmCare && !options.ManualFarm)
            return result;
        if (plan.Crops is not { } crops)
        {
            skipped.Add("没有作物建议，没有播种。");
            return result;
        }

        var care = options.FarmCare && options.SpendCowries && cowries is not null;
        if (options.FarmCare && !care)
            skipped.Add("托管要花青船币，没有开「允许花青船币」或者没有读到数量。");
        var tooFew = false;
        var empty = farm.Where(static s => s.SeedPouchId == 0 && !s.UnderCare).Select(static s => s.Slot).ToHashSet();
        foreach (var change in crops.Changes.Where(c => c.FromSeed == 0 && empty.Contains(c.Slot)))
        {
            var cared = care && budget >= IslandCosts.CarePerDay;
            tooFew |= care && !cared;
            if (!cared && !options.ManualFarm)
                continue;
            if (cared)
                budget -= IslandCosts.CarePerDay;
            result.Add(new IslandPlanting(change.Slot, change.ToSeed, cared));
        }

        if (tooFew)
            skipped.Add("青船币扣掉保留数，不够托管所有空地。");
        return result;
    }

    private static List<IslandExport> Exports(IslandCatalog catalog, IslandState state, IslandPlan plan, IslandActionOptions options, List<string> skipped)
    {
        var result = new List<IslandExport>();
        if (state.Pouch is not { } pouch)
        {
            skipped.Add("开拓包没有读到，没有出口。");
            return result;
        }

        foreach (var item in catalog.Pouch.Values.OrderBy(static p => p.Id))
        {
            var allowed = item.Category switch
            {
                // Rare materials share the category; they are paid in 青船币.
                IslandPouchCategory.Material => item.ExportsForIslander,
                IslandPouchCategory.Produce => options.ExportProduce,
                IslandPouchCategory.Leavings => options.ExportLeavings,
                _ => false,
            };
            if (!allowed || item.ExportValue <= 0)
                continue;
            var keep = Math.Max(0, options.ExportReserve) + plan.Workshop.MaterialUse.GetValueOrDefault(item.Id);
            var amount = pouch.GetValueOrDefault(item.Id) - keep;
            if (amount > 0)
                result.Add(new IslandExport(item.Id, amount, item.ExportValue, item.ExportsForIslander));
        }

        return result;
    }

    /// <summary>Pouch rows that would go over the cap when <paramref name="gains"/> are taken.</summary>
    public static IReadOnlyList<int> Overflow(IReadOnlyDictionary<int, int> pouch, IReadOnlyDictionary<int, int> gains)
    {
        ArgumentNullException.ThrowIfNull(pouch);
        ArgumentNullException.ThrowIfNull(gains);
        return gains.Where(g => g.Value > 0 && pouch.GetValueOrDefault(g.Key) + g.Value > IslandCosts.PouchCap).Select(static g => g.Key).ToArray();
    }

    /// <summary>What the mammets collected in the pasture (pouch row → amount). Null when an animal is unknown.</summary>
    public static IReadOnlyDictionary<int, int>? Leavings(IslandCatalog catalog, IEnumerable<IslandAnimalState> animals)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(animals);
        var kinds = catalog.Animals.ToDictionary(static a => a.Id);
        var result = new Dictionary<int, int>();
        foreach (var animal in animals)
        {
            if (!kinds.TryGetValue(animal.KindId, out var kind))
                return null;
            result[kind.Leaving1PouchId] = result.GetValueOrDefault(kind.Leaving1PouchId) + animal.Leavings1;
            result[kind.Leaving2PouchId] = result.GetValueOrDefault(kind.Leaving2PouchId) + animal.Leavings2;
        }

        return result;
    }

    /// <summary>What one granary holds (pouch row → amount).</summary>
    public static IReadOnlyDictionary<int, int> Resources(IslandGranaryState run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var result = run.Normal.ToDictionary(static p => p.Key, static p => p.Value);
        if (run.RareCount > 0)
            result[run.RarePouchId] = result.GetValueOrDefault(run.RarePouchId) + run.RareCount;
        return result;
    }

    /// <summary>One export, cut so the currency does not go over its cap. 0 = none fits.</summary>
    public static int Fitting(IslandExport export, int currency, int currencyCap)
    {
        ArgumentNullException.ThrowIfNull(export);
        if (export.UnitValue <= 0 || currency < 0 || currencyCap <= currency)
            return 0;
        return Math.Min(export.Amount, (currencyCap - currency) / export.UnitValue);
    }
}
