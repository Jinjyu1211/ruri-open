using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Ruri.Core.Island;

/// <summary>
/// Plans the workshops. One day is searched with branch and bound (<see cref="WorkshopDaySearch"/>); a week
/// is improved day by day, where each day knows exactly what its exports cost the later days and what its
/// groove brings them, then pairs of days are taken out and planned again. Every accepted change is
/// checked on the whole week, so the reported worth is always the simulated one.
/// </summary>
public static class WorkshopSolver
{
    private const double Epsilon = 1e-6;

    public static WorkshopPlan Solve(WorkshopProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        var model = new WorkshopModel(problem);
        if (model.Workshops == 0 || problem.Days.Count == 0 || model.Count == 0)
            return WorkshopPlan.Empty;
        return new WorkshopSeason(model).Solve();
    }

    /// <summary>
    /// Chooses the rest days as well: <paramref name="days"/> are the days that could be worked and
    /// <paramref name="restDays"/> of them must stay free.
    /// </summary>
    public static (WorkshopPlan Plan, IReadOnlyList<int> RestDays) SolveWithRest(WorkshopProblem problem, int restDays)
    {
        ArgumentNullException.ThrowIfNull(problem);
        restDays = Math.Clamp(restDays, 0, problem.Days.Count);
        if (restDays == 0)
            return (Solve(problem), []);
        var ranked = WorkshopParallel.Map(Subsets(problem.Days, restDays).ToArray(), rest =>
            {
                var model = new WorkshopModel(problem with { Days = problem.Days.Except(rest).ToArray() });
                return (RestDays: rest, Worth: model.Workshops == 0 || model.Count == 0 || model.Problem.Days.Count == 0 ? 0 : new WorkshopSeason(model).Sketch());
            })
            .OrderByDescending(static t => t.Worth)
            .Take(2)
            .ToArray();
        (WorkshopPlan Plan, IReadOnlyList<int> RestDays) best = (WorkshopPlan.Empty, ranked[0].RestDays);
        foreach (var (plan, rest) in WorkshopParallel.Map(ranked, r => (Solve(problem with { Days = problem.Days.Except(r.RestDays).ToArray() }), r.RestDays)))
        {
            if (plan.Net > best.Plan.Net + Epsilon)
                best = (plan, rest);
        }

        return best;
    }

    private static IEnumerable<IReadOnlyList<int>> Subsets(IReadOnlyList<int> items, int count)
    {
        if (count == 0)
        {
            yield return [];
            yield break;
        }

        for (var i = 0; i + count <= items.Count; i++)
        {
            foreach (var rest in Subsets(items.Skip(i + 1).ToArray(), count - 1))
                yield return [items[i], .. rest];
        }
    }
}

/// <summary>Independent searches side by side. Results come back in input order, so the plan does not depend on timing.</summary>
internal static class WorkshopParallel
{
    private static readonly ParallelOptions Options = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 3, 1, 8) };

    public static TResult[] Map<T, TResult>(IReadOnlyList<T> items, Func<T, TResult> work)
    {
        var results = new TResult[items.Count];
        Parallel.For(0, items.Count, Options, i => results[i] = work(items[i]));
        return results;
    }
}

/// <summary>The week search behind <see cref="WorkshopSolver"/>.</summary>
internal sealed class WorkshopSeason
{
    private const double Epsilon = 1e-6;
    private const int MaxPasses = 6;

    private readonly WorkshopModel _model;
    private readonly WorkshopDaySearch _search;
    private readonly int _days;

    public WorkshopSeason(WorkshopModel model)
    {
        _model = model;
        _search = new WorkshopDaySearch(model);
        _days = model.Problem.Days.Count;
    }

    private bool Scarce => _model.Stock.Any(static s => s != int.MaxValue);

    public WorkshopPlan Solve()
    {
        var best = Empty();
        var worth = double.NegativeInfinity;
        var built = WorkshopParallel.Map(Orders().ToArray(), order => (Plan: Build(order, out var v), Value: v));
        foreach (var (plan, value) in WorkshopParallel.Map(built.OrderByDescending(static b => b.Value).Take(2).ToArray(), b =>
        {
            var current = b.Value;
            Descend(b.Plan, ref current, starts: 1, keep: 4);
            return (b.Plan, current);
        }))
        {
            if (value > worth + Epsilon)
                (best, worth) = (plan, value);
        }

        if (_days > 1)
            PairRepair(ref best, ref worth);
        // The last word is a wider search of every day.
        Finish(best, ref worth);
        return _model.Describe(best);
    }

