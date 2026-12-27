using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Modes;

namespace Ruri.UiPreview.Fakes;

/// <summary>Sample catalog / recipes / inventory used by every preview scene.</summary>
internal static class SampleData
{
    public static readonly ItemCatalogEntry Hammer = new(44001, "暗星锻铁锤", 38101, true, false, false);
    public static readonly ItemCatalogEntry Ingot = new(44002, "钛铜锭", 20801, true, false, false);
    public static readonly ItemCatalogEntry Ore = new(44003, "钛铜矿", 21201, false, true, false);
    public static readonly ItemCatalogEntry Cluster = new(44004, "火之晶簇", 20003, false, true, false);
    public static readonly ItemCatalogEntry Log = new(44005, "雪松原木", 22401, false, true, false);
    public static readonly ItemCatalogEntry Lumber = new(44006, "雪松木材", 22501, true, false, false);
    public static readonly ItemCatalogEntry Abrasive = new(44007, "高级研磨剂", 21601, false, false, false);
    public static readonly ItemCatalogEntry Trout = new(44008, "黄金鳟鱼", 29001, false, true, true);
    public static readonly ItemCatalogEntry Cloth = new(44009, "暗影丝绸", 21801, true, false, false);
    public static readonly ItemCatalogEntry Potion = new(44010, "极精炼药", 20701, true, false, false);
    public static readonly ItemCatalogEntry CollectableOre = new(44011, "收藏用 黑星石", 21301, false, true, false, true);
    public static readonly ItemCatalogEntry Ring = new(44012, "钛铜戒指（采集）", 39501, true, false, false);
    public static readonly ItemCatalogEntry Ring2 = new(44013, "钛铜耳饰（制作）", 39601, true, false, false);
    public static readonly ItemCatalogEntry Ring3 = new(44014, "钛铜项环（战斗）", 39701, true, true, false);
    public static readonly ItemCatalogEntry Shard = new(44015, "雷之晶簇", 20004, false, true, false);

    public static readonly IReadOnlyList<ItemCatalogEntry> Items =
    [
        Hammer, Ingot, Ore, Cluster, Log, Lumber, Abrasive, Trout, Cloth, Potion, CollectableOre, Ring, Ring2, Ring3, Shard,
    ];

    public static readonly CraftRecipe HammerRecipe = new()
    {
        RecipeId = 35001,
        ItemResultId = Hammer.ItemId,
        AmountResult = 1,
        ClassJobId = 9,
        CraftLevel = 100,
        CraftDurability = 80,
        CraftProgress = 6600,
        CraftQualityMax = 12000,
        CraftProgressDivider = 130,
        CraftProgressModifier = 90,
        CraftQualityDivider = 115,
        CraftQualityModifier = 80,
        CanHq = true,
        Ingredients = [(Ingot.ItemId, 3), (Lumber.ItemId, 2), (Abrasive.ItemId, 1), (Cluster.ItemId, 2)],
    };

    public static readonly CraftRecipe HammerRecipeAlt = HammerRecipe with { RecipeId = 35002, ClassJobId = 10, CraftLevel = 98 };

    public static readonly CraftRecipe IngotRecipe = new()
    {
        RecipeId = 35010,
        ItemResultId = Ingot.ItemId,
        AmountResult = 1,
        ClassJobId = 9,
        CraftLevel = 96,
        CraftDurability = 70,
        CraftProgress = 3800,
        CraftQualityMax = 7400,
        CraftProgressDivider = 130,
        CraftProgressModifier = 100,
        CraftQualityDivider = 115,
        CraftQualityModifier = 100,
        CanHq = true,
        Ingredients = [(Ore.ItemId, 4), (Cluster.ItemId, 1)],
    };

