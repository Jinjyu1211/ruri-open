using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.SolverBench;

/// <summary>
/// Ruri crafting-solver benchmark.
///
///   dotnet run --project tools/Ruri.SolverBench -c Release -- coverage --profiles audit --goals nq,hq0,hqmat --budgets live,preflight
///   dotnet run --project tools/Ruri.SolverBench -c Release -- replay --profiles audit --goals hqmat --groups 60 --episodes 20
///   dotnet run --project tools/Ruri.SolverBench -c Release -- catalog
///
/// Common options: --sqpack PATH, --out DIR, --label NAME, --parallel N, --seed N,
/// --recipes id,id (restrict to the groups containing these recipes), --limit N (first N groups),
/// --levels min-max, --expert include|exclude|only.
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0)
        {
            Console.WriteLine("usage: Ruri.SolverBench <catalog|coverage|exact|replay|bounds|fixtures|summary|planning> [options]");
            Console.WriteLine("       Ruri.SolverBench compare <beforeDir> <afterDir> [out.md]");
            return 2;
        }

        var command = args[0].ToLowerInvariant();
        try
        {
            if (command == "compare")
                return Compare(args.Skip(1).Take(2).ToArray(), args.Length > 3 ? args[3] : null);
            var options = Options.Parse(args.Skip(1).ToArray());
            return command switch
            {
                "catalog" => Catalog(options),
                "coverage" => Coverage(options, exactOnly: false),
#if !BASELINE
                "exact" => Coverage(options, exactOnly: true),
#endif
                "replay" => Replay(options),
                "summary" => Summary(options),
                "fixtures" => Fixtures(options),
                "planning" => PlanningBench.Run(options.Sqpack, options.OutputDirectory(), options.Limit, options.Seed,
                    options.MinLevel, options.MaxLevel == int.MaxValue ? 100 : options.MaxLevel, options.Profiles, options.Hq,
                    options.Quantity, options.BatchSize, options.Parallel),
#if !BASELINE
                "bounds" => Bounds(options),
#endif
                _ => throw new ArgumentException($"Unknown command {command}"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    // One exact solver per worker thread (its caches are per instance, like one router per plugin).
#if !BASELINE
    private static readonly ThreadLocal<Ruri.Crafting.Solvers.ExactCraftSearchSolver> ExactSolvers = new(() => new Ruri.Crafting.Solvers.ExactCraftSearchSolver());
#endif

    private static List<RecipeGroup> LoadGroups(Options options, out List<BenchRecipe> recipes)
    {
        var clock = Stopwatch.StartNew();
        recipes = RecipeCatalog.Load(options.Sqpack);
        var groups = RecipeGroup.Build(recipes);
        Console.WriteLine($"[catalog] {recipes.Count} recipes -> {groups.Count} solver-parameter groups ({clock.ElapsedMilliseconds} ms)");
        IEnumerable<RecipeGroup> filtered = groups;
        if (options.RecipeIds.Count > 0)
            filtered = filtered.Where(group => group.RecipeIds.Any(options.RecipeIds.Contains));
        if (options.MinLevel > 0 || options.MaxLevel < int.MaxValue)
            filtered = filtered.Where(group => group.Key.Level >= options.MinLevel && group.Key.Level <= options.MaxLevel);
        filtered = options.Expert switch
        {
            "exclude" => filtered.Where(group => !group.Key.IsExpert),
            "only" => filtered.Where(group => group.Key.IsExpert),
            _ => filtered,
        };
        var list = filtered.ToList();
        if (options.Limit > 0)
            list = list.Take(options.Limit).ToList();
        return list;
    }

    private static int Catalog(Options options)
    {
        var groups = LoadGroups(options, out var recipes);
        Console.WriteLine($"expert recipes: {recipes.Count(r => r.Recipe.IsExpert)}; collectables: {recipes.Count(r => r.Recipe.IsCollectable)}"
            + $" (with client thresholds: {recipes.Count(r => r.CollectableThresholds.Count > 0)}); canHq: {recipes.Count(r => r.Recipe.CanHq)}"
            + $"; requiredQuality>0: {recipes.Count(r => r.Recipe.RequiredQuality > 0)}");
        Console.WriteLine($"groups: {groups.Count}; expert groups: {groups.Count(g => g.Key.IsExpert)}");
        // Non-expert recipes whose RecipeLevelTable allows conditions beyond Normal/Good/
        // Excellent/Poor (flag 15) are still modelled with the ordinary condition cycle.
        foreach (var flag in recipes.Where(r => !r.Recipe.IsExpert && r.Recipe.ConditionFlags != 15)
                     .GroupBy(r => r.Recipe.ConditionFlags).OrderBy(g => g.Key))
            Console.WriteLine($"  non-expert with ConditionsFlag {flag.Key}: {flag.Count()} recipes (e.g. r{flag.First().Recipe.RecipeId} {flag.First().ItemName})");
        foreach (var level in groups.GroupBy(g => g.Key.Level / 10 * 10).OrderBy(g => g.Key))
            Console.WriteLine($"  level {level.Key,3}-{level.Key + 9,3}: {level.Count(),4} groups");
        if (options.Verbose)
        {
            foreach (var group in groups)
            {
                var r = group.Representative.Recipe;
                Console.WriteLine($"g{group.Index} r{r.RecipeId} {group.Representative.ItemName} L{r.CraftLevel} dur{r.CraftDurability} "
                    + $"prog{r.CraftProgress} q{r.CraftQualityMax} div{r.CraftProgressDivider}/{r.CraftProgressModifier} "
                    + $"{r.CraftQualityDivider}/{r.CraftQualityModifier} exp={r.IsExpert} cf={r.ConditionFlags} mqf={r.MaterialQualityFactor} "
                    + $"coll={string.Join('/', group.Representative.CollectableThresholds)} n={group.RecipeIds.Count}");
            }
        }

        return 0;
    }

    private static IEnumerable<Scenario> Scenarios(Options options, IReadOnlyList<RecipeGroup> groups)
    {
        foreach (var profileName in options.Profiles)
        {
            var profile = StatProfile.All[profileName];
            foreach (var goal in options.Goals)
            {
                foreach (var group in groups)
                {
                    var scenario = Scenario.Create(group, profile, goal);
                    if (scenario is not null)
                        yield return scenario;
                }
            }
        }
    }

    private static int Coverage(Options options, bool exactOnly)
    {
        var groups = LoadGroups(options, out _);
        var scenarios = Scenarios(options, groups).ToList();
        var directory = options.OutputDirectory();
        var path = Path.Combine(directory, exactOnly ? "exact.jsonl" : "coverage.jsonl");
        Console.WriteLine($"[coverage] {scenarios.Count} scenarios x {options.Budgets.Count} budgets, parallel {options.Parallel} -> {path}");
        var records = new ConcurrentBag<CoverageRecord>();
        var done = 0;
        var clock = Stopwatch.StartNew();
        var work = scenarios.SelectMany(scenario => options.Budgets.Select(budget => (scenario, budget))).ToList();
        Parallel.ForEach(work, new ParallelOptions { MaxDegreeOfParallelism = options.Parallel }, item =>
        {
#if BASELINE
            var record = CoverageRunner.Run(item.scenario, item.budget);
#else
            var record = exactOnly
                ? CoverageRunner.RunExactOnly(item.scenario, item.budget, ExactSolvers.Value!)
                : CoverageRunner.Run(item.scenario, item.budget);
#endif
            records.Add(record);
            var count = Interlocked.Increment(ref done);
            if (count % 100 == 0)
                Console.WriteLine($"  {count}/{work.Count} ({clock.Elapsed.TotalSeconds:0}s)");
        });
        var ordered = records.OrderBy(r => r.Profile).ThenBy(r => r.Goal).ThenBy(r => r.Group).ThenBy(r => r.Budget).ToList();
        File.WriteAllLines(path, ordered.Select(record => JsonSerializer.Serialize(record, JsonOptions)));
        var summary = Report.Coverage(ordered);
        File.WriteAllText(Path.Combine(directory, exactOnly ? "exact-summary.md" : "coverage-summary.md"), summary, Encoding.UTF8);
        Console.WriteLine(summary);
        Console.WriteLine($"[coverage] done in {clock.Elapsed.TotalSeconds:0.0}s");
        return 0;
    }

    private static int Replay(Options options)
    {
        var groups = LoadGroups(options, out _);
        var selected = options.RecipeIds.Count > 0 || options.ReplayGroups <= 0 || options.ReplayGroups >= groups.Count
            ? groups
            : Stratified(groups, options.ReplayGroups, options.Seed);
        var scenarios = Scenarios(options, selected).ToList();
        var directory = options.OutputDirectory();
        var path = Path.Combine(directory, "replay.jsonl");
        Console.WriteLine($"[replay] {scenarios.Count} scenarios x {options.Episodes} episodes, seed {options.Seed}, parallel {options.Parallel} -> {path}");
        var records = new ConcurrentBag<ReplayRecord>();
        var done = 0;
        var clock = Stopwatch.StartNew();
        Parallel.ForEach(scenarios, new ParallelOptions { MaxDegreeOfParallelism = options.Parallel }, scenario =>
        {
            var record = LiveReplayRunner.Run(scenario, options.Episodes, options.Seed);
            records.Add(record);
            var count = Interlocked.Increment(ref done);
            if (count % 10 == 0)
                Console.WriteLine($"  {count}/{scenarios.Count} ({clock.Elapsed.TotalSeconds:0}s)");
        });
        var ordered = records.OrderBy(r => r.Profile).ThenBy(r => r.Goal).ThenBy(r => r.Group).ToList();
        File.WriteAllLines(path, ordered.Select(record => JsonSerializer.Serialize(record, JsonOptions)));
        var summary = Report.Replay(ordered);
        File.WriteAllText(Path.Combine(directory, "replay-summary.md"), summary, Encoding.UTF8);
        Console.WriteLine(summary);
        Console.WriteLine($"[replay] done in {clock.Elapsed.TotalSeconds:0.0}s");
        return 0;
    }

    /// <summary>
    /// compare &lt;beforeDir&gt; &lt;afterDir&gt; [outFile]: before/after tables for coverage.jsonl and
    /// replay.jsonl found in the two result directories.
    /// </summary>
    private static int Compare(string[] directories, string? outFile)
    {
        if (directories.Length < 2)
            throw new ArgumentException("compare needs <beforeDir> <afterDir>");
        var builder = new StringBuilder();
        var beforeCoverage = Path.Combine(directories[0], "coverage.jsonl");
        var afterCoverage = Path.Combine(directories[1], "coverage.jsonl");
        if (File.Exists(beforeCoverage) && File.Exists(afterCoverage))
        {
            builder.AppendLine(Report.CompareCoverage(
                ReadRecords<CoverageRecord>(beforeCoverage), ReadRecords<CoverageRecord>(afterCoverage)));
        }

        var beforeReplay = Path.Combine(directories[0], "replay.jsonl");
        var afterReplay = Path.Combine(directories[1], "replay.jsonl");
        if (File.Exists(beforeReplay) && File.Exists(afterReplay))
        {
            builder.AppendLine(Report.CompareReplay(
                ReadRecords<ReplayRecord>(beforeReplay), ReadRecords<ReplayRecord>(afterReplay)));
        }

        Console.WriteLine(builder.ToString());
        if (outFile is not null)
            File.WriteAllText(outFile, builder.ToString(), Encoding.UTF8);
        return 0;
    }

    private static List<T> ReadRecords<T>(string path)
        => File.ReadAllLines(path).Where(line => line.Length > 0)
            .Select(line => JsonSerializer.Deserialize<T>(line, JsonOptions)!).ToList();

    private static int Summary(Options options)
    {
        var directory = options.OutputDirectory();
        var coverage = Path.Combine(directory, "coverage.jsonl");
        if (File.Exists(coverage))
        {
            var records = File.ReadAllLines(coverage).Where(line => line.Length > 0)
                .Select(line => JsonSerializer.Deserialize<CoverageRecord>(line, JsonOptions)!).ToList();
            Console.WriteLine(Report.Coverage(records));
        }

        var replay = Path.Combine(directory, "replay.jsonl");
        if (File.Exists(replay))
        {
            var records = File.ReadAllLines(replay).Where(line => line.Length > 0)
                .Select(line => JsonSerializer.Deserialize<ReplayRecord>(line, JsonOptions)!).ToList();
            Console.WriteLine(Report.Replay(records));
        }

        return 0;
    }

    /// <summary>
    /// Emits real-recipe regression fixtures (JSON) for the requested recipe ids/profile/goals:
    /// the exact CraftState the plugin would build plus the HQ-material starting quality.
    /// </summary>
    private static int Fixtures(Options options)
    {
        var recipes = RecipeCatalog.Load(options.Sqpack);
        var byId = recipes.ToDictionary(recipe => recipe.Recipe.RecipeId);
        var profile = StatProfile.All[options.Profiles[0]];
        var fixtures = new List<object>();
        foreach (var id in options.RecipeIds.OrderBy(id => id))
        {
            if (!byId.TryGetValue(id, out var recipe))
                continue;
            var group = new RecipeGroup(0, GroupKey.From(recipe), recipe, [id]);
            foreach (var goal in options.Goals)
            {
                var scenario = Scenario.Create(group, profile, goal);
                if (scenario is null)
                    continue;
                fixtures.Add(new
                {
                    Name = $"{recipe.ItemName} r{id} {profile.Name} {goal}",
                    StartQuality = scenario.StartingQuality,
                    Craft = scenario.Craft,
                });
            }
        }

        var json = JsonSerializer.Serialize(fixtures, new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        });
        Console.WriteLine(json);
        return 0;
    }

    /// <summary>
    /// Bound diagnostics: solve each scenario with the router (preflight budget), then report the
    /// admissible bounds along the found plan versus what it achieved. Violations must be 0.
    /// </summary>
#if !BASELINE
    private static int Bounds(Options options)
    {
        var groups = LoadGroups(options, out _);
        var scenarios = Scenarios(options, groups).ToList();
        var violations = new ConcurrentBag<string>();
        var ratios = new ConcurrentBag<double>();
        var lbRatios = new ConcurrentBag<double>();
        Parallel.ForEach(scenarios, new ParallelOptions { MaxDegreeOfParallelism = options.Parallel }, scenario =>
        {
            var craft = scenario.Craft;
            var context = Ruri.Crafting.Rules.CraftContext.CreateDefault(craft);
            var simulator = new Ruri.Crafting.Simulation.CraftSimulator(context);
            var initial = simulator.CreateInitial(scenario.StartingQuality);
            var goal = Ruri.Crafting.Solvers.SolverGoal.FromCraft(craft);
            var result = new Ruri.Crafting.Solvers.SolverRouter().Solve(context, initial,
                Ruri.Crafting.Solvers.SolverOptions.ForDryRun() with { Goal = goal });
            if (result.Status != Ruri.Crafting.Solvers.SolverStatus.Solved || result.PrimaryPlan.Count == 0)
                return;
            var target = CoverageRunner.TargetOf(goal, craft);
            var samples = ExactSolvers.Value!.BoundProfile(context, initial, result.PrimaryPlan, target);
            foreach (var sample in samples.Where(s => s.Applicable))
            {
                if (sample.QualityUpperBound < sample.FinalQuality)
                    violations.Add($"{scenario.Id} step {sample.Step}: UB {sample.QualityUpperBound} < achieved {sample.FinalQuality}");
                if (sample.ActionLowerBound > sample.ActionsRemaining)
                    violations.Add($"{scenario.Id} step {sample.Step}: LB {sample.ActionLowerBound} > remaining {sample.ActionsRemaining}");
            }

            var first = samples.FirstOrDefault(s => s.Applicable && s.Step <= 2);
            if (first.Applicable && first.FinalQuality > first.Quality && first.QualityUpperBound < int.MaxValue)
            {
                ratios.Add((first.QualityUpperBound - first.Quality) / (double)Math.Max(1, first.FinalQuality - first.Quality));
                lbRatios.Add(first.ActionLowerBound / (double)Math.Max(1, first.ActionsRemaining));
            }
        });
        var sorted = ratios.OrderBy(r => r).ToList();
        var lbSorted = lbRatios.OrderBy(r => r).ToList();
        Console.WriteLine($"scenarios {scenarios.Count}, sampled {sorted.Count}, violations {violations.Count}");
        if (sorted.Count > 0)
        {
            Console.WriteLine($"UB gain / achieved gain (near root): p10 {sorted[sorted.Count / 10]:0.00} p50 {sorted[sorted.Count / 2]:0.00} p90 {sorted[sorted.Count * 9 / 10]:0.00}");
            Console.WriteLine($"LB actions / plan actions (near root): p10 {lbSorted[lbSorted.Count / 10]:0.00} p50 {lbSorted[lbSorted.Count / 2]:0.00} p90 {lbSorted[lbSorted.Count * 9 / 10]:0.00}");
        }

        foreach (var violation in violations.Take(20))
            Console.WriteLine("VIOLATION " + violation);
        return violations.IsEmpty ? 0 : 3;
    }

#endif

    /// <summary>Deterministic stratified sample across levels (seeded).</summary>
    private static List<RecipeGroup> Stratified(IReadOnlyList<RecipeGroup> groups, int count, int seed)
    {
        var random = new Random(seed);
        var buckets = groups.GroupBy(group => (group.Key.Level / 10, group.Key.IsExpert)).OrderBy(g => g.Key).ToList();
        var selected = new List<RecipeGroup>();
        var perBucket = Math.Max(1, count / Math.Max(1, buckets.Count));
        foreach (var bucket in buckets)
        {
            var members = bucket.OrderBy(_ => random.Next()).Take(perBucket);
            selected.AddRange(members);
        }

        var remaining = groups.Except(selected).OrderBy(_ => random.Next()).Take(Math.Max(0, count - selected.Count));
        selected.AddRange(remaining);
        return selected.OrderBy(group => group.Index).ToList();
    }

    private sealed class Options
    {
        public string Sqpack { get; private set; } = RecipeCatalog.DefaultSqpack;
        public string Out { get; private set; } = Path.Combine("out", "solverbench");
        public string Label { get; private set; } = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        public List<string> Profiles { get; private set; } = ["audit"];
        public List<GoalVariant> Goals { get; private set; } = [GoalVariant.Nq, GoalVariant.Hq0, GoalVariant.HqMat];
        public List<BudgetKind> Budgets { get; private set; } = [BudgetKind.Live, BudgetKind.Preflight];
        public int Parallel { get; private set; } = 6;
        public int Seed { get; private set; } = 20261013;
        public int Episodes { get; private set; } = 20;
        public int ReplayGroups { get; private set; } = 60;
        public int Limit { get; private set; }
        public int MinLevel { get; private set; }
        public int MaxLevel { get; private set; } = int.MaxValue;
        public string Expert { get; private set; } = "include";
        public bool Verbose { get; private set; }
        public bool Hq { get; private set; }
        public int Quantity { get; private set; } = 1;
        public int BatchSize { get; private set; }
        public HashSet<uint> RecipeIds { get; } = [];

        public string OutputDirectory()
        {
            var directory = Path.GetFullPath(Path.Combine(Out, Label));
            Directory.CreateDirectory(directory);
            return directory;
        }

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (var index = 0; index < args.Length; index++)
            {
                string Next() => index + 1 < args.Length ? args[++index] : throw new ArgumentException($"{args[index]} needs a value");
                switch (args[index].ToLowerInvariant())
                {
                    case "--sqpack": options.Sqpack = Next(); break;
                    case "--out": options.Out = Next(); break;
                    case "--label": options.Label = Next(); break;
                    case "--profiles": options.Profiles = Next().Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(); break;
                    case "--goals":
                        options.Goals = Next().Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(goal => goal.ToLowerInvariant() switch
                            {
                                "nq" => GoalVariant.Nq,
                                "hq0" => GoalVariant.Hq0,
                                "hqmat" => GoalVariant.HqMat,
                                "collect" or "collecthigh" => GoalVariant.CollectHigh,
                                _ => throw new ArgumentException($"Unknown goal {goal}"),
                            }).ToList();
                        break;
                    case "--budgets":
                        options.Budgets = Next().Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(budget => budget.ToLowerInvariant() switch
                            {
                                "live" => BudgetKind.Live,
                                "proof" => BudgetKind.Proof,
                                _ => BudgetKind.Preflight,
                            }).ToList();
                        break;
                    case "--parallel": options.Parallel = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--seed": options.Seed = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--episodes": options.Episodes = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--groups": options.ReplayGroups = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--limit": options.Limit = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--expert": options.Expert = Next().ToLowerInvariant(); break;
                    case "--levels":
                        var range = Next().Split('-');
                        options.MinLevel = int.Parse(range[0], CultureInfo.InvariantCulture);
                        options.MaxLevel = int.Parse(range[^1], CultureInfo.InvariantCulture);
                        break;
                    case "--recipes":
                        foreach (var id in Next().Split(',', StringSplitOptions.RemoveEmptyEntries))
                            options.RecipeIds.Add(uint.Parse(id, CultureInfo.InvariantCulture));
                        break;
                    case "--verbose": options.Verbose = true; break;
                    case "--hq": options.Hq = true; break;
                    case "--quantity": options.Quantity = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--batch": options.BatchSize = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--timebudget": CoverageRunner.TimeBudgetOverrideMs = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    default: throw new ArgumentException($"Unknown option {args[index]}");
                }
            }

            return options;
        }
    }
}

