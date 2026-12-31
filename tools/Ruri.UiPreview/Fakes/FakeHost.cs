using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Planning;
using Ruri.Planning.Market;
using Ruri.Ui.Host;
using Ruri.UiPreview.Rendering;

namespace Ruri.UiPreview.Fakes;

/// <summary>Procedural "item icon" tiles so icon slots look like icons in screenshots.</summary>
internal sealed class FakeIcons(OffscreenImGui gui) : IItemIconSource
{
    private readonly Dictionary<uint, ImTextureID> _textures = [];

    public bool TryGetIcon(uint iconId, bool hq, out ImTextureID texture)
    {
        if (iconId == 0)
        {
            texture = default;
            return false;
        }

        if (!_textures.TryGetValue(iconId, out texture))
        {
            texture = gui.RegisterTexture(IconTile(iconId));
            _textures[iconId] = texture;
        }

        return true;
    }

    private static RgbaTexture IconTile(uint seed)
    {
        const int size = 64;
        var random = new Random((int)seed);
        var hue = random.NextDouble();
        var (r1, g1, b1) = Hsv(hue, 0.55, 0.85);
        var (r2, g2, b2) = Hsv((hue + 0.08) % 1, 0.75, 0.38);
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var t = (x + y) / (2.0 * size);
                var cx = x - size / 2.0;
                var cy = y - size / 2.0;
                var glow = Math.Max(0, 1 - Math.Sqrt(cx * cx + cy * cy) / (size * 0.42));
                var i = (y * size + x) * 4;
                pixels[i] = (byte)Math.Clamp(r1 * (1 - t) + r2 * t + glow * 40, 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(g1 * (1 - t) + g2 * t + glow * 40, 0, 255);
                pixels[i + 2] = (byte)Math.Clamp(b1 * (1 - t) + b2 * t + glow * 40, 0, 255);
                pixels[i + 3] = 255;
            }
        }

        return new RgbaTexture(size, size, pixels);
    }

    private static (double R, double G, double B) Hsv(double h, double s, double v)
    {
        var i = (int)(h * 6);
        var f = h * 6 - i;
        var p = v * (1 - s);
        var q = v * (1 - f * s);
        var t = v * (1 - (1 - f) * s);
        var (r, g, b) = (i % 6) switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
        return (r * 255, g * 255, b * 255);
    }

    public void Dispose() { }
}

/// <summary>Configurable stand-in for the plugin; every member mirrors IRuriUiHost.</summary>
internal sealed class FakeHost : IRuriUiHost
{
    public bool LevelingAvailable => true;

    public FakeQuestBoard FakeQuests { get; } = new();
    public IQuestBoard? Quests => FakeQuests;
    public FakeIslandBoard FakeIsland { get; } = new();
    public IIslandBoard? Island => FakeIsland;
    public Ruri.ProgressionRuns.ProgressionHub? Progression { get; set; }
    public Version PluginVersion => new(0, 1, 9, 1);
    public IReadOnlySet<uint>? CompletedQuests { get; set; }
    public Task<IReadOnlySet<uint>?> ReadCompletedQuestsAsync(IReadOnlyCollection<uint> quests, CancellationToken cancellationToken)
        => Task.FromResult(CompletedQuests);

    public bool IsOperationRunning { get; set; }
    public string? ActiveOperationName { get; set; }
    public PluginOperationKind? ActiveOperationKind { get; set; }
    public bool TryStartOperation(string operationName, Func<CancellationToken, Task> operation) => false;
    public bool TryStartOperation(string operationName, PluginOperationKind kind, Func<CancellationToken, Task> operation) => false;
    public void CancelActiveOperation() { }
    public void TriggerEmergencyStop(string reason) { }
    public PluginOperationStatus? ActiveOperationStatus { get; set; }
    public AbandonedOperationInfo? LastAbandonedOperation { get; set; }

    public bool TryAcknowledgeEmergencyStop(out string? blockedReason)
    {
        blockedReason = null;
        return true;
    }

    public int KnownCrafterJobCount { get; set; } = 5;

