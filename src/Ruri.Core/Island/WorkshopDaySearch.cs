using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Island;

/// <summary>What a day's choices are worth outside the day.</summary>
/// <param name="ItemTail">Per item, per quantity made today: worth gained (favors) or lost (later days' prices). Entry 0 is 0.</param>
/// <param name="GrooveTail">Per efficient craft started today: worth gained on later days. Entry 0 is 0, never falls.</param>
/// <param name="StockLeft">Materials left for this day, in <see cref="WorkshopModel.MaterialIds"/> order.</param>
internal sealed record WorkshopDayContext(
    int DayIndex,
    int Groove,
    int[] Crafted,
    double[][] ItemTail,
    double[] GrooveTail,
    int[] StockLeft);

/// <summary>
/// Branch and bound over one craft sequence that a group of workshops runs together while the other
/// workshops keep theirs. The bound is a chain table over (hour, last product) that ignores repeats and
/// gives every craft the most groove it could have, so nothing better than the kept list is cut. The
/// one part that is not exact is what the group does to the other workshops' prices (groove is added as a
/// rate, supply not at all); callers check every answer with <see cref="Evaluate"/>.
/// </summary>
internal sealed class WorkshopDaySearch
{
    private const long NodeLimit = 4_000_000;
    private const double Epsilon = 1e-6;

    private readonly WorkshopModel _model;
    private readonly int _n;
    private readonly int _hours;

    public WorkshopDaySearch(WorkshopModel model)
    {
        _model = model;
        _n = model.Count;
        _hours = model.Hours;
    }

    /// <summary>True when every search so far looked at everything the bound allows.</summary>
    public bool Complete { get; private set; } = true;

    /// <summary>Worth of a whole day in its context, null when it needs more material than is left.</summary>
    public double? Evaluate(WorkshopDayContext context, int[][] plan)
    {
        var use = new int[_model.MaterialIds.Length];
        _model.AddUse(plan, use);
        for (var m = 0; m < use.Length; m++)
        {
            if (use[m] > context.StockLeft[m])
                return null;
        }

        var crafted = (int[])context.Crafted.Clone();
        var groove = context.Groove;
        var total = _model.RunDay(context.DayIndex, plan, ref groove, crafted) - _model.Cost(plan);
        var efficient = 0;
        foreach (var sequence in plan)
            efficient += _model.EfficientCrafts(sequence);
        total += context.GrooveTail[Math.Min(efficient, context.GrooveTail.Length - 1)];
        for (var i = 0; i < _n; i++)
        {
            var made = crafted[i] - context.Crafted[i];
            if (made > 0)
                total += context.ItemTail[i][Math.Min(made, context.ItemTail[i].Length - 1)];
        }

        return total;
    }

    /// <summary>The best sequences for <paramref name="group"/> (workshop indexes) beside the fixed others, best first.</summary>
    /// <param name="fixedPlan">Sequences of all workshops; the group's entries are ignored.</param>
    /// <param name="atLeast">Only sequences that come within <paramref name="slack"/> of this one, when given.</param>
    public List<int[]> Respond(WorkshopDayContext context, int[] group, int[][] fixedPlan, int keep, int[]? atLeast = null, double slack = 0.01)
    {
        var run = new Run(this, context, group, fixedPlan, keep);
        if (atLeast is { Length: > 0 })
            run.RaiseFloor(atLeast, slack);
        run.Search();
        if (!run.Complete)
            Complete = false;
        return run.Results();
    }

