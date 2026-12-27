using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Fete;

/// <summary>The five 天穹同庆 mini games (special FATEs 1712–1716, territory 886).</summary>
public enum FeteGame
{
    None,
    Emote,
    Doll,
    Yak,
    LuckyDoll,
    Gifts,
}

/// <summary>Which recipients a gift pile is for (1716).</summary>
public enum GiftKind
{
    None,
    Artisan,
    Merchant,
    Child,
}

/// <summary>An object in sight: an EObj (by DataId) or a battle NPC (by BNpcName id).</summary>
public sealed record FeteObject(ulong GameObjectId, uint DataId, uint NameId, bool BattleNpc, Vector3 Position, bool Targetable);

/// <summary>What the runner knows each tick.</summary>
public sealed record FeteView(
    FeteGame Game,
    IReadOnlyList<FeteObject> Objects,
    Vector3 Player,
    int EventItems,
    bool HoldingDoll,
    GiftKind HeldGift);

public enum FeteActionKind
{
    /// <summary>Nothing to do right now (waiting for a respawn, a status, the next round).</summary>
    Wait,

    /// <summary>Walk to the target and interact with it.</summary>
    Interact,

    /// <summary>Use 以太剃刀 (Action 24280, range 25 y) on the target.</summary>
    Razor,
}

public sealed record FeteStep(FeteActionKind Kind, FeteObject? Target, string Why);

/// <summary>
/// Picks the next move in a fête mini game from what is in sight. IDs from the CN sheets
/// (Fate, EObjName, BNpcName, EventItem, Action). Pure logic; the
/// runner executes the step and keeps the holding state.
/// </summary>
public static class FetePlanner
{
    public const uint Territory = 886;
    /// <summary>On the player after 参加 (seen live 2026-11-24).</summary>
    public const uint TakingPartStatus = 2577;

    public const uint RazorAction = 24280;
    public const float RazorRange = 25f;

    // EObj
    public const uint DollMaterials = 2011601;
    public const uint Doll = 2011527;
    public const uint Cart = 2011525;
    public const uint YakHair = 2011602;
    public const uint GiftBox = 2011528;
    public const uint ArtisanGifts = 2011529;
    public const uint MerchantGifts = 2011675;
    public const uint ChildGifts = 2011676;

    // BNpcName
    public const uint Moogle = 10080;
    public const uint Chocobo = 10081;
    public const uint Porxie = 10082;
    public const uint Yak = 11214;
    public static readonly uint[] ArtisanNpcs = [10086, 10087];
    public static readonly uint[] MerchantNpcs = [10089, 10090];
    public static readonly uint[] ChildNpcs = [10092, 10093];

    // EventItem
    public const uint YakHairItem = 2003081;
    public const uint LuckyDollItem = 2003082;

    public static FeteGame GameForFate(uint fateId) => fateId switch
    {
        1712 => FeteGame.Emote,
        1713 => FeteGame.Doll,
        1714 => FeteGame.Yak,
        1715 => FeteGame.LuckyDoll,
        1716 => FeteGame.Gifts,
        _ => FeteGame.None,
    };

    /// <summary>Points for a gold medal (guides; silver / bronze thresholds unknown).</summary>
    public static int GoldScore(FeteGame game) => game switch
    {
        FeteGame.Emote => 6,
        FeteGame.Doll => 3,
        FeteGame.Yak => 4,
        FeteGame.LuckyDoll => 4,
        FeteGame.Gifts => 6,
        _ => 0,
    };

    public static string Name(FeteGame game) => game switch
    {
        FeteGame.Emote => "一起享受庆典吧",
        FeteGame.Doll => "组装玩偶",
        FeteGame.Yak => "剃牦牛毛",
        FeteGame.LuckyDoll => "收集玩偶",
        FeteGame.Gifts => "分发礼物",
        _ => "无",
    };

    public static GiftKind KindOfPile(uint dataId) => dataId switch
    {
        ArtisanGifts => GiftKind.Artisan,
        MerchantGifts => GiftKind.Merchant,
        ChildGifts => GiftKind.Child,
        _ => GiftKind.None,
    };

