using System.Threading;
using Ruri.Cosmic.Runtime;
using Xunit;

namespace Ruri.Tests;

public sealed class CosmicProofQueueTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static CraftProofRequest Request(uint recipe) => new(recipe, recipe, [100]);

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached");
            await Task.Yield();
        }
    }

    [Fact]
    public async Task EveryRequestIsProven_EvenOneThatArrivesAsTheRunEnds()
    {
        using var queue = new CraftProofQueue(() => (1, 2, 3), () => false, (_, _) => Task.FromResult<int?>(100), _ => { }, _ => { });
        // Each request comes the moment the last one is done, right when the run finds its queue empty.
        for (uint recipe = 1; recipe <= 2000; recipe++)
        {
            queue.Request([Request(recipe)]);
            var id = recipe;
            await Until(() => queue.ProvenQuality(id) == 100);
        }
    }

    [Fact]
    public async Task AFailingProofDoesNotStopTheOthers()
    {
        var warnings = new List<string>();
        using var queue = new CraftProofQueue(
            () => (1, 2, 3),
            () => false,
            (request, _) => request.RecipeId == 1 ? throw new InvalidOperationException("boom") : Task.FromResult<int?>(0),
            _ => { },
            warnings.Add);
        queue.Request([Request(1), Request(2)]);
        await Until(() => queue.ProvenQuality(2) == 0);
        Assert.Null(queue.ProvenQuality(1));
        Assert.Contains(warnings, w => w.Contains("boom"));
    }

    [Fact]
    public async Task NothingIsProvenWhileACraftRuns()
    {
        var busy = true;
        var calls = 0;
        using var queue = new CraftProofQueue(
            () => (1, 2, 3),
            () => Volatile.Read(ref busy),
            (_, _) => Task.FromResult<int?>(Interlocked.Increment(ref calls)),
            _ => { },
            _ => { });
        queue.Request([Request(1)]);
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref calls));
        Volatile.Write(ref busy, false);
        await Until(() => queue.ProvenQuality(1) == 1);
    }
}
