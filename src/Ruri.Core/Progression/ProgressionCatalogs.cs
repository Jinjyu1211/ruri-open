using System.Collections.Generic;
using System.Numerics;

namespace Ruri.Core.Progression;

/// <summary>An NPC that opens a shop, with its world position (Level type 8).</summary>
public sealed record ShopNpc(uint NpcId, string Name, uint TerritoryId, string TerritoryName, Vector3 Position);

/// <summary>Everything the scrip / tomestone / collectable / gathering-log features read from the client.</summary>
public sealed record ProgressionCatalogs(
    ExchangeCatalog Exchanges,
    CollectableCatalog Collectables,
    IReadOnlyList<ShopNpc> Appraisers,
    IReadOnlyList<GatheringLogEntry> GatheringLog,
    IReadOnlySet<uint> EarlyRequiredQuests,
    IReadOnlyDictionary<uint, ShopNpc> NpcsById,
    uint CollectablesQuestId)
{
    /// <summary>Every crafting log recipe (static part; completion is read live).</summary>
    public IReadOnlyList<CraftingLogEntry> CraftingLog { get; init; } = [];

    public static ProgressionCatalogs Empty { get; } = new(
        ExchangeCatalog.Empty, CollectableCatalog.Empty, [], [], new HashSet<uint>(), new Dictionary<uint, ShopNpc>(), 0);
}

