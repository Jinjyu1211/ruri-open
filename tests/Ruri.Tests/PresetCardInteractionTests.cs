using Ruri.Core.Preview;
using Xunit;

namespace Ruri.Tests;

public sealed class PresetCardInteractionTests
{
    [Fact]
    public void SingleClick_SelectsCardWithoutOpeningDetails()
    {
        var action = PresetCardInteraction.Resolve(isDoubleClick: false);

        Assert.Equal(PresetCardAction.Select, action);
    }

    [Fact]
    public void DoubleClick_OpensDetails()
    {
        var action = PresetCardInteraction.Resolve(isDoubleClick: true);

        Assert.Equal(PresetCardAction.OpenDetails, action);
    }
}
