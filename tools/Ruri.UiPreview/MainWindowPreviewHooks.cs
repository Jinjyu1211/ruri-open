using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Ruri.Core.Market;
using Ruri.Models;
using Ruri.Planning;
using Ruri.UiPreview.Fakes;

namespace Ruri.Windows;

// Harness-only partial: seeds private UI state so each screenshot shows a meaningful
// scene. Never compiled into the plugin.
public sealed partial class MainWindow
{
    internal void PreviewProfitFocus(uint itemId, bool hq) => _profitFocus = (itemId, hq);

    internal void PreviewNavigate(int navTab, int workspaceTab = 0, int settingsTab = 0, int diagnosticsTab = 0)
    {
        _selectedNavTab = navTab;
        _workspaceTab = workspaceTab;
        _settingsSection = Ruri.Ui.Policy.SettingsSections.FromIndex(settingsTab);
        _diagnosticsTab = diagnosticsTab;
    }

    /// <summary>总汇: changelog or the tiles, with a search; seen = the dot is gone.</summary>
    internal void PreviewOverview(bool changelog = false, string query = "", bool seen = true)
    {
        _selectedNavTab = NavOverview;
        _overviewTab = changelog ? OverviewChangelog : OverviewFeatures;
        _featureQuery = query;
        _featureResults = Ruri.Ui.Policy.FeatureCatalog.Search(query);
        if (seen)
            _configuration.ChangelogSeen = Ruri.Ui.Policy.Changelog.Stamp(Ruri.Ui.Policy.Changelog.Entries, PluginVersion);
    }

    /// <summary>Follows a tile like a click does.</summary>
    internal void PreviewFeature(string id) => OpenFeature(Ruri.Ui.Policy.FeatureCatalog.Find(id)!);

    internal void PreviewProgressionResult(string operation, string text) => SetProgressionResult(operation, text);

    internal void PreviewRepriceItem(uint itemId) => _configuration.RepriceItemId = itemId;

    internal void PreviewQuests(string query)
    {
        _selectedNavTab = NavQuests;
        _questQuery = query;
        _questSearch = new Ruri.Ui.Policy.DebouncedSearch<Ruri.Core.Quests.QuestListing>(
            _host.Quests!.Index!.Search, QuestSearchLimit, TimeSpan.Zero, static work => work());
        _questSearch.Request(query, DateTimeOffset.UtcNow);
    }

    internal void PreviewConsumableSetup() => RequestConsumableSetup(static () => { });

    internal void PreviewSetMode(Ruri.Core.Modes.OperationMode mode) => _configuration.OperationMode = mode;

    internal void PreviewSelectItem(ItemCatalogEntry item, string? searchQuery = null)
    {
        SelectItem(item);
        _newQuantity = 3;
        _newHq = true;
        _inventorySnapshot = SampleData.Inventory();
        _inventoryVersion++;
        if (searchQuery is not null)
        {
            _itemSearch = searchQuery;
            SetSearchResults(_itemCatalog.Search(searchQuery, 50));
            _searchHighlight = _searchResults.ToList().FindIndex(entry => entry.ItemId == item.ItemId);
        }
    }

    internal void PreviewSearchOnly(string query)
    {
        _itemSearch = query;
        SetSearchResults(_itemCatalog.Search(query, 50));
    }

    internal void PreviewSeedOrders(bool checkedPlan, bool blocked = false)
    {
        _orders.Clear();
        _orders.Add(Draft(SampleData.Hammer, 3, hq: true));
        _orders.Add(Draft(SampleData.Ingot, 12, hq: true));
        _orders.Add(Draft(SampleData.Lumber, 6, skip: true));
        _orders.Add(Draft(SampleData.Abrasive, 6, source: OrderSourceIntent.Purchase));
        _orders.Add(Draft(SampleData.CollectableOre, 18, collectable: true, source: OrderSourceIntent.Gather));
        RebuildJson();
        _strategyResult = FakeHost.SampleStrategy();
        if (checkedPlan)
            _lastResult = SamplePlanResult(blocked);
        _statusMessage = checkedPlan
            ? blocked ? "计划检查失败：钛铜矿 缺少 24 个且没有可用采集路线。" : "计划检查完成：9 个步骤。"
            : "已添加 钛铜锭 x12。";
    }

    internal void PreviewSetStatus(string message) => _statusMessage = message;

    internal void PreviewSelectCraftOutcome(int outcomeIndex, int stepIndex = -1)
    {
        EnsureCraftOutcomesLoaded();
        _craftOutcomeSelected = outcomeIndex;
        _craftOutcomeStepSelected = stepIndex;
    }

    internal void PreviewFoldCraftOutcomeSections(bool expanded)
    {
        foreach (var key in _craftOutcomeSections.Keys.ToArray())
            _craftOutcomeSections[key] = expanded;
    }

