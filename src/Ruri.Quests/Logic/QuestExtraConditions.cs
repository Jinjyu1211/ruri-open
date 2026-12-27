using System;
using System.Numerics;
using Ruri.Quests.Model;

namespace Ruri.Quests.Logic;

/// <summary>Named areas and states.</summary>
public static class QuestExtraConditions
{
    private const uint LimsaLower = 129;
    private const uint EasternLaNoscea = 137;
    private const uint WakingSands = 212;
    private const uint RisingStones = 351;

    public static QuestConditionState Evaluate(QuestExtraCondition condition, QuestWorld world) => condition switch
    {
        QuestExtraCondition.NewGamePlus => QuestSkipEvaluator.Is(world.IsNewGamePlus),
        QuestExtraCondition.NotNewGamePlus => QuestSkipEvaluator.Is(!world.IsNewGamePlus),
        QuestExtraCondition.WakingSandsMainArea => Area(world, WakingSands, static at => at.X < 24),
        QuestExtraCondition.WakingSandsSolar => Area(world, WakingSands, static at => at.X >= 24),
        QuestExtraCondition.RisingStonesSolar => Area(world, RisingStones, static at => at.Z <= -28),
        QuestExtraCondition.RoguesGuild => Area(world, LimsaLower, static at => at.Y <= -115),
        QuestExtraCondition.NotRoguesGuild => Area(world, LimsaLower, static at => at.Y > -115),
        QuestExtraCondition.DockStorehouse => Area(world, EasternLaNoscea, static at => at.Y <= -20),
        QuestExtraCondition.CostaDelSol => Area(world, EasternLaNoscea, static at => at.Z > 55 && at.X > 165),
        _ => QuestConditionState.Unknown,
    };

    private static QuestConditionState Area(QuestWorld world, uint territory, Func<Vector3, bool> contains)
    {
        if (world.Territory is not { } current)
            return QuestConditionState.Unknown;
        if (current != territory)
            return QuestConditionState.NotMet;
        return world.Position is { } position
            ? QuestSkipEvaluator.Is(contains(position))
            : QuestConditionState.Unknown;
    }
}
