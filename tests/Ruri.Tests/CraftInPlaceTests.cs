using System.Threading.Tasks;
using Ruri.Core.Execution;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftInPlaceTests
{
    [Fact]
    public async Task FlowsIntoTheRun_AndEndsWithIt()
    {
        Assert.False(CraftInPlace.Active);
        using (CraftInPlace.Begin())
            Assert.True(await Task.Run(() => CraftInPlace.Active));
        Assert.False(CraftInPlace.Active);
        Assert.Contains("天穹街", CraftInPlace.Runs);
        Assert.DoesNotContain("制作笔记补全", CraftInPlace.Runs);
    }
}