    public static readonly CraftRecipe LumberRecipe = IngotRecipe with { RecipeId = 35011, ItemResultId = Lumber.ItemId, ClassJobId = 8, Ingredients = [(Log.ItemId, 3), (Shard.ItemId, 1)] };
    public static readonly CraftRecipe ClothRecipe = IngotRecipe with { RecipeId = 35012, ItemResultId = Cloth.ItemId, ClassJobId = 13 };
    public static readonly CraftRecipe PotionRecipe = IngotRecipe with { RecipeId = 35013, ItemResultId = Potion.ItemId, ClassJobId = 14, AmountResult = 3 };
    public static readonly CraftRecipe RingRecipe = IngotRecipe with { RecipeId = 35014, ItemResultId = Ring.ItemId, ClassJobId = 11 };

    public static readonly IReadOnlyList<CraftRecipe> Recipes =
        [HammerRecipe, HammerRecipeAlt, IngotRecipe, LumberRecipe, ClothRecipe, PotionRecipe, RingRecipe,
         RingRecipe with { RecipeId = 35015, ItemResultId = Ring2.ItemId }, RingRecipe with { RecipeId = 35016, ItemResultId = Ring3.ItemId }];

    public static InventorySnapshot Inventory() => new()
    {
        IsAvailable = true,
        EmptySlots = 42,
        Items = new Dictionary<uint, (int Total, int Hq)>
        {
            [Hammer.ItemId] = (2, 1),
            [Ingot.ItemId] = (7, 4),
            [Ore.ItemId] = (36, 0),
            [Cluster.ItemId] = (120, 0),
            [Lumber.ItemId] = (1, 0),
            [Log.ItemId] = (12, 0),
        },
    };

    public static ItemCatalogEntry? Find(uint itemId) => Items.FirstOrDefault(item => item.ItemId == itemId);
}

internal sealed class FakeLogger : ILogger
{
    public void Debug(string message) { }
    public void Information(string message) { }
    public void Warning(string message) { }
    public void Error(string message) => Console.Error.WriteLine("[ui] " + message);
    public void Error(Exception ex, string message) => Console.Error.WriteLine($"[ui] {message}: {ex.Message}");
}

internal sealed class FakeCatalog : IItemCatalog
{
    public bool IsInitialized => true;

    public ItemCatalogEntry? Find(uint itemId) => SampleData.Find(itemId);

    public IReadOnlyList<ItemCatalogEntry> Search(string query, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<ItemCatalogEntry>();
        query = query.Trim();
        if (uint.TryParse(query, out var id))
            return SampleData.Items.Where(item => item.ItemId == id).ToArray();
        return SampleData.Items.Where(item => item.Name.Contains(query, StringComparison.Ordinal)).Take(limit).ToArray();
    }
}

internal sealed class FakeRecipes : IRecipeProvider
{
    public bool IsInitialized => true;

    public CraftRecipe? FindRecipe(uint itemId) => SampleData.Recipes.FirstOrDefault(recipe => recipe.ItemResultId == itemId);

    public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId) => SampleData.Recipes.Where(recipe => recipe.ItemResultId == itemId).ToArray();

    public CraftRecipe? GetRecipe(uint recipeId) => SampleData.Recipes.FirstOrDefault(recipe => recipe.RecipeId == recipeId);

    public bool HasRecipe(uint itemId) => FindRecipe(itemId) != null;
}

internal sealed class FakeInventory : IInventoryProvider
{
    public InventorySnapshot GetSnapshot() => SampleData.Inventory();
}

internal sealed class FakeGameState : IGameStateProvider
{
    public GameState State { get; set; } = new()
    {
        IsLoggedIn = true,
        CurrentClassJobId = 9,
        CurrentLevel = 100,
        Craftsmanship = 5865,
        Control = 5577,
        MaxCraftingPoints = 791,
        TerritoryId = 1186,
        TerritoryName = "九号解决方案",
        FreeInventorySlots = 42,
        GearDurabilityPercent = 86,
        UnlockedManipulation = true,
    };

    public GameState GetState() => State;
}

