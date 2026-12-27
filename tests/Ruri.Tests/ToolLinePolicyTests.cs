using System.Collections.Generic;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class ToolLinePolicyTests
{
    /// <summary>The end of the blacksmith row of WKSCosmoToolClass (CN client).</summary>
    private static readonly IReadOnlyList<uint>[] Chains = [[49127, 49138, 49149, 51757, 51768, 51779]];

    private static readonly HashSet<uint> Nothing = [];

    [Theory]
    [InlineData("超空间横头锤", "超空间横头锤v1.2", true)]
    [InlineData("超空间横头锤v1.1", "超空间横头锤v1.2", true)]
    [InlineData("原型宇宙横头锤v0.1", "原型宇宙横头锤v0.10", true)]
    [InlineData("超空间横头锤v1.2", "超空间横头锤v1.1", false)]
    [InlineData("超空间横头锤", "超空间横头锤", false)]
    [InlineData("超空间横头锤", "超空间手锯v1.2", false)]
    [InlineData("超空间横头锤", "超空间横头锤（复制品）", false)]
    [InlineData("", "v1.2", false)]
    [InlineData(null, null, false)]
    public void NewerName(string? saved, string? tool, bool expected)
        => Assert.Equal(expected, ToolLinePolicy.IsNewerName(saved, tool));

    [Theory]
    // 太空横头锤v1.2 → 超空间横头锤: the stem changes, the game's chain knows.
    [InlineData(49138, 49149, true)]
    [InlineData(49149, 51768, true)]
    [InlineData(51768, 49149, false)]
    [InlineData(49149, 49327, false)]
    [InlineData(49327, 51779, false)]
    public void Chain(uint saved, uint tool, bool expected)
        => Assert.Equal(expected, ToolLinePolicy.IsUpgrade(saved, "甲", tool, "乙", Nothing, Chains));

    [Fact]
    public void ASavedToolThatStillExistsWasNotUpgraded()
    {
        Assert.True(ToolLinePolicy.IsUpgrade(49149, "超空间横头锤", 51768, "超空间横头锤v1.2", Nothing, []));
        Assert.False(ToolLinePolicy.IsUpgrade(49149, "超空间横头锤", 51768, "超空间横头锤v1.2", new HashSet<uint> { 49149 }, Chains));
        Assert.False(ToolLinePolicy.IsUpgrade(0, "超空间横头锤", 51768, "超空间横头锤v1.2", Nothing, Chains));
        Assert.False(ToolLinePolicy.IsUpgrade(51768, "超空间横头锤v1.2", 51768, "超空间横头锤v1.2", Nothing, Chains));
    }
}
