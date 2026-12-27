using System;
using System.Collections.Generic;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Catalog;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class GearsetStatsEstimatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);

    private static CrafterGearItem Gear(uint id, int craft, int control, int cp, int hqBonus = 0) => new()
    {
        ItemId = id,
        CanBeHq = hqBonus > 0,
        Stats =
        [
            new GearStat(CrafterGearItem.CraftsmanshipId, "作业精度", craft, craft + hqBonus),
            new GearStat(CrafterGearItem.ControlId, "加工精度", control, control + hqBonus),
            new GearStat(CrafterGearItem.CpId, "制作力", cp, cp),
        ],
    };

    [Fact]
    public void SumsGearHqBonusMateriaAndBaseCp()
    {
        var gear = new Dictionary<uint, CrafterGearItem> { [1] = Gear(1, 1000, 0, 0, hqBonus: 0), [2] = Gear(2, 100, 500, 20, hqBonus: 10) };
        var pieces = new[]
        {
            new GearsetPiece(1, false, []),
            new GearsetPiece(2, true, [(CrafterGearItem.ControlId, 54), (CrafterGearItem.CpId, 9)]),
        };

        var estimate = GearsetStatsEstimator.Estimate(7, 8, 90, pieces, id => gear.GetValueOrDefault(id), Now);

        Assert.NotNull(estimate);
        Assert.Equal(1110, estimate!.Craftsmanship);
        Assert.Equal(564, estimate.Control);
        Assert.Equal(GearsetStatsEstimator.BaseCraftingPoints + 20 + 9, estimate.CraftingPoints);
        Assert.True(estimate.IsGearsetEstimate);
        Assert.True(estimate.UnlockedManipulation);
    }

    [Fact]
    public void RejectsNonCrafterJobsAndEmptySets()
    {
        Assert.Null(GearsetStatsEstimator.Estimate(7, 16, 90, [new GearsetPiece(1, false, [])], _ => Gear(1, 10, 10, 0), Now));
        Assert.Null(GearsetStatsEstimator.Estimate(7, 8, 90, [], _ => null, Now));
        Assert.Null(GearsetStatsEstimator.Estimate(7, 8, 90, [new GearsetPiece(9, false, [])], _ => null, Now));
    }

    [Fact]
    public void LiveStatsWinOverEstimates_AndEstimatesFillMissingJobs()
    {
        var memory = new CrafterStatsMemory();
        memory.Observe(new GameState
        {
            IsLoggedIn = true, CharacterId = 7, CurrentClassJobId = 8, CurrentLevel = 100,
            Craftsmanship = 4000, Control = 4000, MaxCraftingPoints = 600,
        }, Now);
        var gear = new Dictionary<uint, CrafterGearItem> { [1] = Gear(1, 2000, 2000, 300) };
        var crp = GearsetStatsEstimator.Estimate(7, 8, 100, [new GearsetPiece(1, false, [])], id => gear.GetValueOrDefault(id), Now)!;
        var bsm = GearsetStatsEstimator.Estimate(7, 9, 100, [new GearsetPiece(1, false, [])], id => gear.GetValueOrDefault(id), Now)!;

        Assert.False(memory.ObserveEstimate(crp));
        Assert.Equal(4000, memory.Get(8)!.Craftsmanship);
        Assert.True(memory.ObserveEstimate(bsm));
        Assert.True(memory.Get(9)!.IsGearsetEstimate);
        Assert.False(memory.ObserveEstimate(bsm));

        memory.Observe(new GameState
        {
            IsLoggedIn = true, CharacterId = 7, CurrentClassJobId = 9, CurrentLevel = 100,
            Craftsmanship = 3900, Control = 3900, MaxCraftingPoints = 600,
        }, Now);
        Assert.False(memory.Get(9)!.IsGearsetEstimate);
    }

    [Theory]
    [InlineData("NotAuthorized", "激活")]
    [InlineData("VoidNPCShop.ModuleDisabled", "启用")]
    [InlineData("SomethingElse", "SomethingElse")]
    public void OmniErrorsGetPlainHints(string raw, string expected)
        => Assert.Contains(expected, OmniIpcText.Explain(raw));
}
