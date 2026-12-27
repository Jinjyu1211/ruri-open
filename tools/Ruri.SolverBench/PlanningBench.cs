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
using Lumina;
using Lumina.Data;
using Lumina.Excel.Sheets;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Solvers;
using Ruri.Planning;
using Ruri.Planning.Market;

namespace Ruri.SolverBench;

/// <summary>
/// Production-planning benchmark over real client recipe trees (offline, synthetic prices):
/// HQ-material proofs (<see cref="HqMaterialFallbackPlanner"/>), material strategy
/// (<see cref="MaterialStrategyOptimizer"/>), dependency expansion and plan scheduling
/// (<see cref="PlanBuilder"/>). It records wall time and schedule shape: market trips
/// (contiguous purchase runs = one purchase batch each), gather/fish runs, crafting job switches
/// and step-category transitions (each one is a travel or setup in game).
/// </summary>
internal static class PlanningBench
{
    private const string DataCenter = "陆行鸟";
    private static readonly string[] Worlds = ["红玉海", "神意之地", "幻影群岛"];
    private static readonly DateTimeOffset Now = new(2026, 10, 18, 12, 0, 0, TimeSpan.Zero);

    internal sealed record PlanningRecord(
        string Mode,
        uint RootItemId,
        uint RootRecipeId,
        int RootLevel,
        bool Hq,
        int Quantity,
        int Orders,
        double ProofMs,
        int Proofs,
        double ProofSolveMsMax,
        int NqProvenMaterials,
        int ProofsSucceeded,
        double ProofSucceededMsMax,
        double ProofFailedMsTotal,
        double OptimizeMs,
        double ExpandMs,
        double PlanMs,
        bool Success,
        string? Error,
        int Steps,
        int PurchaseSteps,
        int PurchaseBatches,
        int GatherSteps,
        int GatherRuns,
        int CraftSteps,
        int JobSwitches,
        int CategoryTransitions,
        long EstimatedGil,
        double EstimatedMinutes,
        double DryRunMs,
        int DryRunCrafts,
        int DryRunCraftsOk);

