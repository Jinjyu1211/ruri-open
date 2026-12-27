using Ruri.Core.Crafting;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftActionPacingTests
{
    [Theory]
    [InlineData(CraftAction.BasicSynthesis)]
    [InlineData(CraftAction.CarefulSynthesis3)]
    [InlineData(CraftAction.Groundwork2)]
    [InlineData(CraftAction.BasicTouch)]
    [InlineData(CraftAction.ByregotsBlessing)]
    [InlineData(CraftAction.PrudentTouch)]
    [InlineData(CraftAction.MastersMend)]
    [InlineData(CraftAction.Observe)]
    [InlineData(CraftAction.TricksOfTheTrade)]
    [InlineData(CraftAction.TrainedEye)]
    public void LengthyAnimations_GetMacroLongDelay(CraftAction action)
    {
        Assert.True(CraftActionPacing.IsLengthyAnimation(action));
        Assert.Equal(3000, CraftActionPacing.GetDelayMs(action, autoDelayMs: 0, replicateMacroDelay: true));
    }

    [Theory]
    [InlineData(CraftAction.Veneration)]
    [InlineData(CraftAction.Innovation)]
    [InlineData(CraftAction.GreatStrides)]
    [InlineData(CraftAction.WasteNot2)]
    [InlineData(CraftAction.Manipulation)]
    [InlineData(CraftAction.InnerQuiet)]
    public void ShortBuffActions_GetMacroShortDelay(CraftAction action)
    {
        Assert.False(CraftActionPacing.IsLengthyAnimation(action));
        Assert.Equal(2000, CraftActionPacing.GetDelayMs(action, autoDelayMs: 0, replicateMacroDelay: true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(250)]
    [InlineData(1000)]
    public void AutoMode_PassesUserDelayThrough(int delayMs)
        => Assert.Equal(delayMs,
            CraftActionPacing.GetDelayMs(CraftAction.BasicSynthesis, delayMs, replicateMacroDelay: false));

    [Theory]
    [InlineData(-50)]
    [InlineData(5000)]
    public void AutoMode_ClampsOutOfRangeDelays(int delayMs)
        => Assert.Equal(delayMs < 0 ? 0 : 1000,
            CraftActionPacing.GetDelayMs(CraftAction.BasicTouch, delayMs, replicateMacroDelay: false));

    [Fact]
    public void MacroMode_TakesPrecedenceOverAutoDelay()
        => Assert.Equal(3000,
            CraftActionPacing.GetDelayMs(CraftAction.DelicateSynthesis, autoDelayMs: 999, replicateMacroDelay: true));
}
