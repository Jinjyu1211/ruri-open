using System;
using System.Numerics;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>Pure rules for the trip of a step.</summary>
internal static class QuestMoveRules
{
    /// <summary>Below this a flight is not worth mounting, and the flight search can return nothing (section 8).</summary>
    public const float ShortFlight = 15f;

    /// <summary>
    /// A step the data says nothing about is flown from here on where flying is unlocked. Most steps say nothing
    /// (19500 of 28000), and all of them were walked (seen in game).
    /// </summary>
    public const float AutoFlight = 40f;

    /// <summary>Larger height differences may need the flight.</summary>
    public const float SameLevel = 5f;

    public static float StopDistance(QuestStep step)
    {
        if (step.StopDistance is { } given)
            return given;
        return step.Type switch
        {
            QuestStepType.WalkTo => 0.25f,
            QuestStepType.AttuneAetheryte or QuestStepType.RegisterFreeOrFavoredAetheryte => 10f,
            _ => 3f,
        };
    }

    /// <summary>Whether to fly: wanted, unlocked, and not a few steps away on the same level.</summary>
    public static bool Fly(QuestStep step, Vector3 destination, Vector3? player, QuestPlayerState state, QuestWorld world, bool neverFly)
    {
        if (!MayFly(step) || neverFly || world.FlyingTerritories?.Contains(step.Territory) != true)
            return false;
        if (player is not { } from)
            return step.Fly == true;
        var aloft = (state & (QuestPlayerState.InFlight | QuestPlayerState.Diving)) != 0;
        if (step.Fly is null)
        {
            return (state & QuestPlayerState.InDuty) == 0
                && Vector3.Distance(from, destination) >= (aloft ? ShortFlight : AutoFlight);
        }

        if (aloft)
            return true;
        return Vector3.Distance(from, destination) >= ShortFlight || MathF.Abs(from.Y - destination.Y) >= SameLevel;
    }

    /// <summary>The data wants the flight or leaves it open.</summary>
    public static bool MayFly(QuestStep step) => step.Fly ?? step is
    {
        DisableNavmesh: not true,
        Mount: not false,
        Type: not (QuestStepType.Jump or QuestStepType.Dive or QuestStepType.SinglePlayerDuty or QuestStepType.Duty),
    };
}
