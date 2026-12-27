using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftActionJobResolverTests
{
    // CN client 2026.09.01.0000.0000: Daring Touch has ClassJob=0 for all eight
    // rows, while CRP..CUL explicitly refer to these job-specific action rows.
    [Theory]
    [InlineData(100451u, 8u)]
    [InlineData(100452u, 9u)]
    [InlineData(100453u, 10u)]
    [InlineData(100454u, 11u)]
    [InlineData(100455u, 12u)]
    [InlineData(100456u, 13u)]
    [InlineData(100457u, 14u)]
    [InlineData(100458u, 15u)]
    public void Resolve_CnDaringTouchUsesExplicitJobLinks(uint rowId, uint expectedJob)
    {
        Assert.Equal(expectedJob, CraftActionJobResolver.Resolve(rowId, 0,
            [100451, 100452, 100453, 100454, 100455, 100456, 100457, 100458]));
    }

    [Fact]
    public void Resolve_DoesNotInferJobFromNumericActionId()
    {
        Assert.Equal(13u, CraftActionJobResolver.Resolve(987654, 0,
            [123, 456, 789, 135, 246, 987654, 579, 680]));
        Assert.Equal(0u, CraftActionJobResolver.Resolve(100451, 0, []));
        Assert.Equal(0u, CraftActionJobResolver.Resolve(100451, 0,
            [1, 2, 3, 4, 5, 6, 7, 8]));
    }

    [Fact]
    public void Resolve_AmbiguousOrNonCraftingRowsRemainUnavailable()
    {
        Assert.Equal(0u, CraftActionJobResolver.Resolve(100451, 0,
            [100451, 100451, 3, 4, 5, 6, 7, 8]));
        Assert.Equal(0u, CraftActionJobResolver.Resolve(100451, 43,
            [100451, 2, 3, 4, 5, 6, 7, 8]));
        Assert.Equal(0u, CraftActionJobResolver.Resolve(0, 0,
            [0, 1, 2, 3, 4, 5, 6, 7]));
    }

    [Fact]
    public void Resolve_DeclaredCraftingJobRemainsAuthoritative()
    {
        Assert.Equal(15u, CraftActionJobResolver.Resolve(100002, 15, []));
    }
}