internal sealed class FakeCraftObserver : ICraftStateObserver
{
    public CraftSnapshot Snapshot { get; set; } = new() { IsAvailable = true, Revision = 12 };

    public CraftSnapshot GetCurrentState() => Snapshot;

    public Task<CraftSnapshot> WaitForStateChangeAsync(long previousRevision, TimeSpan timeout, CancellationToken ct = default)
        => Task.FromResult(Snapshot);

    public static CraftSnapshot Crafting() => new()
    {
        IsAvailable = true,
        IsCrafting = true,
        CanExecuteAction = true,
        RecipeId = SampleData.HammerRecipe.RecipeId,
        ClassJobId = 9,
        SessionId = 7,
        Revision = 342,
        Bounds = new CraftObservationBounds { MaxProgress = 6600, MaxQuality = 12000, MaxDurability = 80, MaxCP = 791 },
        Step = new StepState
        {
            Index = 9,
            Progress = 2940,
            Quality = 7385,
            Durability = 35,
            RemainingCP = 312,
            Condition = CraftCondition.Good,
            InnerQuietStacks = 8,
            InnovationSteps = 2,
            ManipulationSteps = 5,
            WasteNotSteps = 3,
        },
    };
}

internal sealed class FakeExecutor : ICraftActionExecutor
{
    public bool IsLiveExecutionAvailable { get; set; } = true;
    public string? ActionMappingFingerprint => "a1b2c3";
    public bool IsCraftSessionActive => false;
    public void SetLiveExecutionEnabled(bool enabled) => IsLiveExecutionAvailable = enabled;
    public Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default) => Task.FromResult(false);
    public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default) => Task.FromResult(false);
    public Task<CraftActionAttempt> ExecuteActionAsync(CraftActionRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    public Task CloseCraftSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task WaitForActionCompletionAsync(CancellationToken ct = default) => Task.CompletedTask;
    public CraftSnapshot GetCurrentState() => new();
    public Task<CraftSnapshot> WaitForStateChangeAsync(long previousRevision, TimeSpan timeout, CancellationToken ct = default) => Task.FromResult(new CraftSnapshot());
}

internal sealed class FakeHistory : IProductionHistoryStore
{
    private readonly List<ProductionHistoryEntry> _entries = [];

    public FakeHistory()
    {
        var now = DateTimeOffset.Now;
        var rows = new (ProductionHistoryEventType Type, ItemCatalogEntry Item, int Quantity, ProductionHistoryQuality Quality, long? Gil, string? Where)[]
        {
            (ProductionHistoryEventType.Craft, SampleData.Hammer, 3, ProductionHistoryQuality.Hq, null, "神意之地"),
            (ProductionHistoryEventType.Purchase, SampleData.Abrasive, 6, ProductionHistoryQuality.Nq, 4_800, "宇宙和音"),
            (ProductionHistoryEventType.Gather, SampleData.Ore, 48, ProductionHistoryQuality.Nq, null, null),
            (ProductionHistoryEventType.Craft, SampleData.Ingot, 12, ProductionHistoryQuality.Hq, null, null),
            (ProductionHistoryEventType.Purchase, SampleData.Cluster, 99, ProductionHistoryQuality.Nq, 19_602, "紫水栈桥"),
            (ProductionHistoryEventType.Trade, SampleData.Potion, 9, ProductionHistoryQuality.Hq, null, "露露雅·星辉"),
            (ProductionHistoryEventType.Gather, SampleData.CollectableOre, 6, ProductionHistoryQuality.Collectable, null, null),
            (ProductionHistoryEventType.Sale, SampleData.Cloth, 4, ProductionHistoryQuality.Hq, 88_000, "神意之地"),
        };
        for (var i = 0; i < 40; i++)
        {
            var row = rows[i % rows.Length];
            _entries.Add(new ProductionHistoryEntry
            {
                EventType = row.Type,
                ItemId = row.Item.ItemId,
                ItemName = row.Item.Name,
                Quantity = row.Quantity,
                Quality = row.Quality,
                GilCost = row.Gil,
                WorldName = row.Type == ProductionHistoryEventType.Trade ? null : row.Where,
                TradePartner = row.Type == ProductionHistoryEventType.Trade ? row.Where : null,
                OccurredAtUtc = now.AddMinutes(-17 * i).ToUniversalTime(),
            });
        }
    }

