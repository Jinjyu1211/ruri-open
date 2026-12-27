using Ruri.Core.Execution;
using Xunit;

namespace Ruri.Tests;

// Long batches and anything in a city are made at home; 天穹 crafts stay on site.
public sealed class CraftHomeRuleTests
{
    [Theory]
    // estate chosen, away from cities, long batch, in city, crafts, expected (outside any task run)
    [InlineData(true, false, 10, false, 1, true)]
    [InlineData(false, true, 10, true, 1, true)]
    [InlineData(false, true, 10, false, 10, true)]
    [InlineData(false, true, 10, false, 9, false)]
    [InlineData(false, true, 0, false, 50, false)]
    [InlineData(false, false, 10, true, 50, false)]
    public void OutsideTaskRuns(bool estate, bool away, int longBatch, bool inCity, int crafts, bool expected)
        => Assert.Equal(expected, CraftInPlace.ShouldGoHome(estate, away, longBatch, inCity, crafts));

    [Fact]
    public void TaskRunsGoHomeFromACityButNotForTheEstateSettingAlone()
    {
        using var run = CraftInPlace.Begin("天钢工具");
        Assert.True(CraftInPlace.ShouldGoHome(false, true, 10, true, 1));
        Assert.False(CraftInPlace.ShouldGoHome(true, true, 10, false, 1));
    }

    [Fact]
    public void FirmamentCraftsStayOnSite()
    {
        using var run = CraftInPlace.Begin("天穹街");
        using var inner = CraftInPlace.BeginAsIs();
        Assert.True(CraftInPlace.OnSite);
        Assert.False(CraftInPlace.ShouldGoHome(true, true, 10, true, 100));
    }

    [Fact]
    public void QuestCraftsDoNotEatButRelicCollectablesDo()
    {
        Assert.True(CraftInPlace.ConsumablesAllowed);
        using (CraftInPlace.BeginAsIs())
            Assert.False(CraftInPlace.ConsumablesAllowed);
        using (CraftInPlace.BeginAsIs(consumables: true))
        {
            Assert.True(CraftInPlace.AsIs);
            Assert.True(CraftInPlace.ConsumablesAllowed);
        }

        Assert.True(CraftInPlace.ConsumablesAllowed);
    }
}
