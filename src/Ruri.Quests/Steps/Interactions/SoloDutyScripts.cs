using System.Collections.Generic;
using System.Numerics;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>How the fighting plugin plays a solo duty.</summary>
public enum QuestSoloDutyAi
{
    /// <summary>Fights, chooses targets and moves.</summary>
    Battle,

    /// <summary>Fights the target and moves, but pulls nothing.</summary>
    Passive,

    /// <summary>Only moves and chooses targets.</summary>
    Movement,
}

/// <summary>States solo duty scripts wait for.</summary>
public enum QuestSoloDutyCondition
{
    Unconscious,

    /// <summary>The game's "suffering status affliction 63": a scene within the duty.</summary>
    Scene,
    InCombat,
    DutyActions,
}

/// <summary>One thing to do in a solo duty.</summary>
public abstract record SoloDutyAction
{
    public sealed record Ai(QuestSoloDutyAi Mode) : SoloDutyAction;

    public sealed record AiOff : SoloDutyAction;

    public sealed record SetTarget(uint BaseId) : SoloDutyAction;

    public sealed record Move(Vector3 Position) : SoloDutyAction;

    public sealed record Interact(uint BaseId) : SoloDutyAction;

    public sealed record UseAction(uint BaseId, uint ActionId, float Seconds) : SoloDutyAction;

    public sealed record Wait(float Seconds) : SoloDutyAction;

    public sealed record WaitFor(QuestSoloDutyCondition Condition, bool Holds) : SoloDutyAction;

    public sealed record WaitForObject(uint BaseId) : SoloDutyAction;

    public sealed record WaitNear(Vector3 Position, float Distance) : SoloDutyAction;

    public sealed record Dismount : SoloDutyAction;
}

/// <summary>Duties that need more than a fighting plugin, by territory.</summary>
public static class SoloDutyScripts
{
    /// <summary>The duty is entered through the duty finder's confirmation.</summary>
    public const uint ConfirmedTerritory = 1298;

    /// <summary>The plugin does everything.</summary>
    public static readonly IReadOnlyList<SoloDutyAction> Plain = [Ai(QuestSoloDutyAi.Battle)];

    private static readonly Dictionary<uint, SoloDutyAction[]> Scripts = new()
    {
        // The boss knocks the player out in the middle.
        [1052] =
        [
            Target(14643), Ai(QuestSoloDutyAi.Battle),
            Until(QuestSoloDutyCondition.Unconscious, true), new SoloDutyAction.AiOff(),
            Until(QuestSoloDutyCondition.Unconscious, false), Ai(QuestSoloDutyAi.Battle),
        ],
        [665] =
        [
            Ai(QuestSoloDutyAi.Battle), Until(QuestSoloDutyCondition.DutyActions, true),
            new SoloDutyAction.AiOff(), Ai(QuestSoloDutyAi.Passive),
        ],
        [688] =
        [
            new SoloDutyAction.WaitNear(new(352.01f, -1.45f, 288.59f), 10), new SoloDutyAction.Dismount(), Ai(QuestSoloDutyAi.Battle),
        ],
        [ConfirmedTerritory] = [Ai(QuestSoloDutyAi.Movement)],
        [701] =
        [
            Ai(QuestSoloDutyAi.Battle),
            Move(-173.63245f, 23.428497f, 67.91785f), Calm(),
            Move(-81.944534f, 17.852749f, 28.01129f), new SoloDutyAction.Wait(10),
            Move(-3.189148f, 15.807038f, -2.7008667f), Calm(),
            Move(54.61206f, 11.988899f, 0.56451416f), Target(7256), Calm(),
        ],
        [676] =
        [
            Ai(QuestSoloDutyAi.Battle),
            Move(296.57343f, -23.999998f, -46.911057f), Calm(),
            Move(252.63516f, -24f, -30.802874f), Calm(),
            Move(292.96347f, -40.000004f, -58.68649f), Calm(),
            Move(368.9174f, -39.0174f, -67.61273f), Use(2007939),
            Move(364.1259f, -39.0174f, -61.63129f), Use(2007939),
            Move(376.7352f, -39f, -72.19662f), Use(2007939),
            Move(376.9069f, -39f, -47.19531f), Use(2007939),
            Move(384.6841f, -39f, -51.21257f), Use(2007939),
            new SoloDutyAction.WaitForObject(7075),
            Move(368.9174f, -39.0174f, -67.61273f), Calm(),
            Move(376.36014f, -39f, -60.74992f), Use(2007939),
        ],
        [1244] =
        [
            Move(328.9248f, -16.66298f, -310.9581f), Use(2014395),
            Move(336.6056f, -16.60183f, -300.5593f), Use(2014403),
            Move(414.32892f, -16.524708f, -127.3352f), Ai(QuestSoloDutyAi.Battle),
            Until(QuestSoloDutyCondition.Scene, true), Until(QuestSoloDutyCondition.Scene, false),
            Target(17976), new SoloDutyAction.WaitForObject(17992), Target(17992),
        ],
        [1246] = BarThePassage(),
        [261] = Holyfist(),
    };

    public static IReadOnlyList<SoloDutyAction> Of(uint territory) => Scripts.TryGetValue(territory, out var script) ? script : Plain;

    /// <summary>Duty and territory that the quest's own data does not lead to.</summary>
    public static (uint Duty, uint Territory)? Fixed(QuestElementId quest) =>
        quest is { Kind: QuestElementKind.Quest, Value: 5325 } ? (1045, ConfirmedTerritory) : null;

    private static SoloDutyAction[] BarThePassage()
    {
        var script = new List<SoloDutyAction> { Until(QuestSoloDutyCondition.Scene, false), Ai(QuestSoloDutyAi.Battle) };
        foreach (var z in new[] { -300f, -300f, -300f, -267f, 81f, 106f, 364f })
        {
            for (var round = 0; round < 3; round++)
            {
                script.Add(new SoloDutyAction.Wait(5));
                script.Add(Calm());
            }

            script.Add(Move(0, 0, z));
        }

        script.Add(Target(18032));
        return [.. script];
    }

    private static SoloDutyAction[] Holyfist()
    {
        var script = new List<SoloDutyAction>();
        for (var round = 0; round < 3; round++)
        {
            foreach (var action in new uint[] { 53, 54, 56 })
                script.Add(new SoloDutyAction.UseAction(879, action, 3));
        }

        script.Add(Ai(QuestSoloDutyAi.Battle));
        return [.. script];
    }

    private static SoloDutyAction.Ai Ai(QuestSoloDutyAi mode) => new(mode);

    private static SoloDutyAction.SetTarget Target(uint id) => new(id);

    private static SoloDutyAction.Move Move(float x, float y, float z) => new(new Vector3(x, y, z));

    private static SoloDutyAction.Interact Use(uint id) => new(id);

    private static SoloDutyAction.WaitFor Until(QuestSoloDutyCondition condition, bool holds) => new(condition, holds);

    private static SoloDutyAction.WaitFor Calm() => new(QuestSoloDutyCondition.InCombat, false);
}
