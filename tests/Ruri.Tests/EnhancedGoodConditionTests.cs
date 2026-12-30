using System.Linq;
using System.Text.Json;
using Ruri.Core.Crafting;
using Ruri.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class EnhancedGoodConditionTests
{
    [Fact]
    public void MainHandSwap_ClearsEffectAndRetriesUnavailableRows()
    {
        var effect = new Ruri.Adapters.Dalamud.MainHandEffect();
        static string Description(uint id) => id == 51780
            ? "宇宙工具最终阶段\r\n高品质状态时品质上升量是通常状态的1.75倍。"
            : "";

        Assert.True(effect.Resolve(51780, Description));
        Assert.False(effect.Resolve(47165, Description));
        Assert.True(effect.Resolve(51780, Description));
        Assert.False(effect.Resolve(0, Description));
        Assert.False(effect.Resolve(51780, _ => null));
        Assert.True(effect.Resolve(51780, Description));
        Assert.False(effect.Resolve(1, _ => "报酬增加至1.75倍"));
    }

    private static CraftState Craft(bool enhanced = false, bool expert = false) => new()
    {
        StatCraftsmanship = 1000, StatControl = 1000, StatCP = 649, StatLevel = 100,
        CraftLevel = 100, CraftDurability = 80, CraftProgress = 10000, CraftQualityMax = 10000,
        CraftProgressDivider = 100, CraftProgressModifier = 100,
        CraftQualityDivider = 100, CraftQualityModifier = 100,
        UnlockedManipulation = true, CanHq = true, IsExpert = expert,
        ConditionFlags = expert ? (ushort)1491 : (ushort)15,
        HasEnhancedGoodCondition = enhanced,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GoodQuality_UsesToolEffect_InBothSimulators(bool expert)
    {
        foreach (var enhanced in new[] { false, true })
        {
            var craft = Craft(enhanced, expert);
            var sim = new CraftSimulator(CraftContext.CreateDefault(craft));
            var state = sim.CreateInitial() with { Condition = CraftCondition.Good };
            var expected = enhanced ? 236 : 202; // floor((1000 * 10 / 100 + 35) * multiplier)
            var outcomes = sim.EnumerateOutcomes(state, CraftAction.BasicTouch);
            Assert.NotEmpty(outcomes);
            Assert.All(outcomes, outcome => Assert.Equal(expected, outcome.State.Quality));
            Assert.Equal(expected, Simulator.SimulateAction(craft, state, CraftAction.BasicTouch).Quality);
        }
    }

    [Theory]
    [InlineData(CraftCondition.Normal)]
    [InlineData(CraftCondition.Excellent)]
    [InlineData(CraftCondition.Poor)]
    [InlineData(CraftCondition.GoodOmen)]
    public void OtherConditions_AndProgress_AreUnchanged(CraftCondition condition)
    {
        var normal = new CraftSimulator(CraftContext.CreateDefault(Craft(expert: true)));
        var enhanced = new CraftSimulator(CraftContext.CreateDefault(Craft(true, true)));
        var state = normal.CreateInitial() with { Condition = condition };
        foreach (var action in new[] { CraftAction.BasicTouch, CraftAction.BasicSynthesis })
            Assert.Equal(normal.EnumerateOutcomes(state, action).Select(o => (o.State, o.Probability, o.Status)),
                enhanced.EnumerateOutcomes(state, action).Select(o => (o.State, o.Probability, o.Status)));
        state = state with { Condition = CraftCondition.Good };
        Assert.Equal(normal.EnumerateOutcomes(state, CraftAction.BasicSynthesis).Select(o => (o.State, o.Probability, o.Status)),
            enhanced.EnumerateOutcomes(state, CraftAction.BasicSynthesis).Select(o => (o.State, o.Probability, o.Status)));
    }

    [Fact]
    public void RulesetFingerprint_DistinguishesTools_WithoutMutatingDefault()
    {
        var normal = CraftContext.CreateDefault(Craft());
        var enhanced = CraftContext.CreateDefault(Craft(true));
        Assert.NotEqual(normal.Ruleset.Version.Fingerprint, enhanced.Ruleset.Version.Fingerprint);
        Assert.Equal(1.75d, enhanced.Ruleset.ConditionEffects.QualityMultiplier(CraftCondition.Good));
        Assert.Equal(1.5d, CraftRuleset.Current.ConditionEffects.QualityMultiplier(CraftCondition.Good));
        Assert.Same(CraftRuleset.Current, CraftContext.CreateDefault(Craft()).Ruleset);
        var state = new CraftSimulator(normal).CreateInitial();
        Assert.NotEqual(SolverCache.BuildKey(normal, state, SolverOptions.ForTraining(), "test"),
            SolverCache.BuildKey(enhanced, state, SolverOptions.ForTraining(), "test"));
    }

    [Fact]
    public void EnhancedGood_BuffsAndRounding_AreAppliedInOrder()
    {
        var craft = Craft(true);
        var sim = new CraftSimulator(CraftContext.CreateDefault(craft));
        var state = sim.CreateInitial() with { Condition = CraftCondition.Good,
            InnerQuietStacks = 5, InnovationSteps = 3, GreatStridesSteps = 2 };
        Assert.All(sim.EnumerateOutcomes(state, CraftAction.BasicTouch),
            outcome => Assert.Equal(885, outcome.State.Quality));
        Assert.Equal(885, Simulator.SimulateAction(craft, state, CraftAction.BasicTouch).Quality);
    }

    [Fact]
    public void ToolFlag_SurvivesJson_AndLegacyDataDefaultsToFalse()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        Assert.True(JsonSerializer.Deserialize<CraftState>(JsonSerializer.Serialize(Craft(true), options), options)!.HasEnhancedGoodCondition);
        Assert.False(JsonSerializer.Deserialize<CraftState>("{}", options)!.HasEnhancedGoodCondition);
    }
}