    /// <summary>Best found plan for a whole day.</summary>
    /// <param name="starts">How many of the best all-equal plans to improve by splitting the workshops.</param>
    /// <param name="deep">Also start from uneven splits and change two workshops at once.</param>
    public (int[][] Plan, double Worth) Solve(
        WorkshopDayContext context, int starts, int keep, IReadOnlyList<int[][]>? seeds = null, bool deep = false)
    {
        var workshops = _model.Workshops;
        var best = Enumerable.Range(0, workshops).Select(static _ => Array.Empty<int>()).ToArray();
        var worth = Evaluate(context, best) ?? double.NegativeInfinity;
        if (workshops == 0 || _n == 0)
            return (best, worth);
        var all = Enumerable.Range(0, workshops).ToArray();
        var tried = new List<(int[][] Plan, double Worth)>();
        // A seed whose workshops all do the same sets the bar for the search.
        var bar = seeds?.Select(static s => s[0]).FirstOrDefault();
        foreach (var sequence in Respond(context, all, best, keep, bar, deep ? 0.03 : 0.015))
        {
            var plan = all.Select(_ => sequence).ToArray();
            if (Evaluate(context, plan) is { } value)
                tried.Add((plan, value));
        }

        if (deep)
        {
            // One group as if it were alone, the rest answers: the best split is often not near the best equal plan.
            for (var size = 1; size < workshops; size++)
            {
                var rest = all[size..];
                foreach (var first in Respond(context, all[..size], best, 6))
                {
                    var plan = all.Select(w => w < size ? first : Array.Empty<int>()).ToArray();
                    foreach (var second in Respond(context, rest, plan, 2))
                    {
                        var both = all.Select(w => w < size ? first : second).ToArray();
                        if (Evaluate(context, both) is { } value)
                            tried.Add((both, value));
                    }
                }
            }
        }

        // Scarce materials may not allow every workshop the same plan: fill them one by one too.
        if ((deep || _model.Stock.Any(static s => s != int.MaxValue)) && workshops > 1)
        {
            var greedy = (int[][])best.Clone();
            for (var w = 0; w < workshops; w++)
            {
                var pick = Respond(context, [w], greedy, 1).FirstOrDefault();
                if (pick is not null)
                    greedy[w] = pick;
            }

            if (Evaluate(context, greedy) is { } value)
                tried.Insert(0, (greedy, value));
        }

        foreach (var seed in seeds ?? [])
        {
            if (Evaluate(context, seed) is { } value)
                tried.Insert(0, (seed, value));
        }

        foreach (var (plan, value) in tried)
        {
            if (value > worth + Epsilon)
                (best, worth) = (plan, value);
        }

        foreach (var (plan, value) in tried.OrderByDescending(static t => t.Worth).Take(starts))
        {
            var (improved, better) = Improve(context, plan, value, deep);
            if (better > worth + Epsilon)
                (best, worth) = (improved, better);
        }

        return (best, worth);
    }

    private (int[][] Plan, double Worth) Improve(WorkshopDayContext context, int[][] plan, double worth, bool deep)
    {
        var workshops = _model.Workshops;
        var groups = new List<int[]>();
        for (var size = 1; size < workshops; size++)
            groups.Add(Enumerable.Range(workshops - size, size).ToArray());
        for (var w = 0; w < workshops - 1; w++)
            groups.Add([w]);

        bool Step(int[] group)
        {
            var changed = false;
            foreach (var sequence in Respond(context, group, plan, 4, plan[group[0]], deep ? 0.01 : 0.005))
            {
                var next = (int[][])plan.Clone();
                foreach (var w in group)
                    next[w] = sequence;
                if (Evaluate(context, next) is { } value && value > worth + Epsilon)
                {
                    (plan, worth) = (next, value);
                    changed = true;
                }
            }

            return changed;
        }

        for (var round = 0; round < 6; round++)
        {
            var changed = false;
            foreach (var group in groups)
            {
                if (!Step(group))
                    continue;
                changed = true;
                // The rest answers the split at once.
                Step(Enumerable.Range(0, workshops).Except(group).ToArray());
            }

            if (!changed && deep)
                changed = Pairs();
            if (!changed)
                break;
        }

        return (plan, worth);

        bool Pairs()
        {
            for (var a = 0; a < workshops; a++)
            {
                for (var b = 0; b < workshops; b++)
                {
                    // Workshops that do the same are the same pair.
                    if (a == b || Enumerable.Range(0, a).Any(w => w != b && plan[w].AsSpan().SequenceEqual(plan[a]) && _model.WorkshopClass[w] == _model.WorkshopClass[a]))
                        continue;
                    var open = (int[][])plan.Clone();
                    open[a] = [];
                    open[b] = [];
                    foreach (var first in Respond(context, [a], open, 6))
                    {
                        open[a] = first;
                        foreach (var second in Respond(context, [b], open, 1))
                        {
                            var next = (int[][])open.Clone();
                            next[b] = second;
                            if (Evaluate(context, next) is { } value && value > worth + Epsilon)
                            {
                                (plan, worth) = (next, value);
                                return true;
                            }
                        }
                    }
                }
            }

            return false;
        }
    }

