using System;
using System.Collections.Generic;
using System.Threading;

namespace Ruri.Core.Execution;

/// <summary>
/// Task runs (天穹街, 军队筹备 …) craft where the player stands after buying and go straight to the
/// hand-in instead of the owner's usual crafting place. Flows with the async run.
/// </summary>
public static class CraftInPlace
{
    private static readonly AsyncLocal<bool> Current = new();

    public static readonly IReadOnlySet<string> Runs = new HashSet<string>(StringComparer.Ordinal)
    {
        "天穹街", "军队筹备", "老主顾", "理符", "友好部族日常", "收藏品路线",
        "交易职业任务",
        "莫雯卓越工具", "天钢工具", "辉煌工具",
    };

    /// <summary>Runs whose crafts are handed in where they are made (天穹街 / 天穹同庆): never taken home.</summary>
    public static readonly IReadOnlySet<string> OnSiteRuns = new HashSet<string>(StringComparer.Ordinal) { "天穹街", "天穹同庆" };

    private static readonly AsyncLocal<string?> RunName = new();

    public static bool Active => Current.Value;

    /// <summary>The current run crafts at its hand-in place.</summary>
    public static bool OnSite => RunName.Value is { } name && OnSiteRuns.Contains(name);

    /// <param name="run">The task run; null keeps the run already set by an outer scope.</param>
    public static IDisposable Begin(string? run = null)
    {
        var before = Current.Value;
        var beforeRun = RunName.Value;
        Current.Value = true;
        if (run is not null)
            RunName.Value = run;
        return new Scope(before, beforeRun);
    }

    /// <summary>
    /// Whether to go home before crafting (long batches and anything in a city go home;
    /// 天穹街 and cosmic crafts, handed in on the spot, do not).
    /// </summary>
    /// <param name="estateChosen">The owner set the crafting place to the house.</param>
    /// <param name="inCity">The player stands in a city (TerritoryIntendedUse town).</param>
    /// <param name="crafts">Crafts the step is about to make.</param>
    public static bool ShouldGoHome(bool estateChosen, bool awayFromCities, int longBatch, bool inCity, int crafts)
    {
        if (OnSite)
            return false;
        if (estateChosen && !Active)
            return true;
        return awayFromCities && (inCity || (longBatch > 0 && crafts >= longBatch));
    }

    private static readonly AsyncLocal<bool> KeepGear = new();

    /// <summary>
    /// Quest crafts: besides staying in place the worn gear stays on (quests ask for a certain piece,
    /// 2026-11-24 "长风护手") and no food or medicine is used up on them.
    /// </summary>
    public static bool AsIs => KeepGear.Value;

    private static readonly AsyncLocal<bool> Fed = new();

    /// <summary>Food and medicine may be used: as-is crafts other than quest items (古武 collectables, 2026-11-29).</summary>
    public static bool ConsumablesAllowed => !KeepGear.Value || Fed.Value;

    /// <param name="consumables">Food and medicine may still be used (the worn gear stays): relic collectables need the stats.</param>
    public static IDisposable BeginAsIs(bool consumables = false)
    {
        var inPlace = Begin();
        var before = KeepGear.Value;
        var beforeFed = Fed.Value;
        KeepGear.Value = true;
        Fed.Value = consumables;
        return new AsIsScope(inPlace, before, beforeFed);
    }

    private sealed class AsIsScope(IDisposable inPlace, bool before, bool beforeFed) : IDisposable
    {
        public void Dispose()
        {
            KeepGear.Value = before;
            Fed.Value = beforeFed;
            inPlace.Dispose();
        }
    }

    private sealed class Scope(bool before, string? beforeRun) : IDisposable
    {
        public void Dispose()
        {
            Current.Value = before;
            RunName.Value = beforeRun;
        }
    }
}
