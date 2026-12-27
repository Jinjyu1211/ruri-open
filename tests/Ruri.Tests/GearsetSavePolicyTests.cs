using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Catalog;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class GearsetSavePolicyTests
{
    private static GearPiece P(uint id, bool hq = false) => new(id, hq);

    /// <summary>A full set: piece n in slot n, two different rings, no waist, no soul crystal.</summary>
    private static GearPiece[] Set()
    {
        var pieces = Enumerable.Range(0, GearsetSavePolicy.SlotCount).Select(static i => P((uint)(100 + i))).ToArray();
        pieces[5] = default;
        pieces[13] = default;
        return pieces;
    }

    private static GearPiece[] With(GearPiece[] source, params (int Slot, GearPiece Piece)[] changes)
    {
        var copy = source.ToArray();
        foreach (var (slot, piece) in changes)
            copy[slot] = piece;
        return copy;
    }

    [Fact]
    public void FromGearset_SplitsTheHqOffset()
    {
        Assert.Equal(P(43323), GearPiece.FromGearset(43323));
        Assert.Equal(P(43323, hq: true), GearPiece.FromGearset(1_043_323));
        Assert.Equal(default, GearPiece.FromGearset(0));
    }

    [Fact]
    public void Conflict_OnlyTheMainHandMayDifferByDefault()
    {
        Assert.Null(GearsetSavePolicy.Conflict(Set(), Set()));
        Assert.Null(GearsetSavePolicy.Conflict(Set(), With(Set(), (0, P(999)))));
        Assert.Equal(3, GearsetSavePolicy.Conflict(Set(), With(Set(), (3, P(999)))));
        Assert.Equal(3, GearsetSavePolicy.Conflict(Set(), With(Set(), (3, default))));
        Assert.Equal(-1, GearsetSavePolicy.Conflict([], Set()));
    }

    [Fact]
    public void Conflict_ComparesTheQuality()
    {
        var saved = With(Set(), (3, P(103, hq: true)));
        Assert.Equal(3, GearsetSavePolicy.Conflict(saved, Set()));
        Assert.Null(GearsetSavePolicy.Conflict(saved, saved));
        Assert.Equal(11, GearsetSavePolicy.Conflict(With(Set(), (12, P(112, hq: true))), Set()));
    }

    [Fact]
    public void Conflict_RefusesAWornPieceWhereTheSetIsEmpty()
    {
        Assert.Equal(1, GearsetSavePolicy.Conflict(With(Set(), (1, default)), Set()));
        Assert.Equal(13, GearsetSavePolicy.Conflict(Set(), With(Set(), (13, P(50)))));
        // The waist slot no longer exists: old sets may still name something there.
        Assert.Null(GearsetSavePolicy.Conflict(With(Set(), (5, P(50))), Set()));
    }

    [Fact]
    public void Conflict_RingsMayBeSwappedButBothMustBeThere()
    {
        Assert.Null(GearsetSavePolicy.Conflict(Set(), With(Set(), (11, P(112)), (12, P(111)))));
        Assert.Equal(11, GearsetSavePolicy.Conflict(Set(), With(Set(), (12, default))));
        Assert.Equal(11, GearsetSavePolicy.Conflict(Set(), With(Set(), (12, P(999)))));
        // The same ring twice in the set needs two copies worn.
        var twins = With(Set(), (12, P(111)));
        Assert.Equal(11, GearsetSavePolicy.Conflict(twins, Set()));
        Assert.Null(GearsetSavePolicy.Conflict(twins, twins));
        // One ring in the set: in either slot, but no second one.
        var single = With(Set(), (12, default));
        Assert.Null(GearsetSavePolicy.Conflict(single, With(Set(), (11, default), (12, P(111)))));
        Assert.Equal(11, GearsetSavePolicy.Conflict(single, Set()));
    }

    [Fact]
    public void Conflict_WithReplacements_AllowsExactlyThosePieces()
    {
        var worn = With(Set(), (3, P(900)), (12, P(901, hq: true)));
        GearReplacement[] replaced = [new(3, P(103), P(900)), new(12, P(112), P(901, hq: true))];
        Assert.Null(GearsetSavePolicy.Conflict(Set(), worn, replaced));
        Assert.Equal(11, GearsetSavePolicy.Conflict(Set(), worn, replaced[..1]));
        Assert.Equal(3, GearsetSavePolicy.Conflict(Set(), worn, replaced[1..]));
        // The set holds something else than what was worn before: the player's piece stays in it.
        Assert.Equal(3, GearsetSavePolicy.Conflict(With(Set(), (3, P(555))), worn, replaced));
        // The main hand is not free here.
        Assert.Equal(0, GearsetSavePolicy.Conflict(Set(), With(worn, (0, P(777))), replaced));
        Assert.Null(GearsetSavePolicy.Conflict(Set(), With(worn, (0, P(777))), [.. replaced, new(0, P(100), P(777))]));
        // Filling an empty slot of the set.
        Assert.Null(GearsetSavePolicy.Conflict(With(Set(), (1, default)), With(Set(), (1, P(888))), [new(1, default, P(888))]));
        // Nothing replaced: everything has to match.
        Assert.Equal(0, GearsetSavePolicy.Conflict(Set(), With(Set(), (0, P(777))), []));
    }

    [Fact]
    public void Replacements_FollowTheWornOrderIncludingBothRings()
    {
        EquippedPiece[] before = [new(GearSlot.MainHand, 1, false), new(GearSlot.Legs, 2, true), new(GearSlot.Ring, 3, false), new(GearSlot.Ring, 4, false)];
        EquippedPiece[] after = [new(GearSlot.MainHand, 9, false), new(GearSlot.Legs, 20, false), new(GearSlot.Ring, 3, false), new(GearSlot.Ring, 40, true)];
        var replaced = GearsetSavePolicy.Replacements(before, after, new HashSet<int> { 6, 12 });
        Assert.Equal(new[] { new GearReplacement(6, P(2, true), P(20)), new GearReplacement(12, P(4), P(40, true)) }, replaced);
        Assert.Equal(12, GearsetSavePolicy.SlotIndex(GearSlot.Ring, 1));
        Assert.Equal(6, GearsetSavePolicy.SlotIndex(GearSlot.Legs, 0));
        Assert.Equal(-1, GearsetSavePolicy.SlotIndex(GearSlot.Unknown, 0));
    }

    [Fact]
    public void BestCopy_PrefersHqThenMateriaThenTheFirst()
    {
        Assert.Null(GearsetSavePolicy.BestCopy([]));
        Assert.Equal(2, GearsetSavePolicy.BestCopy([new(0, 1, false, 5), new(0, 2, true, 0), new(0, 3, false, 0)])!.Value.Slot);
        Assert.Equal(3, GearsetSavePolicy.BestCopy([new(0, 1, true, 1), new(0, 2, false, 5), new(0, 3, true, 2)])!.Value.Slot);
        Assert.Equal(1, GearsetSavePolicy.BestCopy([new(0, 1, false, 2), new(0, 2, false, 2)])!.Value.Slot);
    }

    [Fact]
    public void BestSet_KeepsTheBestFallback()
    {
        Assert.Equal(-1, GearsetSavePolicy.BestSet([]).Id);
        // Only sets without their main hand: the best score, not the last one.
        Assert.Equal(4, GearsetSavePolicy.BestSet([new(2, 10, 1, true), new(4, 30, 1, true), new(7, 20, 1, true)]).Id);
        // A complete set always wins.
        Assert.Equal(7, GearsetSavePolicy.BestSet([new(4, 30, 1, true), new(7, 20, 1, false)]).Id);
        Assert.Equal(1, GearsetSavePolicy.BestSet([new(1, 20, 1, false), new(2, 20, 1, false)]).Id);
    }
}
