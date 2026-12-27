using Ruri.Core.Preview;
using Xunit;

namespace Ruri.Tests;

public sealed class IconSlotPolicyTests
{
    [Fact]
    public void IconIdZero_AlwaysPlaceholder_EvenWhenTextureAvailable()
    {
        Assert.Equal(
            IconSlotKind.Placeholder,
            IconSlotPolicy.Decide(iconId: 0, textureAvailable: true));
    }

    [Fact]
    public void LoadedIcon_WithTexture_RendersTexture()
    {
        Assert.Equal(
            IconSlotKind.Texture,
            IconSlotPolicy.Decide(iconId: 36_080, textureAvailable: true));
    }

    [Fact]
    public void IconStillLoading_OrFailed_RendersPlaceholder()
    {
        Assert.Equal(
            IconSlotKind.Placeholder,
            IconSlotPolicy.Decide(iconId: 36_080, textureAvailable: false));
    }

    [Fact]
    public void IconIdZero_WithoutTexture_RendersPlaceholder()
    {
        Assert.Equal(
            IconSlotKind.Placeholder,
            IconSlotPolicy.Decide(iconId: 0, textureAvailable: false));
    }
}
