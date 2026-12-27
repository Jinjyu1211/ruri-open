using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Reads what can be listed on the market: the player's bags live, and each retainer's own inventory
/// whenever that retainer is open (the game only loads a retainer's pages while it is active). Retainer
/// inventories are remembered per character in a JSON file so they survive reloads. Built on
/// FFXIVClientStructs inventory/retainer structures; main thread only.
/// </summary>
public sealed class RetainerInventoryTracker : IDisposable
{
    private static readonly TimeSpan CaptureInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(2);

    internal static readonly InventoryType[] PlayerBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    internal static readonly InventoryType[] RetainerPages =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly IFramework _framework;
    private readonly IPlayerState _playerState;
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _log;
    private readonly string _cachePath;
    private readonly object _sync = new();
    private readonly Dictionary<uint, bool> _marketable = [];
    private Dictionary<string, Dictionary<ulong, RetainerInventoryCache>> _byCharacter = new(StringComparer.Ordinal);
    private DateTime _nextCapture;
    private DateTime? _saveDue;
    private bool _disposed;

    public RetainerInventoryTracker(IFramework framework, IPlayerState playerState, IDataManager dataManager, IPluginLog log, string cachePath)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _playerState = playerState ?? throw new ArgumentNullException(nameof(playerState));
        _dataManager = dataManager ?? throw new ArgumentNullException(nameof(dataManager));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _cachePath = cachePath ?? throw new ArgumentNullException(nameof(cachePath));
        Load();
        _framework.Update += OnUpdate;
    }

    /// <summary>Player bags, retainer list and cached retainer inventories for the current character.</summary>
    public unsafe ListingInventoryView ReadView()
    {
        var player = ReadPlayerItems(out var playerAvailable);
        var retainers = new List<RetainerSummary>();
        var manager = RetainerManager.Instance();
        var known = manager != null && manager->IsReady;
        if (known)
        {
            for (uint i = 0; i < manager->GetRetainerCount(); i++)
            {
                var retainer = manager->GetRetainerBySortedIndex(i);
                if (retainer == null || retainer->RetainerId == 0)
                    continue;
                retainers.Add(new RetainerSummary(retainer->RetainerId, retainer->NameString, retainer->MarketItemCount, retainer->Available));
            }
        }

        IReadOnlyList<RetainerInventoryCache> cached;
        lock (_sync)
        {
            cached = _byCharacter.TryGetValue(CharacterKey(), out var map)
                ? map.Values.OrderBy(static c => c.RetainerName, StringComparer.Ordinal).ToArray()
                : Array.Empty<RetainerInventoryCache>();
        }

        return new ListingInventoryView(
            playerAvailable,
            playerAvailable ? null : "背包数据尚未加载。",
            player,
            known,
            retainers,
            cached);
    }

    /// <summary>Cached inventory of one retainer of the current character, if it was ever opened.</summary>
    public RetainerInventoryCache? GetCached(ulong retainerId)
    {
        lock (_sync)
            return _byCharacter.TryGetValue(CharacterKey(), out var map) && map.TryGetValue(retainerId, out var cache) ? cache : null;
    }

    /// <summary>Whether the item can be sold on the market board (tradable and has a search category).</summary>
    public bool IsMarketable(uint itemId)
    {
        if (_marketable.TryGetValue(itemId, out var cached))
            return cached;
        var row = _dataManager.GetExcelSheet<Item>().GetRowOrDefault(itemId);
        var marketable = row is { } item && !item.IsUntradable && item.ItemSearchCategory.RowId != 0;
        _marketable[itemId] = marketable;
        return marketable;
    }

    private unsafe IReadOnlyList<ListableItemStack> ReadPlayerItems(out bool available)
    {
        available = false;
        var manager = InventoryManager.Instance();
        if (manager == null)
            return Array.Empty<ListableItemStack>();
        var result = new List<ListableItemStack>();
        foreach (var type in PlayerBags)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;
            available = true;
            ReadContainer(container, result);
        }

        return result;
    }

    private unsafe void ReadContainer(InventoryContainer* container, List<ListableItemStack> into)
    {
        for (var i = 0; i < container->Size; i++)
        {
            var slot = container->GetInventorySlot(i);
            if (slot == null || slot->ItemId == 0 || slot->Quantity == 0 || slot->IsCollectable())
                continue;
            var itemId = slot->GetBaseItemId();
            into.Add(new ListableItemStack(
                itemId,
                slot->IsHighQuality(),
                checked((int)slot->Quantity),
                IsMarketable(itemId) && IsInstanceSellable(slot)));
        }
    }

    /// <summary>Whether this copy can go on the market board; see <see cref="MarketInstancePolicy"/>.</summary>
    internal static unsafe bool IsInstanceSellable(InventoryItem* slot)
        => MarketInstancePolicy.IsSellable(
            slot->GetSpiritbondOrCollectability(),
            slot->IsCollectable(),
            slot->Flags.HasFlag(InventoryItem.ItemFlags.CompanyCrestApplied),
            slot->GetGlamourId());

    private void OnUpdate(IFramework framework)
    {
        var now = MonotonicClock.UtcNow;
        if (_saveDue is { } due && now >= due)
        {
            _saveDue = null;
            SaveInBackground();
        }

        if (now < _nextCapture)
            return;
        _nextCapture = now + CaptureInterval;
        try
        {
            CaptureActiveRetainer();
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerInventory] Capture failed: {ex.Message}");
        }
    }

    private unsafe void CaptureActiveRetainer()
    {
        var retainers = RetainerManager.Instance();
        var active = retainers == null ? null : retainers->GetActiveRetainer();
        if (active == null || active->RetainerId == 0)
            return;
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return;

        var items = new List<ListableItemStack>();
        foreach (var page in RetainerPages)
        {
            var container = inventory->GetInventoryContainer(page);
            // All pages load together when the retainer opens; a missing page means "not loaded yet".
            if (container == null || !container->IsLoaded)
                return;
            ReadContainer(container, items);
        }

        var key = CharacterKey();
        var snapshot = new RetainerInventoryCache(active->RetainerId, active->NameString, DateTimeOffset.UtcNow, Aggregate(items));
        lock (_sync)
        {
            if (!_byCharacter.TryGetValue(key, out var map))
                _byCharacter[key] = map = [];
            if (map.TryGetValue(snapshot.RetainerId, out var previous)
                && previous.RetainerName == snapshot.RetainerName
                && previous.Items.SequenceEqual(snapshot.Items))
                return;
            map[snapshot.RetainerId] = snapshot;
        }

        _saveDue ??= MonotonicClock.UtcNow + SaveDelay;
    }

    private static IReadOnlyList<ListableItemStack> Aggregate(IEnumerable<ListableItemStack> stacks)
        => stacks
            .GroupBy(static s => (s.ItemId, s.Hq, s.Marketable))
            .Select(static g => new ListableItemStack(g.Key.ItemId, g.Key.Hq, g.Sum(static s => s.Quantity), g.Key.Marketable))
            .OrderBy(static s => s.ItemId)
            .ThenBy(static s => s.Hq)
            .ToArray();

    private string CharacterKey() => _playerState.ContentId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private sealed record CacheFile(Dictionary<string, List<RetainerInventoryCache>> Characters);

    private void Load()
    {
        try
        {
            if (!File.Exists(_cachePath))
                return;
            var file = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(_cachePath), JsonOptions);
            if (file?.Characters is null)
                return;
            _byCharacter = file.Characters.ToDictionary(
                static pair => pair.Key,
                static pair => pair.Value.Where(static c => c is not null && c.RetainerId != 0)
                    .GroupBy(static c => c.RetainerId)
                    .ToDictionary(static g => g.Key, static g => g.Last()),
                StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerInventory] Could not read {_cachePath}: {ex.Message}");
        }
    }

    private void SaveInBackground()
    {
        CacheFile file;
        lock (_sync)
            file = new CacheFile(_byCharacter.ToDictionary(static p => p.Key, static p => p.Value.Values.ToList(), StringComparer.Ordinal));
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
                var temp = _cachePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(file, JsonOptions));
                File.Move(temp, _cachePath, overwrite: true);
            }
            catch (Exception ex)
            {
                _log.Warning($"[RetainerInventory] Could not save {_cachePath}: {ex.Message}");
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _framework.Update -= OnUpdate;
        if (_saveDue is not null)
            SaveInBackground();
    }
}
