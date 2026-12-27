using System;
using System.Threading;

namespace Ruri.Core.Execution;

/// <summary>
/// How much bait the fisher may buy in the running task (leves keep to their spending limit). Flows with
/// the async run; without a limit the fisher stocks up as always.
/// </summary>
public static class BaitPurchases
{
    private static readonly AsyncLocal<Func<uint, int, int>?> Current = new();

    public static bool Limited => Current.Value is not null;

    /// <summary>How many of <paramref name="wanted"/> may be bought.</summary>
    public static int Allow(uint baitId, int wanted)
        => Current.Value is { } limit ? Math.Clamp(limit(baitId, wanted), 0, Math.Max(0, wanted)) : wanted;

    /// <param name="limit">(bait, wanted) to how many may be bought.</param>
    public static IDisposable Limit(Func<uint, int, int> limit)
    {
        ArgumentNullException.ThrowIfNull(limit);
        var before = Current.Value;
        Current.Value = limit;
        return new Scope(before);
    }

    private sealed class Scope(Func<uint, int, int>? before) : IDisposable
    {
        public void Dispose() => Current.Value = before;
    }
}
