using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Island;

/// <summary>A 猫耳小员 request that the plan may fill on the way.</summary>
public sealed record WorkshopFavor(int Remaining, double ValuePerProduct);

/// <summary>One product the solver may schedule.</summary>
/// <param name="PopularityRatio">Percent.</param>
/// <param name="Tracks">Possible supply tracks; weights add up to 1.</param>
/// <param name="Crafted">Exported this season before the first planned day.</param>
public sealed record WorkshopProduct(
    IslandProduct Product,
    int PopularityRatio,
    IReadOnlyList<IslandSupplyTrack> Tracks,
    int Crafted = 0,
    WorkshopFavor? Favor = null);

/// <summary>Everything a workshop plan depends on.</summary>
/// <param name="WorkshopRatios">Rank ratio (percent) of each usable workshop.</param>
/// <param name="Days">The working days to plan (0-6), ascending, rest days left out.</param>
/// <param name="Stock">Materials that cannot be exceeded (pouch row → amount). Materials that are not listed are free to use up.</param>
/// <param name="MaterialValue">青船币 worth of one material, what it would bring elsewhere.</param>
public sealed record WorkshopProblem(
    IReadOnlyList<WorkshopProduct> Products,
    IReadOnlyList<int> WorkshopRatios,
    IReadOnlyList<int> Days,
    int Groove,
    int GrooveCap,
    IslandRates Rates,
    IReadOnlyDictionary<int, int>? Stock = null,
    IReadOnlyDictionary<int, double>? MaterialValue = null,
    int HoursPerDay = 24);

/// <summary>One day: a product sequence (product ids, no gaps) per workshop.</summary>
public sealed record WorkshopDayPlan(
    int Day,
    IReadOnlyList<IReadOnlyList<int>> Workshops,
    int GrooveBefore,
    int GrooveAfter,
    double Cowries,
    double MaterialCost);

public sealed record WorkshopPlan(
    IReadOnlyList<WorkshopDayPlan> Days,
    double Cowries,
    double MaterialCost,
    double FavorValue,
    IReadOnlyDictionary<int, int> MaterialUse,
    IReadOnlyDictionary<int, int> Produced)
{
    public double Net => Cowries - MaterialCost + FavorValue;

    public static WorkshopPlan Empty { get; } = new([], 0, 0, 0, new Dictionary<int, int>(), new Dictionary<int, int>());
}

/// <summary>
/// The compiled problem: flat arrays and the season's price rules. A craft is worth
/// <c>floor(floor(base × rank × (100 + groove)%) × popularity × supply)</c> per product; an efficient craft
/// makes two products for the same time and materials and adds one groove when it starts; exports raise
/// supply after the hour they finish in (so everything that finishes together gets the same price).
/// </summary>
internal sealed class WorkshopModel
{
    private const int MaxCrafted = 191;

    private readonly double[][] _ratio;
    private readonly int[][] _priceBase;
    private readonly int _grooveWidth;

    public WorkshopModel(WorkshopProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        if (problem.Days.Any(static d => d is < 0 or >= IslandDemand.DaysPerSeason)
            || problem.Days.Zip(problem.Days.Skip(1)).Any(static p => p.First >= p.Second))
        {
            throw new ArgumentException("Days must be 0-6 and ascending.", nameof(problem));
        }

        if (problem.WorkshopRatios.Any(static r => r <= 0))
            throw new ArgumentException("Workshop ratios must be positive.", nameof(problem));
        Problem = problem;
        Hours = problem.HoursPerDay;
        Cap = Math.Max(0, problem.GrooveCap);
        Items = problem.Products
            .Where(p => p.PopularityRatio > 0 && p.Tracks.Count > 0 && p.Product.Hours > 0 && p.Product.Hours <= Hours && p.Product.BaseValue > 0)
            .ToArray();
        Count = Items.Length;
        Length = Items.Select(static p => p.Product.Hours).ToArray();
        MinLength = Count == 0 ? Hours : Length.Min();
        Classes = problem.WorkshopRatios.Distinct().OrderByDescending(static r => r).ToArray();
        WorkshopClass = problem.WorkshopRatios.Select(r => Array.IndexOf(Classes, r)).ToArray();

        Chains = new bool[Count * Count];
        Next = new int[Count][];
        for (var i = 0; i < Count; i++)
        {
            for (var j = 0; j < Count; j++)
                Chains[(i * Count) + j] = Items[i].Product.ChainsInto(Items[j].Product);
            Next[i] = Enumerable.Range(0, Count).Where(j => Chains[(i * Count) + j]).ToArray();
        }

        MaterialIds = Items.SelectMany(static p => p.Product.Materials).Select(static m => m.PouchId).Distinct().OrderBy(static m => m).ToArray();
        Materials = Items
            .Select(p => p.Product.Materials.Where(static m => m.Amount > 0)
                .Select(m => (Array.IndexOf(MaterialIds, m.PouchId), m.Amount)).ToArray())
            .ToArray();
        MaterialCost = Items
            .Select(p => p.Product.Materials.Sum(m => m.Amount * (problem.MaterialValue?.GetValueOrDefault(m.PouchId) ?? 0)))
            .ToArray();
        Stock = MaterialIds
            .Select(m => problem.Stock is { } stock && stock.TryGetValue(m, out var amount) ? Math.Max(0, amount) : int.MaxValue)
            .ToArray();

        _grooveWidth = Cap + 1;
        _priceBase = Classes.Select(ratio =>
        {
            var table = new int[Count * _grooveWidth];
            for (var i = 0; i < Count; i++)
            {
                for (var g = 0; g <= Cap; g++)
                    table[(i * _grooveWidth) + g] = (int)((long)Items[i].Product.BaseValue * ratio * (100 + g) / 10000);
            }

            return table;
        }).ToArray();

        _ratio = new double[problem.Days.Count][];
        for (var d = 0; d < _ratio.Length; d++)
        {
            var table = new double[Count * (MaxCrafted + 1)];
            for (var i = 0; i < Count; i++)
            {
                var weight = Items[i].Tracks.Sum(static t => t.Weight);
                for (var n = 0; n <= MaxCrafted; n++)
                {
                    table[(i * (MaxCrafted + 1)) + n] = Items[i].PopularityRatio
                        * Items[i].Tracks.Sum(t => t.Weight / weight * problem.Rates.SupplyRatio(t.Supply[problem.Days[d]] + n))
                        / 10000.0;
                }
            }

            _ratio[d] = table;
        }

        StartCrafted = Items.Select(static p => Math.Max(0, p.Crafted)).ToArray();
        MaxCrafts = Math.Max(1, Hours / Math.Max(1, MinLength));
        MaxQuantity = 2 * MaxCrafts * Math.Max(1, problem.WorkshopRatios.Count);
    }