    public bool IsRecipeDataReady => true;
    public bool IsItemCatalogReady => true;
    public PluginDataInitializationState DataInitializationState => PluginDataInitializationState.Ready;
    public string? DataInitializationError => null;
    public bool TryRetryDataInitialization() => false;
    public FakeCraftObserver Observer { get; } = new();
    public ICraftStateObserver CraftStateObserver => Observer;
    public IInventoryProvider InventoryProvider { get; } = new FakeInventory();

    public IntegrationStatus GatherBuddyStatus { get; set; } = IntegrationStatus.Available("采集引擎", false, null, "已载入 1129 种可采集物品。");
    public IntegrationStatus VnavmeshStatus { get; set; } = IntegrationStatus.Available("vnavmesh", false, "0.4.1", "导航网格已就绪");
    public IntegrationStatus FishingStatus { get; set; } = IntegrationStatus.Available("钓鱼", false, detail: "就绪");
    public IntegrationStatus OmniToolboxStatus { get; set; } = IntegrationStatus.Available("Omni Toolbox", true, "2.3.7", "正在处理交易板请求");
    public bool QuestionableAvailable { get; set; }
    public QuestAutomationStatus QuestionableStatus => QuestionableAvailable
        ? new QuestAutomationStatus(true, false, null)
        : QuestAutomationStatus.Unavailable("未安装 Questionable");
    public uint CurrentClassJobId => 0;
    public Task<Ruri.Planning.Market.ProfitAnalysis> AnalyzeProfitAsync(string json, bool forceRefresh, CancellationToken cancellationToken)
        => Task.FromResult(new Ruri.Planning.Market.ProfitAnalysis
        {
            Success = true,
            Products =
            [
                new(SampleData.Hammer.ItemId, true, 3, 128_000, 384_000, 7),
                new(SampleData.Ingot.ItemId, true, 12, 6_200, 74_400, 41),
            ],
            Materials =
            [
                new(SampleData.Abrasive.ItemId, false, 6, Ruri.Core.Models.MaterialSourceType.MarketBoard, false, 1_150, 7_400, 7_400, 96, new(false, false, true, false)),
                new(SampleData.Ore.ItemId, false, 54, Ruri.Core.Models.MaterialSourceType.Gather, true, 210, 11_340, 0, 400, new(false, true, true, false)),
                new(SampleData.Cluster.ItemId, false, 18, Ruri.Core.Models.MaterialSourceType.MarketBoard, false, 95, 1_710, 1_710, 3_000, new(false, true, true, false)),
                new(SampleData.Ingot.ItemId, true, 9, Ruri.Core.Models.MaterialSourceType.Craft, false, 6_200, 55_800, 0, 41, new(true, false, true, false)),
                new(SampleData.Lumber.ItemId, false, 6, Ruri.Core.Models.MaterialSourceType.Craft, false, 2_800, 16_800, 0, 12, new(true, false, true, false)),
            ],
            Tree = SampleProfitTree(),
            MaterialCost = 9_110,
            Revenue = 458_400,
            RevenueAfterTax = 435_480,
            Duration = TimeSpan.FromMinutes(31),
            CraftSteps = 9,
            GatherSteps = 2,
            PurchaseSteps = 2,
            OldestQuoteAt = DateTimeOffset.UtcNow.AddMinutes(-3),
        });
    private static IReadOnlyList<Ruri.Planning.Market.ProfitTreeNode> SampleProfitTree()
    {
        static Ruri.Planning.Market.ProfitTreeNode Node(
            ItemCatalogEntry item, int quantity, Ruri.Core.Models.MaterialSourceType source, long cost, long? buy, bool craft, bool gather,
            int crafts = 0, bool pinned = false, params Ruri.Planning.Market.ProfitTreeNode[] children)
            => new()
            {
                ItemId = item.ItemId,
                Quantity = quantity,
                Source = source,
                Cost = cost,
                BuyValue = buy,
                Crafts = crafts,
                Options = new(craft, gather, true, false),
                Overridden = pinned,
                Pinned = pinned ? source : Ruri.Core.Models.MaterialSourceType.Unknown,
                Children = children,
            };

        var ore = Node(SampleData.Ore, 54, Ruri.Core.Models.MaterialSourceType.Gather, 0, 11_340, false, true, pinned: true);
        var ingot = Node(SampleData.Ingot, 9, Ruri.Core.Models.MaterialSourceType.Craft, 0, 55_800, true, false, 9, children: ore);
        var lumber = Node(SampleData.Lumber, 6, Ruri.Core.Models.MaterialSourceType.Craft, 1_710, 1_200, true, false, 6,
            children: Node(SampleData.Cluster, 18, Ruri.Core.Models.MaterialSourceType.MarketBoard, 1_710, 1_710, false, true));
        var abrasive = Node(SampleData.Abrasive, 6, Ruri.Core.Models.MaterialSourceType.MarketBoard, 7_400, 7_400, false, false);
        return
        [
            Node(SampleData.Hammer, 3, Ruri.Core.Models.MaterialSourceType.Craft, 9_110, 384_000, true, false, 3, children: [ingot, lumber, abrasive]) with
            {
                IsProduct = true,
                Hq = true,
                RevenueAfterTax = 364_800,
            },
        ];
    }

