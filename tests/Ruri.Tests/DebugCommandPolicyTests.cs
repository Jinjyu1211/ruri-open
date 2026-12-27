using System;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class DebugCommandPolicyTests
{
    [Theory]
    [InlineData("cb RecipeNote 1")]
    [InlineData("CLICK RecipeNote 1")]
    [InlineData("kclick")]
    [InlineData("menu0")]
    [InlineData("gcdone 8")]
    [InlineData("set target=50")]
    [InlineData("asmenu 8")]
    [InlineData("vals HWDSupply")]
    [InlineData("island full")]
    [InlineData("sduty 354")]
    [InlineData("levestart 1797")]
    [InlineData("leveabandon 1797")]
    [InlineData("levenow")]
    [InlineData("fm insptry 1 2")]
    [InlineData("fm insp dump")]
    [InlineData("fm supplydump")]
    public void Debug(string command) => Assert.True(DebugCommandPolicy.IsDebug(Parts(command)));

    [Theory]
    [InlineData("")]
    [InlineData("bal")]
    [InlineData("gc run")]
    [InlineData("relic run 8")]
    [InlineData("fm")]
    [InlineData("fm run")]
    [InlineData("fm dry 8")]
    [InlineData("fm insp")]
    [InlineData("newbag go")]
    [InlineData("leve run")]
    [InlineData("leve free")]
    [InlineData("levedry 1797")]
    [InlineData("cd run")]
    [InlineData("as dry")]
    [InlineData("gw 0 all run")]
    [InlineData("unlock 1 plan")]
    [InlineData("enter")]
    public void Normal(string command) => Assert.False(DebugCommandPolicy.IsDebug(Parts(command)));

    private static string[] Parts(string command) => command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