    public WorkshopProblem Problem { get; }

    public WorkshopProduct[] Items { get; }

    public int Count { get; }

    public int Hours { get; }

    public int Cap { get; }

    public int MinLength { get; }

    public int MaxCrafts { get; }

    /// <summary>The most products of one kind a day can make.</summary>
    public int MaxQuantity { get; }

    public int[] Length { get; }

    /// <summary>Distinct rank ratios, best first, and the class of each workshop.</summary>
    public int[] Classes { get; }

    public int[] WorkshopClass { get; }

    public bool[] Chains { get; }

    public int[][] Next { get; }

    public int[] MaterialIds { get; }

    public (int Material, int Amount)[][] Materials { get; }

    public double[] MaterialCost { get; }

    public int[] Stock { get; }

    public int[] StartCrafted { get; }

    public int Workshops => WorkshopClass.Length;

    /// <summary>Price of one product; <paramref name="crafted"/> counts this season's exports so far.</summary>
    public double Price(int workshopClass, int dayIndex, int item, int crafted, int groove)
    {
        var b = _priceBase[workshopClass][(item * _grooveWidth) + Math.Min(groove, Cap)];
        var r = _ratio[dayIndex][(item * (MaxCrafted + 1)) + Math.Min(crafted, MaxCrafted)];
        return (int)((b * r) + 1e-7);
    }

    /// <summary>
    /// Runs one day. <paramref name="crafted"/> is the export count per item before the day and is moved
    /// on; returns the cowries and reports every sale when asked.
    /// </summary>
    public double RunDay(int dayIndex, int[][] plan, ref int groove, int[] crafted, Action<Sale>? onSale = null)
    {
        var workshops = plan.Length;
        Span<int> index = stackalloc int[workshops];
        Span<int> end = stackalloc int[workshops];
        for (var w = 0; w < workshops; w++)
            end[w] = plan[w].Length > 0 ? Length[plan[w][0]] : int.MaxValue;
        Span<int> doneItem = stackalloc int[workshops];
        Span<int> doneCount = stackalloc int[workshops];
        double total = 0;
        while (true)
        {
            var hour = int.MaxValue;
            for (var w = 0; w < workshops; w++)
                hour = Math.Min(hour, end[w]);
            if (hour > Hours)
                return total;
            var started = 0;
            var done = 0;
            for (var w = 0; w < workshops; w++)
            {
                if (end[w] != hour)
                    continue;
                var sequence = plan[w];
                var item = sequence[index[w]];
                var amount = index[w] > 0 && Chains[(sequence[index[w] - 1] * Count) + item] ? 2 : 1;
                var price = Price(WorkshopClass[w], dayIndex, item, crafted[item], groove);
                total += price * amount;
                onSale?.Invoke(new Sale(dayIndex, w, item, hour, amount, crafted[item], groove, price));
                doneItem[done] = item;
                doneCount[done++] = amount;
                index[w]++;
                if (index[w] >= sequence.Length)
                {
                    end[w] = int.MaxValue;
                    continue;
                }

                if (Chains[(item * Count) + sequence[index[w]]])
                    started++;
                end[w] = hour + Length[sequence[index[w]]];
            }

            for (var k = 0; k < done; k++)
                crafted[doneItem[k]] += doneCount[k];
            groove = Math.Min(Cap, groove + started);
        }
    }