    public IntegrationStatus PromeRotationStatus { get; set; } = IntegrationStatus.Available("PromeRotation", false, "1.4.2", "已连接 · 当前循环 Prome-DRK");
    public IntegrationStatus LifestreamStatus { get; set; } = IntegrationStatus.Available("Lifestream", false, "2.5.1", "IPC 已连接");
    public IntegrationStatus AutoRetainerStatus { get; set; } = IntegrationStatus.Unavailable("AutoRetainer", "未安装或未启用");
    public Ruri.Ui.Policy.CosmicUiStatus? CosmicStatus { get; set; } = new(
        false,
        false,
        "空闲",
        null,
        [
            new("vnavmesh", "寻路（采集、钓鱼、Hub 活动）", true, true),
            new("Stylist", "练级/研究交付后重新装备工具", false, false),
            new("TextAdvance", "接/放弃任务时自动暂停", false, true),
            new("YesAlready", "接/放弃任务时自动暂停", false, false),
        ]);
    public Task ProbeExternalIntegrationsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public OrchestrationResult? LastOrderResult { get; set; }
    public OrderExecutionMetricsSnapshot OrderMetrics { get; set; }
    public IOperationModeRunnerRegistry OperationModeRunners { get; } = new FakeModeRegistry();

    public Task<PreparedOrderStrategy> PrepareOrderStrategyAsync(
        string json,
        InventorySnapshot? inventory = null,
        CancellationToken cancellationToken = default,
        bool forceMarketRefresh = false,
        bool allowStaleQuotes = true)
        => Task.FromResult(new PreparedOrderStrategy(SampleStrategy(), json, new PurchaseConfirmationSummary()));

    public static MaterialStrategyResult SampleStrategy() => new()
    {
        Success = true,
        Estimate = new StrategyEstimate
        {
            EstimatedGil = 184_600,
            EstimatedDuration = TimeSpan.FromMinutes(23.5),
            PurchaseSteps = 3,
            CraftSteps = 9,
            GatherSteps = 2,
            OldestQuoteAt = DateTimeOffset.UtcNow.AddMinutes(-4),
            HasUnpricedPurchases = true,
        },
    };

    public Task<OperationModeResult> ExecutePreparedOrderStrategyAsync(PreparedOrderStrategy prepared, CancellationToken cancellationToken)
        => Task.FromResult(OperationModeResult.Failed("preview"));

    public Task<OperationModeResult> ExecutePerpetualOrderModeAsync(string json, CancellationToken cancellationToken)
        => Task.FromResult(OperationModeResult.Failed("preview"));

    public QuickProductionStartResult TryStartQuickProduction(
        ItemCatalogEntry? item, int quantity, bool targetInventory, bool hq, bool collectable, uint? preferredRecipeId,
        Func<OrderImport, CancellationToken, Task> execute, OrderSourceIntent sourceIntent = OrderSourceIntent.Automatic, string? fishingPresetName = null)
        => QuickProductionStartResult.Failure("预览模式");

