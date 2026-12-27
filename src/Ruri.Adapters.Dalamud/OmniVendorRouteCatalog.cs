namespace Ruri.Adapters.Dalamud;

internal sealed record OmniVendorRoute(
    uint ItemId,
    string ItemName,
    uint VendorId,
    string VendorName,
    string TerritoryName,
    float MapX,
    float MapY,
    uint CostItemId,
    string CostItemName,
    uint UnitCost);

internal static class OmniVendorRouteCatalog
{
    // Red Maggots are sold by many scrip exchanges. Pinning Tuliyollal prevents Omni from
    // selecting a different copy of the shop and leaving vnavmesh on an unsuitable route.
    private static readonly OmniVendorRoute RedMaggots = new(
        ItemId: 43858,
        ItemName: "红蛆",
        VendorId: 1048386,
        VendorName: "工票交易员",
        TerritoryName: "图莱尤拉",
        MapX: 16.3f,
        MapY: 11.1f,
        CostItemId: 41785,
        CostItemName: "橙色采集工票",
        UnitCost: 5);

    public static OmniVendorRoute? Find(uint itemId)
        => itemId == RedMaggots.ItemId ? RedMaggots : null;
}
