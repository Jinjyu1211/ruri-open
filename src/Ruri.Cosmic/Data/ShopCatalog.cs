namespace Ruri.Cosmic.Data;

public enum ShopKind : byte
{
    Gear,
    Material,
}

public sealed record ShopItem(uint ItemId, int Price, ShopKind Kind, int Index);

/// <summary>
/// Cosmocredit shop catalogue (prices and gear-shop row indices are game facts from the spec,
/// Pending Manual Validation; names come from the client Item sheet at runtime).
/// </summary>
public static class ShopCatalog
{
    public static readonly IReadOnlyList<ShopItem> Gear =
    [
        new(47929, 8400, ShopKind.Gear, 14), new(47930, 4800, ShopKind.Gear, 15), new(47931, 7200, ShopKind.Gear, 16),
        new(47932, 4800, ShopKind.Gear, 17), new(47279, 4800, ShopKind.Gear, 21), new(47280, 8400, ShopKind.Gear, 22),
        new(47281, 4800, ShopKind.Gear, 23), new(47282, 7200, ShopKind.Gear, 24), new(47283, 4800, ShopKind.Gear, 25),
        new(50303, 4800, ShopKind.Gear, 31), new(50304, 8400, ShopKind.Gear, 32), new(50305, 4800, ShopKind.Gear, 33),
        new(50306, 7200, ShopKind.Gear, 34), new(50307, 4800, ShopKind.Gear, 35), new(52418, 4800, ShopKind.Gear, 37),
        new(52419, 8400, ShopKind.Gear, 38), new(52420, 4800, ShopKind.Gear, 39), new(52421, 7200, ShopKind.Gear, 40),
        new(52423, 7200, ShopKind.Gear, 41), new(52422, 4800, ShopKind.Gear, 42), new(46825, 29000, ShopKind.Gear, 0),
        new(50445, 20000, ShopKind.Gear, 1), new(50446, 20000, ShopKind.Gear, 2), new(52271, 20000, ShopKind.Gear, 3),
        new(52272, 20000, ShopKind.Gear, 4), new(48091, 6000, ShopKind.Gear, 5), new(46768, 6000, ShopKind.Gear, 6),
        new(50019, 6000, ShopKind.Gear, 7), new(51996, 6000, ShopKind.Gear, 8), new(46816, 4000, ShopKind.Gear, 9),
        new(46817, 6000, ShopKind.Gear, 10), new(49787, 4000, ShopKind.Gear, 11), new(52041, 4000, ShopKind.Gear, 12),
        new(47985, 9600, ShopKind.Gear, 13), new(48153, 6000, ShopKind.Gear, 18), new(46838, 3000, ShopKind.Gear, 19),
        new(46839, 3000, ShopKind.Gear, 20), new(48211, 6000, ShopKind.Gear, 26), new(48213, 6000, ShopKind.Gear, 27),
        new(46156, 6000, ShopKind.Gear, 28), new(49836, 4000, ShopKind.Gear, 29), new(49837, 4000, ShopKind.Gear, 30),
        new(48732, 3000, ShopKind.Gear, 36), new(48735, 3000, ShopKind.Gear, 43), new(46176, 3000, ShopKind.Gear, 44),
        new(46177, 3000, ShopKind.Gear, 45), new(49870, 3000, ShopKind.Gear, 46), new(49871, 3000, ShopKind.Gear, 47),
        new(49872, 3000, ShopKind.Gear, 48), new(51280, 3000, ShopKind.Gear, 49), new(51281, 3000, ShopKind.Gear, 50),
    ];

    public static readonly IReadOnlyList<ShopItem> Material =
    [
        new(12669, 40, ShopKind.Material, -1), new(45993, 30, ShopKind.Material, -1), new(45994, 30, ShopKind.Material, -1),
        new(45990, 30, ShopKind.Material, -1), new(45991, 30, ShopKind.Material, -1), new(45992, 30, ShopKind.Material, -1),
        new(46252, 1000, ShopKind.Material, -1), new(44035, 200, ShopKind.Material, -1), new(44036, 400, ShopKind.Material, -1),
        new(44037, 400, ShopKind.Material, -1), new(44038, 400, ShopKind.Material, -1), new(46246, 600, ShopKind.Material, -1),
        new(44848, 250, ShopKind.Material, -1), new(28724, 30, ShopKind.Material, -1), new(49121, 60, ShopKind.Material, -1),
        new(43856, 10, ShopKind.Material, -1), new(43859, 10, ShopKind.Material, -1), new(43857, 10, ShopKind.Material, -1),
        new(43855, 100, ShopKind.Material, -1), new(52255, 600, ShopKind.Material, -1), new(52256, 600, ShopKind.Material, -1),
        new(41762, 450, ShopKind.Material, -1), new(41775, 900, ShopKind.Material, -1), new(41763, 450, ShopKind.Material, -1),
        new(41776, 900, ShopKind.Material, -1), new(41764, 450, ShopKind.Material, -1), new(41777, 900, ShopKind.Material, -1),
        new(41765, 450, ShopKind.Material, -1), new(41778, 900, ShopKind.Material, -1), new(41766, 450, ShopKind.Material, -1),
        new(41779, 900, ShopKind.Material, -1), new(41767, 450, ShopKind.Material, -1), new(41780, 900, ShopKind.Material, -1),
        new(43854, 10, ShopKind.Material, -1), new(43858, 10, ShopKind.Material, -1),
    ];

    private static readonly Dictionary<uint, ShopItem> ById = Gear.Concat(Material).ToDictionary(i => i.ItemId);

    public static ShopItem? Find(uint itemId) => ById.TryGetValue(itemId, out var i) ? i : null;

    public static int Price(uint itemId) => Find(itemId)?.Price ?? 0;

    /// <summary>Lottery prize items seen on the wheels, by category (game facts; names from Lumina).</summary>
    public static readonly IReadOnlyList<(string Category, uint[] Items)> LotteryPrizes =
    [
        ("坐骑", [44505, 47973, 50441, 52267]),
        ("情感动作", [44509, 46795]),
        ("时装", [47937, 47095, 50828, 52605]),
        ("宠物", [47966, 46782, 50323, 52275]),
        ("配饰", [48154, 48160, 46840, 50458, 50455, 52449]),
        ("乐谱", [48210, 48220, 48221, 46155, 50803, 52359, 52648]),
        ("家具", [23892, 48733, 48734, 48136, 32215, 46175, 46174, 46173, 49849, 49850, 51277, 51279, 51278]),
        ("染剂", [52255, 52256]),
        ("魔晶石", [41762, 41763, 41764, 41765, 41766, 41767, 41775, 41776, 41777, 41778, 41779, 41780]),
        ("其他", [43943, 43944, 28724, 6141, 48158, 50450]),
    ];
}