    public DirectPurchaseStartResult TryStartDirectPurchase(ItemCatalogEntry? item, int quantity, bool hq, int maxUnitPrice, Action<ExternalRunResult> completed)
        => DirectPurchaseStartResult.Failure("预览模式");

    public void SaveConfiguration() { }
    public GatheringSettings? GatheringSettings { get; set; } = new();
    public void SaveGatheringSettings(GatheringSettings settings) => GatheringSettings = settings;
    public IReadOnlyList<Ruri.Core.Crafting.CraftingConsumableCandidate>? CraftingConsumableCatalog { get; } =
    [
        new(46253, "椒麻鳗鱼", Ruri.Core.Crafting.CraftingConsumableKind.Food, true, [], 1),
        new(44169, "魔匠药液", Ruri.Core.Crafting.CraftingConsumableKind.Medicine, true, [], 2),
    ];

    public List<LocalPreset> Presets { get; set; } = SamplePresets();
    public void SavePresets() { }

    public List<CraftOutcomeRecord> CraftOutcomes { get; } = [];
    public IReadOnlyList<CraftOutcomeRecord> LoadCraftOutcomes() => CraftOutcomes;
    public void SaveCraftOutcomes(IReadOnlyList<CraftOutcomeRecord> records)
    {
        CraftOutcomes.Clear();
        CraftOutcomes.AddRange(records);
    }

    public IPlayerDeliveryService PlayerDeliveryService { get; } = new FakeDelivery();
    public IRetainerListingService RetainerListingService { get; } = new FakeRetainers();
    public bool AutoTradeConfirmEnabled { get; set; } = true;

    public bool TryStartDelivery(PresetDocument preset, NearbyPlayer target, out string? error)
    {
        error = "预览模式";
        return false;
    }

    public bool TryStartRetainerListing(PresetDocument preset, out string? error)
    {
        error = "预览模式";
        return false;
    }

    public bool TryStartRetainerListing(IReadOnlyList<RetainerListingLine> lines, out string? error)
    {
        error = "预览模式";
        return false;
    }

    private static List<LocalPreset> SamplePresets()
    {
        static OrderImport Order(ItemCatalogEntry item, int quantity, bool hq = false, bool collectable = false, OrderSourceIntent source = OrderSourceIntent.Automatic)
            => new() { Name = item.Name, ItemId = item.ItemId, Quantity = quantity, Hq = hq, Collectable = collectable, SourceIntent = source };

        return
        [
            new PresetDocument
            {
                Id = "preset-a", Name = "锻铁日常补货", Tag = "日常", Description = "每天补满锻铁常用中间素材，配合交易板最低价采购研磨剂。",
                Orders = [Order(SampleData.Hammer, 3, hq: true), Order(SampleData.Ingot, 12, hq: true), Order(SampleData.Lumber, 6), Order(SampleData.Abrasive, 6, source: OrderSourceIntent.Purchase)],
            },
            new PresetDocument
            {
                Id = "preset-b", Name = "雕金三件套", Tag = "装备", Description = "采集 / 制作 / 战斗饰品各一件。",
                Orders = [Order(SampleData.Ring, 1, hq: true), Order(SampleData.Ring2, 1, hq: true), Order(SampleData.Ring3, 1, hq: true)],
            },
            new PresetDocument
            {
                Id = "preset-c", Name = "收藏品采集", Tag = "收藏品", Description = "黑星石收藏品与黄金鳟鱼。",
                Orders = [Order(SampleData.CollectableOre, 18, collectable: true, source: OrderSourceIntent.Gather), Order(SampleData.Trout, 10, source: OrderSourceIntent.Fisher)],
            },
            new PresetDocument
            {
                Id = "preset-d", Name = "药水周常", Tag = string.Empty, Description = string.Empty,
                Orders = [Order(SampleData.Potion, 30, hq: true), Order(SampleData.Cloth, 4), Order(SampleData.Cluster, 99), Order(SampleData.Log, 24), Order(SampleData.Ore, 40), Order(SampleData.Shard, 20), Order(SampleData.Lumber, 8), Order(SampleData.Ingot, 8)],
            },
        ];
    }
}
