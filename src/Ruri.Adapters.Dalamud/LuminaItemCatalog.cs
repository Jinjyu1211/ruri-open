using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Dalamud.Plugin.Services;
using Ruri.Core.Catalog;
using Ruri.Core.Interfaces;
using Lumina.Excel.Sheets;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Immutable CN-client item index for the graphical order editor.
/// </summary>
public sealed class LuminaItemCatalog : IItemCatalog, IMaterialSourceClassifier
{
    private readonly IDataManager _dataManager;
    private readonly IRecipeProvider _recipes;
    private IReadOnlyDictionary<uint, ItemCatalogEntry> _byId
        = new Dictionary<uint, ItemCatalogEntry>();
    private ItemCatalogEntry[] _entries = [];
    private volatile bool _initialized;

    public LuminaItemCatalog(IDataManager dataManager, IRecipeProvider recipes)
    {
        _dataManager = dataManager;
        _recipes = recipes;
    }

    public bool IsInitialized => _initialized;

    public void InitializeFromLumina(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_initialized)
            return;

        var itemSheet = _dataManager.GetExcelSheet<Item>()
            ?? throw new InvalidOperationException("读不到游戏物品数据表（Item）。");
        var gatheringSheet = _dataManager.GetExcelSheet<GatheringItem>()
            ?? throw new InvalidOperationException("读不到游戏采集物数据表（GatheringItem）。");
        var fishSheet = _dataManager.GetExcelSheet<FishParameter>()
            ?? throw new InvalidOperationException("读不到游戏鱼类数据表（FishParameter）。");
        var spearfishingSheet = _dataManager.GetExcelSheet<SpearfishingItem>()
            ?? throw new InvalidOperationException("读不到游戏刺鱼数据表（SpearfishingItem）。");

        // Shards, crystals and clusters (items 2-19) drop from almost every node; gathering
        // them on purpose is a waste of a trip, so they are bought or taken from the bag.
        var gatherableIds = gatheringSheet
            .Where(static row => row.Item.RowId is > 19 and < 1_000_000)
            .Select(static row => row.Item.RowId)
            .ToHashSet();
        var fishIds = fishSheet
            .Where(static row => row.Item.RowId is > 0 and < 1_000_000)
            .Select(static row => row.Item.RowId)
            .Concat(spearfishingSheet
                .Where(static row => row.Item.RowId is > 0 and < 1_000_000)
                .Select(static row => row.Item.RowId))
            .ToHashSet();

        var entries = new List<ItemCatalogEntry>();
        foreach (var row in itemSheet)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.RowId == 0 || row.Name.IsEmpty)
                continue;

            var name = row.Name.ExtractText().Trim();
            if (name.Length == 0)
                continue;

            entries.Add(new ItemCatalogEntry(
                row.RowId,
                name,
                row.Icon,
                _recipes.HasRecipe(row.RowId),
                gatherableIds.Contains(row.RowId) || fishIds.Contains(row.RowId),
                fishIds.Contains(row.RowId),
                row.AlwaysCollectable));
        }

        entries.Sort(static (left, right) =>
        {
            var byName = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return byName != 0 ? byName : left.ItemId.CompareTo(right.ItemId);
        });

        cancellationToken.ThrowIfCancellationRequested();
        _entries = entries.ToArray();
        _byId = _entries.ToDictionary(static entry => entry.ItemId);
        _initialized = true;
    }

    public ItemCatalogEntry? Find(uint itemId)
        => _byId.TryGetValue(itemId, out var entry) ? entry : null;

    public Core.Models.MaterialSourceType Classify(uint itemId)
        => Find(itemId)?.IsGatherable == true
            ? Core.Models.MaterialSourceType.Gather
            : Core.Models.MaterialSourceType.Unsupported;

    public GatheringSourceKind ClassifyGathering(uint itemId)
    {
        var item = Find(itemId);
        return item?.IsFish == true
            ? GatheringSourceKind.Fisher
            : item?.IsGatherable == true
                ? GatheringSourceKind.Land
                : GatheringSourceKind.None;
    }

    public bool IsCollectableGathering(uint itemId)
    {
        var item = Find(itemId);
        return item is { IsCollectable: true, IsGatherable: true };
    }

    public IReadOnlyList<ItemCatalogEntry> Search(string query, int limit = 50)
    {
        if (!_initialized)
            return Array.Empty<ItemCatalogEntry>();

        return ItemCatalogSearch.Search(_entries, query, limit);
    }
}
