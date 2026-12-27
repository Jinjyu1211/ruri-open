using System.Collections.Generic;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud;

/// <summary>Condition flags shared by the craft observer and game-state snapshot occupancy checks.</summary>
internal static class OccupiedConditions
{
    private static readonly ConditionFlag[] Flags =
    [
        ConditionFlag.Occupied,
        ConditionFlag.Occupied30,
        ConditionFlag.Occupied33,
        ConditionFlag.Occupied38,
        ConditionFlag.Occupied39,
        ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.OccupiedInEvent,
        ConditionFlag.OccupiedSummoningBell,
    ];

    public static bool IsAny(ICondition condition)
    {
        foreach (var flag in Flags)
        {
            if (condition[flag])
                return true;
        }

        return false;
    }

    /// <summary>Comma-separated names of the set flags, or null when none is set.</summary>
    public static string? Describe(ICondition condition)
    {
        List<string>? active = null;
        foreach (var flag in Flags)
        {
            if (condition[flag])
                (active ??= []).Add(flag.ToString());
        }

        return active is null ? null : string.Join(", ", active);
    }
}