    public static int Run(string sqpack, string outputDirectory, int limit, int seed, int minLevel, int maxLevel,
        IReadOnlyList<string> profiles, bool hq, int quantity, int batchSize, int parallel)
    {
        var clock = Stopwatch.StartNew();
        var recipes = RecipeCatalog.Load(sqpack).Select(recipe => recipe.Recipe).ToList();
        var sources = GatherSources.Load(sqpack);
        var provider = new BenchRecipeProvider(recipes);
        Console.WriteLine($"[planning] {recipes.Count} recipes, {sources.Gatherable.Count} gatherable items ({clock.ElapsedMilliseconds} ms)");

        // Roots: one recipe per item, ordinary (non-expert), in the level range, with at least one
        // crafted ingredient (multi-level trees are what the planner has to schedule).
        var random = new Random(seed);
        var roots = recipes
            .Where(recipe => !recipe.IsExpert && recipe.CraftLevel >= minLevel && recipe.CraftLevel <= maxLevel)
            .Where(recipe => !hq || recipe.CanHq)
            .Where(recipe => recipe.Ingredients.Any(ingredient => provider.HasRecipe(ingredient.ItemId)))
            .GroupBy(recipe => recipe.ItemResultId)
            .Select(group => group.OrderBy(recipe => recipe.RecipeId).First())
            .OrderBy(recipe => recipe.RecipeId)
            .ToList();
        roots = roots.OrderBy(_ => random.Next()).Take(limit > 0 ? limit : roots.Count).OrderBy(r => r.RecipeId).ToList();
        var profile = StatProfile.All[profiles.Count > 0 ? profiles[0] : "audit"];
        Console.WriteLine($"[planning] {roots.Count} roots (levels {minLevel}-{maxLevel}, hq={hq}, qty={quantity}, profile {profile.Name})");

        var classifier = new BenchClassifier(sources);
        var quotes = BuildQuotes(provider, recipes);
        var records = new ConcurrentBag<PlanningRecord>();
        var done = 0;
        Parallel.ForEach(roots, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel) }, root =>
        {
            var order = new Order { ItemId = root.ItemResultId, Quantity = quantity, Hq = hq };
            records.Add(RunOne("single", root, [order], provider, classifier, quotes, profile));
            var count = Interlocked.Increment(ref done);
            if (count % 20 == 0)
                Console.WriteLine($"  {count}/{roots.Count} ({clock.Elapsed.TotalSeconds:0}s)");
        });

        // Multi-order batches: several finished products planned together (one shared ledger and
        // market depth), the way the plugin's order list runs.
        if (batchSize > 1)
        {
            var batches = roots.Chunk(batchSize).Where(chunk => chunk.Length == batchSize).ToList();
            Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel) }, chunk =>
            {
                var orders = chunk.Select(root => new Order { ItemId = root.ItemResultId, Quantity = quantity, Hq = hq }).ToArray();
                records.Add(RunOne($"batch{batchSize}", chunk[0], orders, provider, classifier, quotes, profile));
            });
        }

        var ordered = records.OrderBy(record => record.Mode).ThenBy(record => record.RootRecipeId).ToList();
        Directory.CreateDirectory(outputDirectory);
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllLines(Path.Combine(outputDirectory, "planning.jsonl"),
            ordered.Select(record => JsonSerializer.Serialize(record, options)));
        var summary = Summarize(ordered);
        File.WriteAllText(Path.Combine(outputDirectory, "planning-summary.md"), summary, Encoding.UTF8);
        Console.WriteLine(summary);
        Console.WriteLine($"[planning] done in {clock.Elapsed.TotalSeconds:0.0}s");
        return 0;
    }

    private static PlanningRecord RunOne(string mode, CraftRecipe root, IReadOnlyList<Order> orders,
        BenchRecipeProvider provider, BenchClassifier classifier,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes, StatProfile profile)
    {
        var hq = orders[0].Hq;
        var quantity = orders[0].Quantity;
        // 1) HQ-material proofs (fresh router: a cold plugin start, the slowest case).
        var evaluator = new CountingEvaluator(new CraftPreflightEvaluator(new SolverRouter()));
        var game = new GameState
        {
            IsLoggedIn = true,
            CharacterId = 1,
            CurrentClassJobId = root.ClassJobId,
            CurrentLevel = profile.Level,
            Craftsmanship = profile.Craftsmanship,
            Control = profile.Control,
            MaxCraftingPoints = profile.Cp,
            UnlockedManipulation = profile.UnlockedManipulation,
        };
        var planner = new HqMaterialFallbackPlanner(provider, new FixedGameState(game), evaluator,
            new FixedStats(profile));
        var proofClock = Stopwatch.StartNew();
        var prepared = planner.PrepareAsync(orders).GetAwaiter().GetResult();
        proofClock.Stop();
        var nqProven = prepared.Sum(order => order.MaterialQualityOverrides.Count(pair => !pair.Value));

        // 2) Material strategy.
        var optimizer = new MaterialStrategyOptimizer(provider, classifier);
        var inventory = new InventorySnapshot { IsAvailable = true };
        var optimizeClock = Stopwatch.StartNew();
        var strategy = optimizer.Optimize(prepared, inventory, quotes, AcquisitionStrategy.ValueFirst, Now,
            purchaseScope: MarketPurchaseScope.SameDataCenter, currentWorld: Worlds[0]);
        optimizeClock.Stop();
        if (!strategy.Success)
        {
            return new PlanningRecord(mode, root.ItemResultId, root.RecipeId, root.CraftLevel, hq, quantity, orders.Count,
                Math.Round(proofClock.Elapsed.TotalMilliseconds, 2), evaluator.Calls, Math.Round(evaluator.MaxMs, 2), nqProven,
                evaluator.Succeeded, Math.Round(evaluator.SucceededMaxMs, 2), Math.Round(evaluator.FailedTotalMs, 2),
                Math.Round(optimizeClock.Elapsed.TotalMilliseconds, 2), 0, 0, false, CoverageRunner.Truncate(strategy.ErrorMessage),
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        // 3) Expansion + plan (what PreparePlanAsync / ProcessAsync build from the optimized orders).
        var expander = new OrderExpander(provider, classifier);
        var expandClock = Stopwatch.StartNew();
        var expansion = expander.ExpandAsync(strategy.Orders, inventory, RecipeSelectionContext.Unrestricted)
            .GetAwaiter().GetResult();
        expandClock.Stop();
        var planClock = Stopwatch.StartNew();
        var plan = expansion.Success ? new PlanBuilder(provider).BuildPlan(expansion.SubOrders.ToList()) : new Plan();
        planClock.Stop();
        var stats = Shape(plan, provider);

        // 4) "检查计划": the dry-run orchestrator simulates every craft step of the optimized orders.
        var imports = strategy.Orders.Select(order => new OrderImport
        {
            ItemId = order.ItemId,
            Quantity = order.Quantity,
            Hq = order.Hq,
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>(order.MaterialSourceOverrides),
            MaterialQualityOverrides = new Dictionary<uint, bool>(order.MaterialQualityOverrides),
        }).ToArray();
        var orchestrator = new OrderOrchestrator(expander, provider, new FixedInventory(inventory),
            new FixedGameState(game), null, null, null, new SolverRouter());
        var dryClock = Stopwatch.StartNew();
        var dry = orchestrator.ProcessDryRunAsync(JsonSerializer.Serialize(imports)).GetAwaiter().GetResult();
        dryClock.Stop();
        var dryCrafts = dry.Plan.Steps.Count(step => step.Type == StepType.Craft);
        var dryOk = dry.Plan.Steps.Count(step => step.Type == StepType.Craft && step.Status == StepStatus.Completed);

        return new PlanningRecord(mode, root.ItemResultId, root.RecipeId, root.CraftLevel, hq, quantity, orders.Count,
            Math.Round(proofClock.Elapsed.TotalMilliseconds, 2), evaluator.Calls, Math.Round(evaluator.MaxMs, 2), nqProven,
            evaluator.Succeeded, Math.Round(evaluator.SucceededMaxMs, 2), Math.Round(evaluator.FailedTotalMs, 2),
            Math.Round(optimizeClock.Elapsed.TotalMilliseconds, 2), Math.Round(expandClock.Elapsed.TotalMilliseconds, 2),
            Math.Round(planClock.Elapsed.TotalMilliseconds, 2), expansion.Success && plan.Status != PlanStatus.Failed,
            CoverageRunner.Truncate(expansion.ErrorMessage), plan.Steps.Count, stats.Purchases, stats.PurchaseBatches,
            stats.Gathers, stats.GatherRuns, stats.Crafts, stats.JobSwitches, stats.Transitions,
            strategy.Estimate.EstimatedGil, Math.Round(strategy.Estimate.EstimatedDuration.TotalMinutes, 1),
            Math.Round(dryClock.Elapsed.TotalMilliseconds, 2), dryCrafts, dryOk);
    }

    private readonly record struct PlanShape(int Purchases, int PurchaseBatches, int Gathers, int GatherRuns,
        int Crafts, int JobSwitches, int Transitions);

    private static PlanShape Shape(Plan plan, BenchRecipeProvider provider)
    {
        int purchases = 0, batches = 0, gathers = 0, gatherRuns = 0, crafts = 0, switches = 0, transitions = 0;
        StepType? previousType = null;
        uint lastJob = 0;
        foreach (var step in plan.Steps)
        {
            var category = step.Type is StepType.QuickSynth ? StepType.Craft : step.Type;
            if (previousType != category)
            {
                if (previousType is not null)
                    transitions++;
                if (category == StepType.Purchase)
                    batches++;
                if (category is StepType.Gather or StepType.Fisher)
                    gatherRuns++;
            }

            previousType = category;
            switch (category)
            {
                case StepType.Purchase:
                    purchases++;
                    break;
                case StepType.Gather or StepType.Fisher:
                    gathers++;
                    break;
                case StepType.Craft:
                    crafts++;
                    var job = provider.GetRecipe(step.RecipeId)?.ClassJobId ?? 0;
                    if (lastJob != 0 && job != lastJob)
                        switches++;
                    lastJob = job;
                    break;
            }
        }

        return new PlanShape(purchases, batches, gathers, gatherRuns, crafts, switches, transitions);
    }

    private static string Summarize(IReadOnlyList<PlanningRecord> records)
    {
        var builder = new StringBuilder();
        builder.AppendLine("| mode | n | ok | proofs mean | proven / failed proofs | proven proof ms max | failed proof s total | proof ms p50 / p95 / max | optimize ms p50 / p95 / max | expand+plan ms p95 | steps mean | market trips mean | gather runs mean | job switches mean | category transitions mean | gil mean | est. min mean | dry-run ms p50 / p95 / max | dry-run crafts ok / total |");
        builder.AppendLine("|---|---:|---:|---:|---|---:|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---|---|");
        foreach (var group in records.GroupBy(record => record.Mode).OrderBy(group => group.Key))
        {
            var list = group.ToList();
            var ok = list.Where(record => record.Success).ToList();
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"| {group.Key} | {list.Count} | {ok.Count} | {Mean(list, r => r.Proofs):0.0} | "
                + $"{list.Sum(r => r.ProofsSucceeded)} / {list.Sum(r => r.Proofs - r.ProofsSucceeded)} | {list.Max(r => r.ProofSucceededMsMax):0} | {list.Sum(r => r.ProofFailedMsTotal) / 1000:0.0} | "
                + $"{Pct(list, r => r.ProofMs, 0.5):0} / {Pct(list, r => r.ProofMs, 0.95):0} / {list.Max(r => r.ProofMs):0} | "
                + $"{Pct(list, r => r.OptimizeMs, 0.5):0.0} / {Pct(list, r => r.OptimizeMs, 0.95):0.0} / {list.Max(r => r.OptimizeMs):0.0} | "
                + $"{Pct(list, r => r.ExpandMs + r.PlanMs, 0.95):0.0} | {Mean(ok, r => r.Steps):0.0} | {Mean(ok, r => r.PurchaseBatches):0.00} | "
                + $"{Mean(ok, r => r.GatherRuns):0.00} | {Mean(ok, r => r.JobSwitches):0.00} | {Mean(ok, r => r.CategoryTransitions):0.00} | "
                + $"{Mean(ok, r => r.EstimatedGil):0} | {Mean(ok, r => r.EstimatedMinutes):0.0} | "
                + $"{Pct(ok, r => r.DryRunMs, 0.5):0} / {Pct(ok, r => r.DryRunMs, 0.95):0} / {(ok.Count == 0 ? 0 : ok.Max(r => r.DryRunMs)):0} | "
                + $"{ok.Sum(r => r.DryRunCraftsOk)} / {ok.Sum(r => r.DryRunCrafts)} |");
        }

        var failures = records.Where(record => !record.Success).GroupBy(record => record.Error ?? "?")
            .OrderByDescending(group => group.Count()).Take(8);
        foreach (var failure in failures)
            builder.AppendLine(CultureInfo.InvariantCulture, $"- failed x{failure.Count()}: {failure.Key}");
        return builder.ToString();
    }

    private static double Mean(IReadOnlyCollection<PlanningRecord> records, Func<PlanningRecord, double> selector)
        => records.Count == 0 ? 0 : records.Average(selector);

    private static double Pct(IReadOnlyCollection<PlanningRecord> records, Func<PlanningRecord, double> selector, double p)
    {
        if (records.Count == 0)
            return 0;
        var sorted = records.Select(selector).OrderBy(value => value).ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Floor(p * sorted.Length))];
    }

    /// <summary>Deterministic synthetic market: every item in any recipe tree is listed on three worlds.</summary>
    private static Dictionary<uint, MarketPriceQuote> BuildQuotes(BenchRecipeProvider provider, IReadOnlyList<CraftRecipe> recipes)
    {
        var items = new HashSet<uint>();
        var hqCapable = new HashSet<uint>();
        foreach (var recipe in recipes)
        {
            items.Add(recipe.ItemResultId);
            if (recipe.CanHq)
                hqCapable.Add(recipe.ItemResultId);
            foreach (var ingredient in recipe.IngredientQuality)
            {
                items.Add(ingredient.ItemId);
                if (ingredient.CanBeHq)
                    hqCapable.Add(ingredient.ItemId);
            }
        }

        var quotes = new Dictionary<uint, MarketPriceQuote>();
        foreach (var item in items)
        {
            var hash = (uint)(item * 2654435761u);
            var basePrice = 20 + (int)(hash % 1500);
            // Crafted items are listed at roughly the cost of their tree so the optimizer has
            // real craft-versus-buy decisions to make.
            if (provider.HasRecipe(item))
                basePrice *= 4;
            var listings = new List<MarketListing>();
            for (var world = 0; world < Worlds.Length; world++)
            {
                var worldPrice = basePrice + (int)((hash >> (world * 5)) % 40) - 20;
                for (var tier = 0; tier < 3; tier++)
                {
                    var price = Math.Max(1, worldPrice + tier * 15);
                    listings.Add(new MarketListing(price, 60, false, (uint)(1000 + world), Worlds[world], Now.AddMinutes(-5)));
                    if (hqCapable.Contains(item))
                        listings.Add(new MarketListing(price * 2, 30, true, (uint)(1000 + world), Worlds[world], Now.AddMinutes(-5)));
                }
            }

            quotes[item] = new MarketPriceQuote(item, DataCenter, Now, Now.AddMinutes(-5), listings);
        }

        return quotes;
    }

    private sealed class CountingEvaluator(ICraftPreflightEvaluator inner) : ICraftPreflightEvaluator
    {
        private readonly object _gate = new();
        private int _calls;
        private int _succeeded;
        private long _maxTicks;
        private long _succeededMaxTicks;
        private long _failedTicks;

        public int Calls => _calls;
        public int Succeeded => _succeeded;
        public double MaxMs => TimeSpan.FromTicks(_maxTicks).TotalMilliseconds;
        public double SucceededMaxMs => TimeSpan.FromTicks(_succeededMaxTicks).TotalMilliseconds;
        public double FailedTotalMs => TimeSpan.FromTicks(_failedTicks).TotalMilliseconds;

        public Task<CraftPreflightEvaluation> EvaluateAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
            => MeasureAsync(() => inner.EvaluateAsync(craft, startingQuality, cancellationToken));

#if !BASELINE
        public Task<CraftPreflightEvaluation> EvaluateFeasibilityAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
            => MeasureAsync(() => inner.EvaluateFeasibilityAsync(craft, startingQuality, cancellationToken));
#endif

        private async Task<CraftPreflightEvaluation> MeasureAsync(Func<Task<CraftPreflightEvaluation>> evaluate)
        {
            var clock = Stopwatch.StartNew();
            var result = await evaluate().ConfigureAwait(false);
            var ticks = clock.Elapsed.Ticks;
            lock (_gate)
            {
                _calls++;
                _maxTicks = Math.Max(_maxTicks, ticks);
                if (result.Success)
                {
                    _succeeded++;
                    _succeededMaxTicks = Math.Max(_succeededMaxTicks, ticks);
                }
                else
                {
                    _failedTicks += ticks;
                }
            }

            return result;
        }
    }

    private sealed class FixedInventory(InventorySnapshot snapshot) : IInventoryProvider
    {
        public InventorySnapshot GetSnapshot() => snapshot;
    }

    private sealed class FixedGameState(GameState state) : IGameStateProvider
    {
        public GameState GetState() => state;
    }

    private sealed class FixedStats(StatProfile profile) : ICrafterStatsSource
    {
        public CrafterStatsSnapshot? Get(uint classJobId) => new()
        {
            CharacterId = 1,
            ClassJobId = classJobId,
            Level = profile.Level,
            Craftsmanship = profile.Craftsmanship,
            Control = profile.Control,
            CraftingPoints = profile.Cp,
            UnlockedManipulation = profile.UnlockedManipulation,
        };
    }

    internal sealed class BenchRecipeProvider : IRecipeProvider
    {
        private readonly Dictionary<uint, CraftRecipe[]> _byItem;
        private readonly Dictionary<uint, CraftRecipe> _byId;

        public BenchRecipeProvider(IEnumerable<CraftRecipe> recipes)
        {
            var list = recipes.ToList();
            _byId = list.ToDictionary(recipe => recipe.RecipeId);
            _byItem = list.GroupBy(recipe => recipe.ItemResultId)
                .ToDictionary(group => group.Key, group => group.OrderBy(recipe => recipe.RecipeId).ToArray());
        }

        public CraftRecipe? FindRecipe(uint itemId) => _byItem.TryGetValue(itemId, out var list) ? list[0] : null;

        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId)
            => _byItem.TryGetValue(itemId, out var list) ? list : Array.Empty<CraftRecipe>();

        public CraftRecipe? GetRecipe(uint recipeId) => _byId.TryGetValue(recipeId, out var recipe) ? recipe : null;

        public bool HasRecipe(uint itemId) => _byItem.ContainsKey(itemId);
    }

    /// <summary>Mirror of LuminaItemCatalog's classification (gatherable = GatheringItem/fish/spearfish).</summary>
    private sealed class BenchClassifier(GatherSources sources) : IMaterialSourceClassifier
    {
        public MaterialSourceType Classify(uint itemId)
            => sources.Gatherable.Contains(itemId) ? MaterialSourceType.Gather : MaterialSourceType.Unsupported;

        public GatheringSourceKind ClassifyGathering(uint itemId)
            => sources.Fish.Contains(itemId) ? GatheringSourceKind.Fisher
                : sources.Gatherable.Contains(itemId) ? GatheringSourceKind.Land
                : GatheringSourceKind.None;
    }

    private sealed record GatherSources(HashSet<uint> Gatherable, HashSet<uint> Fish)
    {
        public static GatherSources Load(string sqpack)
        {
            var gameData = new GameData(sqpack, new LuminaOptions { DefaultExcelLanguage = Language.ChineseSimplified });
            var fish = gameData.GetExcelSheet<FishParameter>()!
                .Where(row => row.Item.RowId is > 0 and < 1_000_000).Select(row => row.Item.RowId)
                .Concat(gameData.GetExcelSheet<SpearfishingItem>()!
                    .Where(row => row.Item.RowId is > 0 and < 1_000_000).Select(row => row.Item.RowId))
                .ToHashSet();
            var gatherable = gameData.GetExcelSheet<GatheringItem>()!
                .Where(row => row.Item.RowId is > 0 and < 1_000_000).Select(row => row.Item.RowId)
                .ToHashSet();
            gatherable.UnionWith(fish);
            return new GatherSources(gatherable, fish);
        }
    }
}