    public int EfficientCrafts(int[] sequence)
    {
        var count = 0;
        for (var i = 1; i < sequence.Length; i++)
        {
            if (Chains[(sequence[i - 1] * Count) + sequence[i]])
                count++;
        }

        return count;
    }

    public void AddQuantities(int[] sequence, int[] quantity, int sign = 1)
    {
        for (var i = 0; i < sequence.Length; i++)
            quantity[sequence[i]] += sign * (i > 0 && Chains[(sequence[i - 1] * Count) + sequence[i]] ? 2 : 1);
    }

    public double Cost(int[][] plan)
    {
        double cost = 0;
        foreach (var sequence in plan)
        {
            foreach (var item in sequence)
                cost += MaterialCost[item];
        }

        return cost;
    }

    public void AddUse(int[][] plan, int[] use)
    {
        foreach (var sequence in plan)
        {
            foreach (var item in sequence)
            {
                foreach (var (material, amount) in Materials[item])
                    use[material] += amount;
            }
        }
    }

    public bool WithinStock(int[][][] days)
    {
        var use = new int[MaterialIds.Length];
        foreach (var day in days)
            AddUse(day, use);
        for (var m = 0; m < use.Length; m++)
        {
            if (use[m] > Stock[m])
                return false;
        }

        return true;
    }

    public double FavorValue(int[] quantity)
    {
        double value = 0;
        for (var i = 0; i < Count; i++)
        {
            if (Items[i].Favor is { } favor)
                value += Math.Min(quantity[i], Math.Max(0, favor.Remaining)) * favor.ValuePerProduct;
        }

        return value;
    }

    /// <summary>Net worth of a season (cowries - materials + favors).</summary>
    public double Net(int[][][] days)
    {
        var crafted = (int[])StartCrafted.Clone();
        var groove = Math.Min(Problem.Groove, Cap);
        double total = 0;
        for (var d = 0; d < days.Length; d++)
        {
            total += RunDay(d, days[d], ref groove, crafted);
            total -= Cost(days[d]);
        }

        for (var i = 0; i < Count; i++)
            crafted[i] -= StartCrafted[i];
        return total + FavorValue(crafted);
    }

    public WorkshopPlan Describe(int[][][] days)
    {
        var crafted = (int[])StartCrafted.Clone();
        var groove = Math.Min(Problem.Groove, Cap);
        var plans = new List<WorkshopDayPlan>();
        for (var d = 0; d < days.Length; d++)
        {
            var before = groove;
            var cowries = RunDay(d, days[d], ref groove, crafted);
            plans.Add(new WorkshopDayPlan(
                Problem.Days[d],
                days[d].Select(s => (IReadOnlyList<int>)s.Select(i => Items[i].Product.Id).ToArray()).ToArray(),
                before,
                groove,
                cowries,
                Cost(days[d])));
        }

        var use = new int[MaterialIds.Length];
        foreach (var day in days)
            AddUse(day, use);
        var produced = new int[Count];
        for (var i = 0; i < Count; i++)
            produced[i] = crafted[i] - StartCrafted[i];
        return new WorkshopPlan(
            plans,
            plans.Sum(static p => p.Cowries),
            plans.Sum(static p => p.MaterialCost),
            FavorValue(produced),
            MaterialIds.Select((id, m) => (id, use[m])).Where(static p => p.Item2 > 0).ToDictionary(static p => p.id, static p => p.Item2),
            Enumerable.Range(0, Count).Where(i => produced[i] > 0).ToDictionary(i => Items[i].Product.Id, i => produced[i]));
    }

    /// <summary>One finished craft.</summary>
    public readonly record struct Sale(int DayIndex, int Workshop, int Item, int Hour, int Amount, int CraftedBefore, int Groove, double Price);
}

/// <summary>Public price check of a given schedule (product ids), for reports and tests.</summary>
public static class WorkshopSimulator
{
    /// <param name="days">Per planned day, per workshop, the product ids in order.</param>
    public static WorkshopPlan Run(WorkshopProblem problem, IReadOnlyList<IReadOnlyList<IReadOnlyList<int>>> days)
    {
        ArgumentNullException.ThrowIfNull(days);
        var model = new WorkshopModel(problem);
        if (days.Count != problem.Days.Count)
            throw new ArgumentException("One plan per working day is needed.", nameof(days));
        var index = model.Items.Select((p, i) => (p.Product.Id, i)).ToDictionary(static p => p.Id, static p => p.i);
        var plan = days.Select(day =>
        {
            if (day.Count != model.Workshops)
                throw new ArgumentException("One sequence per workshop is needed.", nameof(days));
            return day.Select(s => s.Select(id => index[id]).ToArray()).ToArray();
        }).ToArray();
        if (plan.SelectMany(static d => d).Any(s => s.Sum(i => model.Length[i]) > model.Hours))
            throw new ArgumentException("A workshop is planned past the end of the day.", nameof(days));
        return model.Describe(plan);
    }
}