    private sealed class Run
    {
        private readonly WorkshopDaySearch _owner;
        private readonly WorkshopModel _model;
        private readonly WorkshopDayContext _context;
        private readonly int _n;
        private readonly int _hours;
        private readonly int _size;
        private readonly int _keep;
        private readonly int[] _classCount;
        private readonly int[] _othersMade;          // per item, whole day
        private readonly int[] _othersAdd;           // per item and hour: made strictly before
        private readonly int[] _othersEfficient;     // per hour: efficient starts strictly before
        private readonly double[] _othersGain;       // per start hour: worth of one more groove to the others
        private readonly int _othersEfficientTotal;
        private readonly double[] _one;              // relaxed worth per (start hour, item), not efficient
        private readonly double[] _two;              // the same, efficient
        private readonly double[] _future;           // relaxed best per (hour, last item)
        private readonly int[][] _loose;             // per hour: items by relaxed total, not efficient
        private readonly int[][] _chained;           // per (hour, last): efficient items by relaxed total
        private readonly int[] _own;
        private readonly int[] _use;
        private readonly int[] _path;
        private readonly bool _scarce;
        private readonly int[] _everything;
        private readonly double[] _sortKeys;
        private readonly int[] _sortItems;
        private readonly List<(double Worth, int[] Sequence)> _best = new();
        private double _floor;
        private long _nodes;

        public Run(WorkshopDaySearch owner, WorkshopDayContext context, int[] group, int[][] fixedPlan, int keep)
        {
            _owner = owner;
            _model = owner._model;
            _context = context;
            _n = owner._n;
            _scarce = context.StockLeft.Any(static s => s != int.MaxValue);
            _hours = owner._hours;
            _size = group.Length;
            _keep = Math.Max(1, keep);
            _classCount = new int[_model.Classes.Length];
            foreach (var w in group)
                _classCount[_model.WorkshopClass[w]]++;

            var others = Enumerable.Range(0, _model.Workshops).Except(group).ToArray();
            _othersMade = new int[_n];
            _othersAdd = new int[_n * (_hours + 1)];
            _othersEfficient = new int[_hours + 1];
            _othersGain = new double[_hours + 1];
            _use = new int[_model.MaterialIds.Length];
            foreach (var w in others)
            {
                var hour = 0;
                var sequence = fixedPlan[w];
                for (var k = 0; k < sequence.Length; k++)
                {
                    var item = sequence[k];
                    var efficient = k > 0 && _model.Chains[(sequence[k - 1] * _n) + item];
                    if (efficient)
                    {
                        _othersEfficientTotal++;
                        for (var h = hour + 1; h <= _hours; h++)
                            _othersEfficient[h]++;
                    }

                    hour += _model.Length[item];
                    var amount = efficient ? 2 : 1;
                    _othersMade[item] += amount;
                    for (var h = hour + 1; h <= _hours; h++)
                        _othersAdd[(item * (_hours + 1)) + h] += amount;
                    foreach (var (material, count) in _model.Materials[item])
                        _use[material] += count;
                }
            }

            if (others.Length > 0)
            {
                foreach (var w in others)
                {
                    var hour = 0;
                    var sequence = fixedPlan[w];
                    for (var k = 0; k < sequence.Length; k++)
                    {
                        var item = sequence[k];
                        hour += _model.Length[item];
                        var groove = _context.Groove + _othersEfficient[hour];
                        if (groove >= _model.Cap)
                            continue;
                        var amount = k > 0 && _model.Chains[(sequence[k - 1] * _n) + item] ? 2 : 1;
                        var price = _model.Price(_model.WorkshopClass[w], _context.DayIndex, item,
                            _context.Crafted[item] + _othersAdd[(item * (_hours + 1)) + hour], groove);
                        for (var start = 0; start < hour; start++)
                            _othersGain[start] += price * amount / (100.0 + groove);
                    }
                }
            }

            _one = new double[(_hours + 1) * _n];
            _two = new double[(_hours + 1) * _n];
            _future = new double[(_hours + 1) * (_n + 1)];
            _loose = new int[_hours + 1][];
            _chained = new int[(_hours + 1) * (_n + 1)][];
            _everything = Enumerable.Range(0, _n).ToArray();
            _sortKeys = new double[_n];
            _sortItems = new int[_n];
            _own = new int[_n];
            _path = new int[_model.MaxCrafts + 1];
            Relax();
        }

        public bool Complete { get; private set; } = true;

        public List<int[]> Results() => _best.Select(static b => b.Sequence).ToList();

        public void Search()
        {
            if (_n > 0)
                Visit(0, 0, _n, 0, 0);
        }

