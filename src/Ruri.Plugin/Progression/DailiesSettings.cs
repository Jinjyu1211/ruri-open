using System;
using System.Linq;
using Ruri.Core.Dailies;
using Ruri.Core.Models;

namespace Ruri.ProgressionRuns;

/// <summary>Turns the saved 军队筹备 / 理符 settings into run requests (page and commands share it).</summary>
internal static class DailiesSettings
{
    public static ExpertDeliveryRules ExpertRules(PluginConfiguration configuration) => new()
    {
        AllowHq = configuration.GcExpertAllowHq,
        AllowMateria = configuration.GcExpertAllowMateria,
        MaxRarity = Math.Clamp(configuration.GcExpertMaxRarity, 2, 3),
        KeepItems = configuration.GcExpertKeepItems.ToArray(),
    };

    /// <summary>Jobs ruri already handed in today (reset 20:00 UTC).</summary>
    public static uint[] DoneToday(PluginConfiguration configuration)
        => configuration.GcSupplyDoneDay == Ruri.Core.Dailies.GcSupply.GameDay(DateTimeOffset.UtcNow) ? configuration.GcSupplyDoneJobs.ToArray() : [];

    public static ProgressionHub.GcSupplyRequest GcSupply(PluginConfiguration configuration, bool? expert = null) => new(
        configuration.GcSupplyJobs.ToArray(),
        configuration.GcSupplyCraftHq,
        expert ?? configuration.GcExpertDelivery,
        ExpertRules(configuration),
        DoneToday(configuration));

    public static LevePlanRequest Leves(PluginConfiguration configuration) => new()
    {
        Goal = configuration.LeveGoal == 1 ? LeveGoal.Gil : LeveGoal.Experience,
        Jobs = configuration.LeveJobs.ToArray(),
        ReserveAllowances = Math.Max(0, configuration.LeveReserveAllowances),
        Hq = configuration.LeveHq,
        AllowLarge = configuration.LeveLarge,
        MaxSpend = Math.Max(0, configuration.LeveMaxSpend),
        IncludeField = configuration.LeveField,
        AbandonOnStop = configuration.LeveAbandonOnStop,
    };

    public static int LeveRounds(PluginConfiguration configuration) => Math.Clamp(configuration.LeveRounds, 1, 10);
}