    internal void PreviewPurchaseConfirmation()
    {
        var items = new[]
        {
            new PurchaseConfirmationItem { ItemId = SampleData.Abrasive.ItemId, Quantity = 6, Source = MaterialSourceType.MarketBoard, MaxUnitPrice = 1_200, MarketWorldName = "宇宙和音" },
            new PurchaseConfirmationItem { ItemId = SampleData.Cluster.ItemId, Quantity = 99, Source = MaterialSourceType.MarketBoard, MaxUnitPrice = 0, MarketWorldName = "紫水栈桥" },
            new PurchaseConfirmationItem { ItemId = SampleData.Ingot.ItemId, Quantity = 4, RequireHq = true, Source = MaterialSourceType.MarketBoard, MaxUnitPrice = 8_500, MarketWorldName = "神意之地" },
            new PurchaseConfirmationItem { ItemId = SampleData.Shard.ItemId, Quantity = 20, Source = MaterialSourceType.Vendor },
        };
        var prepared = new global::Ruri.PreparedOrderStrategy(FakeHost.SampleStrategy(), _orderJson, new PurchaseConfirmationSummary { Items = items });
        QueuePurchaseConfirmation(new PendingPurchaseExecution(Core.Modes.OperationMode.Orders, ExecutionEntryPoint.ConfiguredMode, _orderJson, prepared));
    }

    internal void PreviewDelivery(bool withTarget = true)
    {
        _deliveryPresetIndex = 0;
        _deliveryPlayers = _host.PlayerDeliveryService.GetNearbyPlayers();
        _deliveryTarget = withTarget ? _deliveryPlayers[0] : null;
        _nextDeliveryPlayerRefreshUtc = DateTime.UtcNow.AddHours(1);
    }

    internal void PreviewRetainerListing(bool withSelection)
    {
        _deliveryMode = DeliveryMode.RetainerListing;
        _listingSourceMode = ListingFromPicker;
        RefreshListingInventory(force: true);
        _nextListingInventoryRefresh = DateTime.UtcNow.AddHours(1);
        _nextRetainerReadinessRefreshUtc = DateTime.UtcNow.AddHours(1);
        _retainerListingStatus = _host.RetainerListingService.ProbeReadiness();
        if (withSelection)
        {
            _listingSelection[Ruri.Core.Models.RetainerListingSelectionPolicy.KeyOf(SampleData.Ingot.ItemId, true, 0)] = 20;
            _listingSelection[Ruri.Core.Models.RetainerListingSelectionPolicy.KeyOf(SampleData.CollectableOre.ItemId, false, 101)] = 240;
        }
    }

    internal void PreviewPresets(int selected, bool editor = false)
    {
        _selectedPresetIndex = selected;
        if (editor)
        {
            _presetLibraryView = PresetLibraryView.Editor;
            _presetBrowseOnly = false;
        }
    }

    internal void PreviewSolve()
    {
        if (_selectedItem is null || BuildPreviewCraft(_selectedItem) is not { } craft)
            return;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        _solverResult = _solverRouter
            .SolveAsync(context, simulator.CreateInitial(0), SolverOptions.ForUi(), default)
            .GetAwaiter()
            .GetResult();
    }

    internal void PreviewEmergency(string reason) => _emergencyStop.Trigger(reason);

    private static OrderDraft Draft(ItemCatalogEntry item, int quantity, bool hq = false, bool collectable = false, bool skip = false, OrderSourceIntent source = OrderSourceIntent.Automatic)
        => new()
        {
            ItemId = item.ItemId,
            Name = item.Name,
            Quantity = quantity,
            Hq = hq,
            Collectable = collectable,
            SkipIfEnough = skip,
            SourceIntent = source,
            PreferredRecipeId = SampleData.Recipes.FirstOrDefault(recipe => recipe.ItemResultId == item.ItemId)?.RecipeId,
        };

    internal static OrchestrationResult SamplePlanResult(bool blocked)
    {
        var steps = new List<PlanStep>
        {
            new() { Type = StepType.Gather, ItemId = SampleData.Ore.ItemId, Quantity = 24, OutputQuantity = 24, Status = blocked ? StepStatus.Failed : StepStatus.Pending, FailureReason = blocked ? "钛铜矿 没有可用的采集路线（GatherBuddyReborn 未返回采集点）。" : null },
            new() { Type = StepType.Purchase, ItemId = SampleData.Abrasive.ItemId, Quantity = 6, OutputQuantity = 6, Status = StepStatus.Pending },
            new() { Type = StepType.SwitchJob, ItemId = SampleData.Ingot.ItemId, Quantity = 1, OutputQuantity = 0, Status = StepStatus.Pending },
            new() { Type = StepType.Craft, ItemId = SampleData.Ingot.ItemId, Quantity = 12, OutputQuantity = 12, Status = StepStatus.Pending },
            new() { Type = StepType.Craft, ItemId = SampleData.Lumber.ItemId, Quantity = 5, OutputQuantity = 5, Status = StepStatus.Pending },
            new() { Type = StepType.Craft, ItemId = SampleData.Hammer.ItemId, Quantity = 3, OutputQuantity = 3, Status = StepStatus.Pending },
            new() { Type = StepType.Gather, ItemId = SampleData.CollectableOre.ItemId, Quantity = 18, OutputQuantity = 18, Status = StepStatus.Deferred },
        };
        return new OrchestrationResult
        {
            Success = !blocked,
            ErrorMessage = blocked ? "计划存在阻塞：钛铜矿 缺少 24 个且没有可用采集路线。" : null,
            Plan = new Plan { Steps = steps },
            Timeline =
            [
                new OrchestrationEvent("导入", true, "5 个订单通过格式校验。"),
                new OrchestrationEvent("库存", true, "读取背包与陆行鸟鞍囊：42 个空位。"),
                new OrchestrationEvent("展开", !blocked, blocked ? "钛铜矿 没有可用来源。" : "生成 7 个步骤。"),
            ],
        };
    }
}