        private double Worth(int item, int amount, int crafted, int groove)
        {
            if (_classCount.Length == 1)
                return (_size * _model.Price(0, _context.DayIndex, item, crafted, groove) * amount) - (_size * _model.MaterialCost[item]);
            double worth = 0;
            for (var c = 0; c < _classCount.Length; c++)
            {
                if (_classCount[c] > 0)
                    worth += _classCount[c] * _model.Price(c, _context.DayIndex, item, crafted, groove);
            }

            return (worth * amount) - (_size * _model.MaterialCost[item]);
        }

        private void Relax()
        {
            var tail = _context.GrooveTail;
            double maxGrooveStep = 0;
            for (var e = 0; e + _size < tail.Length; e++)
                maxGrooveStep = Math.Max(maxGrooveStep, tail[e + _size] - tail[e]);

            var most = new double[_n * 2];
            for (var i = 0; i < _n; i++)
            {
                for (var amount = 1; amount <= 2; amount++)
                {
                    var add = amount * _size;
                    var best = double.NegativeInfinity;
                    for (var q = _othersMade[i]; q + add < _context.ItemTail[i].Length; q += _size)
                        best = Math.Max(best, _context.ItemTail[i][q + add] - _context.ItemTail[i][q]);
                    most[(i * 2) + amount - 1] = double.IsNegativeInfinity(best) ? 0 : best;
                }
            }

            for (var start = 0; start <= _hours; start++)
            {
                for (var i = 0; i < _n; i++)
                {
                    var end = start + _model.Length[i];
                    if (end > _hours)
                    {
                        _one[(start * _n) + i] = _two[(start * _n) + i] = double.NegativeInfinity;
                        continue;
                    }

                    var crafts = Math.Max(0, (start / _model.MinLength));
                    var groove = Math.Min(_model.Cap, _context.Groove + _othersEfficient[end] + (_size * crafts));
                    var crafted = _context.Crafted[i] + _othersAdd[(i * (_hours + 1)) + end];
                    _one[(start * _n) + i] = Worth(i, 1, crafted, groove) + most[i * 2];
                    _two[(start * _n) + i] = Worth(i, 2, crafted, groove) + most[(i * 2) + 1]
                        + maxGrooveStep + (_size * _othersGain[start]);
                }
            }

            // Too many quantity steps or a falling tail never make the bound too low: both use the largest step.
            for (var hour = _hours; hour >= 0; hour--)
            {
                double looseBest = 0;
                for (var i = 0; i < _n; i++)
                {
                    var worth = _one[(hour * _n) + i];
                    if (!double.IsNegativeInfinity(worth))
                        looseBest = Math.Max(looseBest, worth + _future[((hour + _model.Length[i]) * (_n + 1)) + i]);
                }

                _future[(hour * (_n + 1)) + _n] = looseBest;
                for (var last = 0; last < _n; last++)
                {
                    var best = looseBest;
                    foreach (var i in _model.Next[last])
                    {
                        var worth = _two[(hour * _n) + i];
                        if (!double.IsNegativeInfinity(worth))
                            best = Math.Max(best, worth + _future[((hour + _model.Length[i]) * (_n + 1)) + i]);
                    }

                    _future[(hour * (_n + 1)) + last] = best;
                }
            }
        }

        private double LooseTotal(int hour, int item)
            => _one[(hour * _n) + item] + _future[((hour + _model.Length[item]) * (_n + 1)) + item];

        private double ChainedTotal(int hour, int item)
            => _two[(hour * _n) + item] + _future[((hour + _model.Length[item]) * (_n + 1)) + item];

        private int[] Loose(int hour) => _loose[hour] ??= Sorted(_everything, hour, hour * _n, _one);

        private int[] Chained(int hour, int last)
            => _chained[(hour * (_n + 1)) + last] ??= Sorted(_model.Next[last], hour, hour * _n, _two);

        // Items that still fit, best relaxed total first.
        private int[] Sorted(int[] items, int hour, int offset, double[] worth)
        {
            var count = 0;
            foreach (var item in items)
            {
                var value = worth[offset + item];
                if (double.IsNegativeInfinity(value))
                    continue;
                _sortKeys[count] = -(value + _future[((hour + _model.Length[item]) * (_n + 1)) + item]);
                _sortItems[count++] = item;
            }

            Array.Sort(_sortKeys, _sortItems, 0, count);
            return _sortItems[..count];
        }

        private double Floor => _best.Count < _keep ? _floor : _best[^1].Worth;

