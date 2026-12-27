using Ruri.Core.Automation;
using Xunit;

namespace Ruri.Tests;

public sealed class GearsetReplacePromptTests
{
    [Theory]
    [InlineData("没有发现该套装中主手上的超空间横头锤。要用适合同职业的超空间横头锤v1.1替换该装备吗？", true)]
    [InlineData("确定要移动到所选目的地吗？", false)]
    [InlineData("要放弃当前的任务吗？", false)]
    [InlineData(null, false)]
    public void Matches_OnlyTheReplacementPrompt(string? text, bool expected)
        => Assert.Equal(expected, GearsetReplacePrompt.Matches(text));

    [Fact]
    public void Armed_OnlyForAShortTimeAfterOurOwnRequest()
    {
        Assert.False(GearsetReplacePrompt.IsArmedAt(long.MinValue, 5000));
        Assert.True(GearsetReplacePrompt.IsArmedAt(1000, 10_999));
        Assert.False(GearsetReplacePrompt.IsArmedAt(1000, 11_001));
    }
}