    public IReadOnlyList<ProductionHistoryEntry> Query(ProductionHistoryQuery? query = null)
        => _entries.Where(entry => query?.EventType is not { } type || entry.EventType == type).ToArray();

    public long TotalKnownGilCost(ProductionHistoryQuery? query = null)
        => Query(query).Where(entry => entry.EventType == ProductionHistoryEventType.Purchase).Sum(entry => entry.GilCost ?? 0);

    public void Append(ProductionHistoryEntry entry) => _entries.Add(entry);

    public void Clear() => _entries.Clear();
}

internal sealed class FakeDelivery : IPlayerDeliveryService
{
    public IReadOnlyList<NearbyPlayer> GetNearbyPlayers(float maxDistance = 30f) =>
    [
        new(1, 101, "露露雅·星辉", "神意之地", 3.4f, true),
        new(2, 102, "阿尔菲诺", "宇宙和音", 7.9f, true),
        new(3, 103, "桑克瑞德", "紫水栈桥", 14.2f, true),
    ];

    public DeliveryStatusSnapshot GetStatus() => DeliveryStatusSnapshot.Idle;

    public Task<DeliveryResult> DeliverAsync(PresetDocument preset, NearbyPlayer target, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public void Cancel() { }

    public void Dispose() { }
}

internal sealed class FakeRetainers : IRetainerListingService
{
    public RetainerListingStatusSnapshot GetStatus() => RetainerListingStatusSnapshot.Idle;

    public RetainerListingStatusSnapshot ProbeReadiness() => RetainerListingStatusSnapshot.Idle with
    {
        DailyRoutinesReady = true,
        DailyRoutinesDetail = "自动雇员作业与上架改价均已启用。",
    };

    public Task<RetainerListingResult> ListAsync(PresetDocument preset, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<RetainerListingResult> ListAsync(IReadOnlyList<RetainerListingLine> lines, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public ListingInventoryView ReadListingInventory() => new(
        true,
        null,
        [
            new ListableItemStack(SampleData.Ingot.ItemId, true, 36, true),
            new ListableItemStack(SampleData.Ingot.ItemId, false, 12, true),
            new ListableItemStack(SampleData.Hammer.ItemId, true, 2, true),
            new ListableItemStack(SampleData.Lumber.ItemId, false, 99, true),
            new ListableItemStack(SampleData.Abrasive.ItemId, false, 40, false),
        ],
        true,
        [
            new RetainerSummary(101, "阿尔菲诺", 12, true),
            new RetainerSummary(102, "莉瑟", 20, true),
            new RetainerSummary(103, "桑克瑞德", 3, true),
        ],
        [
            new RetainerInventoryCache(101, "阿尔菲诺", DateTimeOffset.UtcNow.AddMinutes(-42), [
                new ListableItemStack(SampleData.CollectableOre.ItemId, false, 240, true),
                new ListableItemStack(SampleData.Ingot.ItemId, true, 99, true),
            ]),
            new RetainerInventoryCache(102, "莉瑟", DateTimeOffset.UtcNow.AddHours(-5), [
                new ListableItemStack(SampleData.Lumber.ItemId, true, 18, true),
            ]),
        ]);

    public void Cancel() { }

    public void Dispose() { }
}

internal sealed class FakeModeRegistry : IOperationModeRunnerRegistry
{
    public bool TryGet(OperationMode mode, out IOperationModeRunner runner)
    {
        runner = null!;
        return false;
    }

    public Task<OperationModeResult> RunAsync(OperationMode mode, OperationModeRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(OperationModeResult.Failed("preview"));
}