        /// <summary>Cuts everything clearly worse than a known sequence.</summary>
        public void RaiseFloor(int[] sequence, double slack)
        {
            double worth = 0;
            var hour = 0;
            var efficient = 0;
            var taken = 0;
            for (; taken < sequence.Length; taken++)
            {
                var item = sequence[taken];
                var chained = taken > 0 && _model.Chains[(sequence[taken - 1] * _n) + item];
                if (hour + _model.Length[item] > _hours || !Gain(hour, item, efficient, chained, out var gain))
                    break;
                worth += gain;
                efficient += chained ? 1 : 0;
                _own[item] += (chained ? 2 : 1) * _size;
                Use(item, 1);
                hour += _model.Length[item];
            }

            var complete = taken == sequence.Length;
            while (--taken >= 0)
            {
                var item = sequence[taken];
                _own[item] -= (taken > 0 && _model.Chains[(sequence[taken - 1] * _n) + item] ? 2 : 1) * _size;
                Use(item, -1);
            }

            if (complete && worth > 0)
                _floor = worth * (1 - slack);
        }

        private void Visit(int hour, int depth, int last, int efficient, double worth)
        {
            if (depth > 0 && worth > Floor + Epsilon)
                Keep(worth, depth);
            if (hour + _model.MinLength > _hours || depth >= _model.MaxCrafts)
                return;
            if (++_nodes > NodeLimit)
            {
                Complete = false;
                return;
            }

            if (last < _n)
            {
                foreach (var item in Chained(hour, last))
                {
                    if (worth + ChainedTotal(hour, item) <= Floor + Epsilon)
                        break;
                    Take(hour, depth, item, efficient, worth, chained: true);
                }
            }

            foreach (var item in Loose(hour))
            {
                if (worth + LooseTotal(hour, item) <= Floor + Epsilon)
                    break;
                if (last < _n && _model.Chains[(last * _n) + item])
                    continue;
                Take(hour, depth, item, efficient, worth, chained: false);
            }
        }

        private void Take(int hour, int depth, int item, int efficient, double worth, bool chained)
        {
            if (!Gain(hour, item, efficient, chained, out var gain))
                return;
            var end = hour + _model.Length[item];
            // The last craft needs no visit, and a craft that sold low may already be beaten.
            if (end + _model.MinLength > _hours)
            {
                if (worth + gain > Floor + Epsilon)
                {
                    _path[depth] = item;
                    Keep(worth + gain, depth + 1);
                }

                return;
            }

            if (worth + gain + _future[(end * (_n + 1)) + item] <= Floor + Epsilon)
                return;
            var made = (chained ? 2 : 1) * _size;
            Use(item, 1);
            _own[item] += made;
            _path[depth] = item;
            Visit(end, depth + 1, item, chained ? efficient + 1 : efficient, worth + gain);
            _own[item] -= made;
            Use(item, -1);
        }

        private void Use(int item, int sign)
        {
            foreach (var (material, amount) in _model.Materials[item])
                _use[material] += sign * _size * amount;
        }

        /// <summary>What the group gains by starting this craft now; false when the materials are not there.</summary>
        private bool Gain(int hour, int item, int efficient, bool chained, out double gain)
        {
            gain = 0;
            if (_scarce)
            {
                foreach (var (material, amount) in _model.Materials[item])
                {
                    if (_use[material] + (_size * amount) > _context.StockLeft[material])
                        return false;
                }
            }

            var amountPer = chained ? 2 : 1;
            var end = hour + _model.Length[item];
            var nextEfficient = chained ? efficient + 1 : efficient;
            var groove = Math.Min(_model.Cap, _context.Groove + _othersEfficient[end] + (_size * nextEfficient));
            var crafted = _context.Crafted[item] + _othersAdd[(item * (_hours + 1)) + end] + _own[item];
            gain = Worth(item, amountPer, crafted, groove);
            var tail = _context.ItemTail[item];
            var q = _othersMade[item] + _own[item];
            gain += tail[Math.Min(q + (amountPer * _size), tail.Length - 1)] - tail[Math.Min(q, tail.Length - 1)];
            if (chained)
            {
                var g = _context.GrooveTail;
                var before = _othersEfficientTotal + (_size * efficient);
                gain += g[Math.Min(before + _size, g.Length - 1)] - g[Math.Min(before, g.Length - 1)];
                gain += _size * _othersGain[hour];
            }

            return true;
        }

        private void Keep(double worth, int depth)
        {
            var at = _best.Count;
            while (at > 0 && _best[at - 1].Worth < worth)
                at--;
            _best.Insert(at, (worth, _path[..depth]));
            if (_best.Count > _keep)
                _best.RemoveAt(_best.Count - 1);
        }
    }
}
