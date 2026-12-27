using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Catalog;

/// <summary>Equipment slot as the gear set sees it (both rings share <see cref="Ring"/>).</summary>
public enum GearSlot
{
    Unknown,
    MainHand,
    OffHand,
    Head,
    Body,
    Hands,
    Legs,
    Feet,
    Ears,
    Neck,
    Wrists,
    Ring,
}

public enum GearAcquisitionKind
{
    Craft,
    Vendor,
    Exchange,
    Other,
}

/// <summary>A stat line; <see cref="Hq"/> already includes the HQ bonus (equals Nq when none).</summary>
public sealed record GearStat(uint BaseParamId, string Name, int Nq, int Hq);

/// <summary>One way to obtain a gear piece (from the bundled Garland snapshot).</summary>
public sealed record GearAcquisition
{
    public required GearAcquisitionKind Kind { get; init; }

    /// <summary>Recipe job abbreviation (Craft), NPC name (Vendor/Exchange), or free text.</summary>
    public string Detail { get; init; } = string.Empty;

    public uint NpcId { get; init; }
    public string TerritoryName { get; init; } = string.Empty;
    public float MapX { get; init; }
    public float MapY { get; init; }
    public uint CostItemId { get; init; }
    public string CostItemName { get; init; } = string.Empty;
    public uint Cost { get; init; }

    /// <summary>Recipe level / crafter job level for Craft.</summary>
    public int Level { get; init; }
}

/// <summary>A Disciple of the Hand / Land equipment piece, for stat totals and auto-equip.</summary>
public sealed record CrafterGearItem
{
    public required uint ItemId { get; init; }
    public string Name { get; init; } = string.Empty;
    public GearSlot Slot { get; init; }
    public int EquipLevel { get; init; }
    public int ItemLevel { get; init; }

    /// <summary>ClassJob ids (8 CRP … 15 CUL, 16 MIN, 17 BTN, 18 FSH) that can equip it.</summary>
    public IReadOnlyList<uint> ClassJobIds { get; init; } = [];

    public IReadOnlyList<GearStat> Stats { get; init; } = [];
    public bool CanBeHq { get; init; }
    public int MateriaSlots { get; init; }
    public bool AdvancedMelding { get; init; }
    public bool IsUnique { get; init; }
    public IReadOnlyList<GearAcquisition> Sources { get; init; } = [];

    public const uint CraftsmanshipId = 70;
    public const uint ControlId = 71;
    public const uint CpId = 11;
    public const uint GatheringId = 72;
    public const uint PerceptionId = 73;
    public const uint GpId = 10;

    public int GetStat(uint baseParamId, bool hq)
        => Stats.Where(stat => stat.BaseParamId == baseParamId).Sum(stat => hq && CanBeHq ? stat.Hq : stat.Nq);

    public bool CanEquip(uint classJobId) => ClassJobIds.Contains(classJobId);
}

public interface ICrafterGearCatalog
{
    bool IsInitialized { get; }

    IReadOnlyList<CrafterGearItem> All { get; }

    CrafterGearItem? Get(uint itemId);
}

public sealed class CrafterGearCatalog : ICrafterGearCatalog
{
    public static CrafterGearCatalog Empty { get; } = new([]);

    private readonly Dictionary<uint, CrafterGearItem> _byId;

    public CrafterGearCatalog(IEnumerable<CrafterGearItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        All = items
            .GroupBy(static item => item.ItemId)
            .Select(static group => group.First())
            .OrderBy(static item => item.ItemId)
            .ToArray();
        _byId = All.ToDictionary(static item => item.ItemId);
        IsInitialized = true;
    }

    public bool IsInitialized { get; }

    public IReadOnlyList<CrafterGearItem> All { get; }

    public CrafterGearItem? Get(uint itemId) => _byId.GetValueOrDefault(itemId);

    /// <summary>Gear the job can wear in one slot, best first by the given stat score.</summary>
    public IReadOnlyList<CrafterGearItem> ForJob(uint classJobId, int jobLevel, GearSlot slot)
        => All.Where(item => item.Slot == slot && item.EquipLevel <= jobLevel && item.CanEquip(classJobId))
            .OrderByDescending(static item => item.ItemLevel)
            .ToArray();

    /// <summary>
    /// Client stats are authoritative; the snapshot supplies acquisition sources by item id.
    /// Snapshot-only items (not in this client) are dropped.
    /// </summary>
    public static CrafterGearCatalog Merge(
        IEnumerable<CrafterGearItem> client,
        IReadOnlyDictionary<uint, IReadOnlyList<GearAcquisition>> sources)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(sources);
        return new CrafterGearCatalog(client.Select(item
            => sources.TryGetValue(item.ItemId, out var found) && found.Count > 0
                ? item with { Sources = found }
                : item));
    }
}

/// <summary>Published by the game-data load; empty until then.</summary>
public sealed class DeferredCrafterGearCatalog : ICrafterGearCatalog
{
    private volatile CrafterGearCatalog? _current;

    public bool IsInitialized => _current is not null;

    public IReadOnlyList<CrafterGearItem> All => _current?.All ?? [];

    public CrafterGearCatalog? Current => _current;

    public void Publish(CrafterGearCatalog catalog) => _current = catalog ?? throw new ArgumentNullException(nameof(catalog));

    public CrafterGearItem? Get(uint itemId) => _current?.Get(itemId);
}