    public static IReadOnlyList<uint> RecipientsFor(GiftKind kind) => kind switch
    {
        GiftKind.Artisan => ArtisanNpcs,
        GiftKind.Merchant => MerchantNpcs,
        GiftKind.Child => ChildNpcs,
        _ => [],
    };

    /// <summary>Every object id the runner should look for in a game.</summary>
    public static (IReadOnlyCollection<uint> EObjs, IReadOnlyCollection<uint> BNpcs) Watched(FeteGame game) => game switch
    {
        FeteGame.Emote => ([], [Moogle, Chocobo, Porxie]),
        FeteGame.Doll => ([DollMaterials, Doll, Cart], []),
        FeteGame.Yak => ([YakHair], [Yak, Chocobo]),
        FeteGame.LuckyDoll => ([GiftBox], [Porxie]),
        FeteGame.Gifts => ([ArtisanGifts, MerchantGifts, ChildGifts], [.. ArtisanNpcs, .. MerchantNpcs, .. ChildNpcs]),
        _ => ([], []),
    };

    public static FeteStep Next(FeteView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        switch (view.Game)
        {
            case FeteGame.Doll:
                if (view.HoldingDoll)
                    return Go(view, Nearest(view, Cart, false), "把玩偶放进货车");
                if (Nearest(view, Doll, false) is { } doll && Vector3.Distance(doll.Position, view.Player) <= 15f)
                    return new FeteStep(FeteActionKind.Interact, doll, "拿起玩偶");
                return Go(view, Nearest(view, DollMaterials, false), "用素材组装玩偶");
            case FeteGame.Yak:
                if (view.EventItems >= 3)
                    return Go(view, Nearest(view, Chocobo, true), "把牦牛毛交给蓬松陆行鸟");
                if (Nearest(view, YakHair, false) is { } hair)
                    return new FeteStep(FeteActionKind.Interact, hair, "捡牦牛毛");
                return Nearest(view, Yak, true) is { } yak
                    ? new FeteStep(FeteActionKind.Razor, yak, "用以太剃刀剃牦牛")
                    : new FeteStep(FeteActionKind.Wait, null, "附近没有牦牛");
            case FeteGame.LuckyDoll:
                if (view.EventItems >= 1)
                    return Go(view, Nearest(view, Porxie, true), "把幸运玩偶交给转圈波奇");
                return Go(view, Nearest(view, GiftBox, false), "开礼物箱");
            case FeteGame.Gifts:
                if (view.HeldGift != GiftKind.None)
                    return Go(view, NearestOf(view, RecipientsFor(view.HeldGift), true), "把礼物交给对应的人");
                var pile = view.Objects.Where(o => !o.BattleNpc && o.Targetable && KindOfPile(o.DataId) != GiftKind.None)
                    .OrderBy(o => Vector3.Distance(o.Position, view.Player)).FirstOrDefault();
                return Go(view, pile, "拿现在能拿的礼物");
            case FeteGame.Emote:
                return new FeteStep(FeteActionKind.Wait, null, "表情小游戏：只记录数据");
            default:
                return new FeteStep(FeteActionKind.Wait, null, "没有进行中的庆典");
        }
    }

    private static FeteStep Go(FeteView view, FeteObject? target, string why)
        => target is null ? new FeteStep(FeteActionKind.Wait, null, why + "：找不到目标") : new FeteStep(FeteActionKind.Interact, target, why);

    private static FeteObject? Nearest(FeteView view, uint id, bool battleNpc)
        => NearestOf(view, [id], battleNpc);

    private static FeteObject? NearestOf(FeteView view, IReadOnlyCollection<uint> ids, bool battleNpc)
        => view.Objects
            .Where(o => o.Targetable && o.BattleNpc == battleNpc && ids.Contains(battleNpc ? o.NameId : o.DataId))
            .OrderBy(o => Vector3.Distance(o.Position, view.Player))
            .FirstOrDefault();
}
