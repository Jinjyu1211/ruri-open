using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Cosmic.Game;

/// <summary>
/// Inventory snapshot that also counts the cosmo pouch (InventoryType 5000/5001), where cosmic
/// mission materials and products live, so ruri's crafting executor can confirm mission crafts.
/// </summary>
public sealed class CosmopouchInventoryProvider : IInventoryProvider
{
    private readonly IInventoryProvider _inner;
    private readonly IFramework _framework;

    public CosmopouchInventoryProvider(IInventoryProvider inner, IFramework framework)
    {
        _inner = inner;
        _framework = framework;
    }

    public InventorySnapshot GetSnapshot()
    {
        var snapshot = _inner.GetSnapshot();
        if (!snapshot.IsAvailable)
            return snapshot;
        Dictionary<uint, (int Total, int Hq)> pouch;
        try
        {
            pouch = _framework.IsInFrameworkUpdateThread
                ? ReadPouch()
                : _framework.RunOnFrameworkThread(ReadPouch).Wait(TimeSpan.FromSeconds(5)) is var done && done ? _lastPouch : [];
        }
        catch
        {
            pouch = [];
        }

        if (pouch.Count == 0)
            return snapshot;
        var items = new Dictionary<uint, (int Total, int Hq)>(snapshot.Items);
        foreach (var (id, count) in pouch)
        {
            items.TryGetValue(id, out var existing);
            items[id] = (existing.Total + count.Total, existing.Hq + count.Hq);
        }

        return snapshot with { Items = items };
    }

    private Dictionary<uint, (int Total, int Hq)> _lastPouch = [];
    private volatile IReadOnlyCollection<uint> _tracked = [];

    /// <summary>
    /// Items of the current craft order. Their counts also use the client's own item count (the one
    /// mission planning uses): on the CN client the pouch containers alone never showed a product
    /// (2026-11-23, every cosmic craft waited out the inventory check).
    /// </summary>
    public void Track(IReadOnlyCollection<uint> itemIds) => _tracked = itemIds;

    private unsafe Dictionary<uint, (int Total, int Hq)> ReadPouch()
    {
        var result = new Dictionary<uint, (int Total, int Hq)>();
        var inventory = InventoryManager.Instance();
        if (inventory != null)
        {
            foreach (var type in new[] { InventoryType.Cosmopouch1, InventoryType.Cosmopouch2 })
            {
                var container = inventory->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded)
                    continue;
                for (var i = 0; i < container->Size; i++)
                {
                    var slot = container->GetInventorySlot(i);
                    if (slot == null || slot->ItemId == 0)
                        continue;
                    var hq = slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) ? slot->Quantity : 0;
                    result.TryGetValue(slot->ItemId, out var c);
                    result[slot->ItemId] = (c.Total + slot->Quantity, c.Hq + hq);
                }
            }
        }

        if (inventory != null)
        {
            foreach (var id in _tracked)
            {
                var hq = inventory->GetInventoryItemCount(id, true, false, false, 0);
                var total = hq + inventory->GetInventoryItemCount(id, false, false, false, 0);
                result.TryGetValue(id, out var c);
                // Items held only in the pouch: mission items never sit in the bags as well.
                if (total > c.Total)
                    result[id] = (total, Math.Max(hq, c.Hq));
            }
        }

        _lastPouch = result;
        return result;
    }
}