    /// <summary>A quick worth estimate of the week (one chronological pass).</summary>
    public double Sketch()
    {
        var plan = Empty();
        var perDay = 0.0;
        for (var d = 0; d < _days; d++)
        {
            var context = Context(plan, d, futureDays: _days - d - 1, perDay: perDay);
            var all = Enumerable.Range(0, _model.Workshops).ToArray();
            var sequence = _search.Respond(context, all, plan[d], 1).FirstOrDefault();
            if (sequence is null)
                continue;
            plan[d] = all.Select(_ => sequence).ToArray();
            var crafted = (int[])context.Crafted.Clone();
            var groove = context.Groove;
            perDay = Math.Max(perDay, _model.RunDay(d, plan[d], ref groove, crafted));
        }

        return _model.Net(plan);
    }

    private int[][][] Empty()
        => Enumerable.Range(0, _days)
            .Select(_ => Enumerable.Range(0, _model.Workshops).Select(static _ => Array.Empty<int>()).ToArray())
            .ToArray();

    private IEnumerable<int[]> Orders()
    {
        var forward = Enumerable.Range(0, _days).ToArray();
        yield return forward;
        if (_days < 2)
            yield break;
        yield return forward.Reverse().ToArray();
        // The day that is worth most alone first.
        var alone = forward.Select(d =>
        {
            var empty = Empty();
            var context = Context(empty, d, futureDays: 0, perDay: 0);
            var all = Enumerable.Range(0, _model.Workshops).ToArray();
            var sequence = _search.Respond(context, all, empty[d], 1).FirstOrDefault();
            return sequence is null ? 0 : _search.Evaluate(context, all.Select(_ => sequence).ToArray()) ?? 0;
        }).ToArray();
        yield return forward.OrderByDescending(d => alone[d]).ToArray();
    }

    private int[][][] Build(int[] order, out double worth)
    {
        var plan = Empty();
        var perDay = 0.0;
        for (var k = 0; k < order.Length; k++)
        {
            var d = order[k];
            var later = order.Skip(k + 1).Count(o => o > d);
            var context = Context(plan, d, later, perDay);
            (plan[d], _) = _search.Solve(context, starts: 1, keep: 4);
            var crafted = (int[])context.Crafted.Clone();
            var groove = context.Groove;
            perDay = Math.Max(perDay, _model.RunDay(d, plan[d], ref groove, crafted));
        }

        worth = _model.Net(plan);
        return plan;
    }

    /// <summary>Plans each day again against the others until nothing gets better. Changes the plan in place.</summary>
    private void Descend(int[][][] plan, ref double worth, int starts, int keep)
    {
        // Done once every day in a row had nothing to gain.
        var quiet = 0;
        for (var step = 0; step < MaxPasses * _days && quiet < _days; step++)
            quiet = Replan(plan, step % _days, ref worth, starts, keep) ? 0 : quiet + 1;
    }

    private bool Replan(int[][][] plan, int d, ref double worth, int starts, int keep)
    {
        var context = Context(plan, d, futureDays: 0, perDay: 0);
        var old = plan[d];
        var (next, _) = _search.Solve(context, starts, keep, [old]);
        plan[d] = next;
        var value = _model.Net(plan);
        if (value > worth + Epsilon && (!Scarce || _model.WithinStock(plan)))
        {
            worth = value;
            return true;
        }

        plan[d] = old;
        return false;
    }

    /// <summary>A wide search of every day against the others, all days at once. Changes the plan in place.</summary>
    private void Finish(int[][][] plan, ref double worth)
    {
        for (var round = 0; round < MaxPasses; round++)
        {
            var current = plan;
            var days = WorkshopParallel.Map(Enumerable.Range(0, _days).ToArray(), d =>
            {
                var (next, _) = _search.Solve(Context(current, d, futureDays: 0, perDay: 0), starts: 3, keep: 24, [current[d]], deep: true);
                var changed = (int[][][])current.Clone();
                changed[d] = next;
                return (Day: d, Next: next, Worth: _model.Net(changed));
            });
            var improved = false;
            // The best day first; another one only when it still helps after that.
            foreach (var (d, next, value) in days.OrderByDescending(static t => t.Worth))
            {
                if (value <= worth + Epsilon && !improved)
                    break;
                var old = plan[d];
                plan[d] = next;
                var now = _model.Net(plan);
                if (now > worth + Epsilon && (!Scarce || _model.WithinStock(plan)))
                {
                    worth = now;
                    improved = true;
                }
                else
                {
                    plan[d] = old;
                }
            }

            if (!improved)
                return;
        }
    }

