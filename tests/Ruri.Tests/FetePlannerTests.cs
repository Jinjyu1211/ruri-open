using System.Linq;
using System.Numerics;
using Ruri.Core.Fete;
using Xunit;

namespace Ruri.Tests;

public sealed class FetePlannerTests
{
    private static FeteObject E(ulong id, uint dataId, float x, bool targetable = true) => new(id, dataId, 0, false, new Vector3(x, 0, 0), targetable);

    private static FeteObject N(ulong id, uint nameId, float x, bool targetable = true) => new(id, 1, nameId, true, new Vector3(x, 0, 0), targetable);

    private static FeteView V(FeteGame game, int items = 0, bool doll = false, GiftKind gift = GiftKind.None, params FeteObject[] objects)
        => new(game, objects, Vector3.Zero, items, doll, gift);

    [Fact]
    public void Fates_MapToGames()
    {
        Assert.Equal(FeteGame.Emote, FetePlanner.GameForFate(1712));
        Assert.Equal(FeteGame.Gifts, FetePlanner.GameForFate(1716));
        Assert.Equal(FeteGame.None, FetePlanner.GameForFate(1711));
        Assert.Equal(3, FetePlanner.GoldScore(FeteGame.Doll));
        Assert.Equal(6, FetePlanner.GoldScore(FeteGame.Gifts));
    }

    [Fact]
    public void Doll_BuildPickUpDeliver()
    {
        var objects = new[] { E(1, FetePlanner.DollMaterials, 10), E(2, FetePlanner.DollMaterials, 5), E(3, FetePlanner.Cart, 30) };
        Assert.Equal(2ul, FetePlanner.Next(V(FeteGame.Doll, objects: objects)).Target!.GameObjectId);
        var withDoll = objects.Append(E(4, FetePlanner.Doll, 6)).ToArray();
        Assert.Equal(4ul, FetePlanner.Next(V(FeteGame.Doll, objects: withDoll)).Target!.GameObjectId);
        Assert.Equal(3ul, FetePlanner.Next(V(FeteGame.Doll, doll: true, objects: withDoll)).Target!.GameObjectId);
        // A doll far away belongs to someone else's box: build our own.
        var far = objects.Append(E(5, FetePlanner.Doll, 40)).ToArray();
        Assert.Equal(2ul, FetePlanner.Next(V(FeteGame.Doll, objects: far)).Target!.GameObjectId);
    }

    [Fact]
    public void Yak_ShaveCollectTurnIn()
    {
        var yak = N(1, FetePlanner.Yak, 20);
        var chocobo = N(2, FetePlanner.Chocobo, 50);
        var step = FetePlanner.Next(V(FeteGame.Yak, objects: [yak, chocobo]));
        Assert.Equal(FeteActionKind.Razor, step.Kind);
        Assert.Equal(1ul, step.Target!.GameObjectId);
        Assert.Equal(3ul, FetePlanner.Next(V(FeteGame.Yak, items: 1, objects: [yak, chocobo, E(3, FetePlanner.YakHair, 22)])).Target!.GameObjectId);
        Assert.Equal(2ul, FetePlanner.Next(V(FeteGame.Yak, items: 3, objects: [yak, chocobo])).Target!.GameObjectId);
        Assert.Equal(FeteActionKind.Wait, FetePlanner.Next(V(FeteGame.Yak, objects: [N(1, FetePlanner.Yak, 20, targetable: false)])).Kind);
    }

    [Fact]
    public void LuckyDoll_OpenBoxesThenDeliver()
    {
        var objects = new[] { E(1, FetePlanner.GiftBox, 10), E(2, FetePlanner.GiftBox, 4, targetable: false), N(3, FetePlanner.Porxie, 30) };
        Assert.Equal(1ul, FetePlanner.Next(V(FeteGame.LuckyDoll, objects: objects)).Target!.GameObjectId);
        Assert.Equal(3ul, FetePlanner.Next(V(FeteGame.LuckyDoll, items: 1, objects: objects)).Target!.GameObjectId);
    }

    [Fact]
    public void Gifts_TakeTheActivePileAndDeliverToTheRightPeople()
    {
        var objects = new[]
        {
            E(1, FetePlanner.ArtisanGifts, 5, targetable: false), E(2, FetePlanner.MerchantGifts, 15),
            N(3, FetePlanner.ArtisanNpcs[0], 8), N(4, FetePlanner.MerchantNpcs[1], 20), N(5, FetePlanner.MerchantNpcs[0], 40),
        };
        var take = FetePlanner.Next(V(FeteGame.Gifts, objects: objects));
        Assert.Equal(2ul, take.Target!.GameObjectId);
        Assert.Equal(GiftKind.Merchant, FetePlanner.KindOfPile(take.Target.DataId));
        Assert.Equal(4ul, FetePlanner.Next(V(FeteGame.Gifts, gift: GiftKind.Merchant, objects: objects)).Target!.GameObjectId);
        Assert.Equal(FeteActionKind.Wait, FetePlanner.Next(V(FeteGame.Gifts, gift: GiftKind.Child, objects: objects)).Kind);
    }

    [Fact]
    public void Emote_OnlyRecords()
        => Assert.Equal(FeteActionKind.Wait, FetePlanner.Next(V(FeteGame.Emote, objects: [N(1, FetePlanner.Moogle, 3)])).Kind);
}