    private void PairRepair(ref int[][][] best, ref double worth)
    {
        var pairs = new List<(int First, int Second)>();
        for (var a = 0; a < _days; a++)
        {
            for (var b = 0; b < _days; b++)
            {
                if (a != b)
                    pairs.Add((a, b));
            }
        }

        for (var round = 0; round < 3; round++)
        {
            var current = best;
            var bar = worth;
            var tried = WorkshopParallel.Map(pairs, pair =>
            {
                var (first, second) = pair;
                var plan = current.Select(static day => (int[][])day.Clone()).ToArray();
                plan[first] = Empty()[0];
                plan[second] = Empty()[0];
                (plan[first], _) = _search.Solve(Context(plan, first, 0, 0), starts: 0, keep: 2);
                (plan[second], _) = _search.Solve(Context(plan, second, 0, 0), starts: 0, keep: 2);
                var value = _model.Net(plan);
                // Only worth finishing when it comes close.
                if (value < bar * 0.985)
                    return (Plan: plan, Worth: double.NegativeInfinity);
                Descend(plan, ref value, starts: 1, keep: 2);
                return (Plan: plan, Worth: Scarce && !_model.WithinStock(plan) ? double.NegativeInfinity : value);
            });
            var top = tried.MaxBy(static t => t.Worth);
            if (top.Worth <= worth + Epsilon)
                return;
            (best, worth) = (top.Plan, top.Worth);
        }
    }

    /// <summary>Everything day <paramref name="d"/> needs to know about the rest of the plan.</summary>
    /// <param name="futureDays">Later days that have no plan yet, for an estimate of what groove brings.</param>
    private WorkshopDayContext Context(int[][][] plan, int d, int futureDays, double perDay)
    {
        var n = _model.Count;
        var quantity = _model.MaxQuantity;
        var crafted = (int[])_model.StartCrafted.Clone();
        var groove = Math.Min(_model.Problem.Groove, _model.Cap);
        for (var k = 0; k < d; k++)
            _model.RunDay(k, plan[k], ref groove, crafted);

        // Every later sale: what it loses for each extra product made today.
        var sales = new List<WorkshopModel.Sale>();
        var running = (int[])crafted.Clone();
        var later = groove;
        for (var k = d + 1; k < _days; k++)
            _model.RunDay(k, plan[k], ref later, running, sales.Add);

        var made = new int[n];
        for (var k = 0; k < _days; k++)
        {
            if (k == d)
                continue;
            foreach (var sequence in plan[k])
                _model.AddQuantities(sequence, made);
        }

        var zero = new double[quantity + 1];
        var tails = new double[n][];
        for (var i = 0; i < n; i++)
        {
            var favor = _model.Items[i].Favor;
            tails[i] = favor is null ? zero : new double[quantity + 1];
            if (favor is null)
                continue;
            var left = Math.Max(0, favor.Remaining - made[i]);
            for (var q = 0; q <= quantity; q++)
                tails[i][q] = Math.Min(q, left) * favor.ValuePerProduct;
        }

        foreach (var sale in sales)
        {
            if (ReferenceEquals(tails[sale.Item], zero))
                tails[sale.Item] = new double[quantity + 1];
            var tail = tails[sale.Item];
            var c = _model.WorkshopClass[sale.Workshop];
            for (var q = 1; q <= quantity; q++)
                tail[q] += sale.Amount * (_model.Price(c, sale.DayIndex, sale.Item, sale.CraftedBefore + q, sale.Groove) - sale.Price);
        }

        var efficient = _model.MaxCrafts * _model.Workshops;
        var gain = new double[efficient + 1];
        if (d + 1 < _days)
        {
            var baseline = 0.0;
            for (var e = 0; e <= efficient; e++)
            {
                var start = Math.Min(_model.Cap, groove + e);
                var g = start;
                var count = (int[])crafted.Clone();
                var total = 0.0;
                for (var k = d + 1; k < _days; k++)
                    total += _model.RunDay(k, plan[k], ref g, count);
                if (futureDays > 0)
                    total += futureDays * perDay * (start - groove) / (100.0 + groove);
                if (e == 0)
                    baseline = total;
                gain[e] = total - baseline;
            }
        }

        var stock = (int[])_model.Stock.Clone();
        var use = new int[stock.Length];
        for (var k = 0; k < _days; k++)
        {
            if (k != d)
                _model.AddUse(plan[k], use);
        }

        for (var m = 0; m < stock.Length; m++)
        {
            if (stock[m] != int.MaxValue)
                stock[m] = Math.Max(0, stock[m] - use[m]);
        }

        return new WorkshopDayContext(d, groove, crafted, tails, gain, stock);
    }
}
