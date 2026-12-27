using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>Numbers the game keeps about the last action or cast.</summary>
public readonly record struct QuestActionProgress(ushort LastUsedSequence, ushort LastHandledSequence, float CastElapsed, float CastTotal);

public enum QuestActionVerdict
{
    /// <summary>Nothing was cast or used since.</summary>
    Nothing,
    Running,
    Completed,
    Interrupted,
}

/// <summary>Reads from two snapshots what became of an action.</summary>
public static class QuestActionProgressRules
{
    private const float CastEpsilon = 0.001f;

    /// <param name="castSeen">The player was seen casting since <paramref name="before"/>.</param>
    /// <param name="casting">The player is casting now.</param>
    public static QuestActionVerdict Judge(QuestActionProgress before, QuestActionProgress now, bool castSeen, bool casting)
    {
        if (casting)
            return QuestActionVerdict.Running;
        var used = now.LastUsedSequence != before.LastUsedSequence;
        if (!used && !castSeen)
            return QuestActionVerdict.Nothing;
        var handled = used && now.LastHandledSequence == now.LastUsedSequence;
        if (now.CastTotal > 0 && now.CastElapsed > 0 && MathF.Abs(now.CastElapsed - now.CastTotal) < CastEpsilon)
            return !used || handled ? QuestActionVerdict.Completed : QuestActionVerdict.Running;
        if (handled)
            return QuestActionVerdict.Completed;
        return castSeen && now.CastElapsed == 0 && now.CastTotal > 0 ? QuestActionVerdict.Interrupted : QuestActionVerdict.Running;
    }
}

/// <summary>What the interaction steps need beyond <see cref="Engine.IQuestGame"/>. Implementations marshal to the game thread.</summary>
public interface IQuestInteractionGame
{
    Task<QuestActionProgress> ActionProgressAsync(CancellationToken ct);

    /// <summary>The action that is used instead at the moment (combos, mudra, upgrades).</summary>
    Task<uint> AdjustedActionAsync(uint actionId, CancellationToken ct);

    /// <summary>Goes under water from the surface.</summary>
    Task<bool> DiveAsync(CancellationToken ct);

    Task<bool> IsEquippedAsync(uint itemId, CancellationToken ct);

    /// <summary>Moves a worn item into its armoury part; false when it is not worn or there is no room.</summary>
    Task<bool> UnequipItemAsync(uint itemId, CancellationToken ct);

    Task<bool> IsTaxiStandUnlockedAsync(uint taxiStandId, CancellationToken ct);

    /// <summary>The aetheryte is neither free nor favoured, and there is a place for it.</summary>
    Task<bool> CanRegisterAetheryteAsync(uint aetheryteId, CancellationToken ct);
}

/// <summary>Takes the quest a hand-in names as the next one.</summary>
public interface IQuestNextSink
{
    void SetNext(QuestElementId current, QuestElementId next);
}

/// <summary>Tells the player that they have to do something.</summary>
public interface IQuestNotifier
{
    void NeedsPlayer(string text);
}

/// <summary>Makes the sniping minigame count as hit while it is armed.</summary>
public interface IQuestSnipe
{
    /// <summary>Arms it until the result is disposed; null when this client does not allow it.</summary>
    Task<IDisposable?> ArmAsync(CancellationToken ct);
}

/// <summary>Player's choices for the interaction steps.</summary>
public sealed record QuestInteractionSettings
{
    /// <summary>Put on the recommended gear before fights and duties.</summary>
    public bool EquipBeforeFights { get; init; } = true;

    /// <summary>Change back to the class a quest was accepted with.</summary>
    public bool KeepAcceptedClass { get; init; } = true;

    public bool RunDuties { get; init; } = true;

    /// <summary>Run duties unrestricted when the level allows it.</summary>
    public bool UnrestrictedDuties { get; init; } = true;

    public bool RunSoloDuties { get; init; } = true;

    /// <summary>ContentFinderCondition ids that are run although the data does not allow it.</summary>
    public IReadOnlySet<uint> AllowedDuties { get; init; } = new HashSet<uint>();

    /// <summary>ContentFinderCondition ids that are never run.</summary>
    public IReadOnlySet<uint> BlockedDuties { get; init; } = new HashSet<uint>();
}

/// <summary>Place of a worn item.</summary>
public enum QuestArmouryPart
{
    MainHand,
    OffHand,
    Head,
    Body,
    Hands,
    Waist,
    Legs,
    Feet,
    Ears,
    Neck,
    Wrists,
    Rings,
    SoulCrystal,
}

/// <summary>Where the game puts worn items.</summary>
/// <param name="Slots">Slots of the equipped container.</param>
public sealed record QuestEquipSlot(IReadOnlyList<int> Slots, QuestArmouryPart Armoury);

/// <summary>Slots by EquipSlotCategory row.</summary>
public static class QuestEquipSlots
{
    private static readonly QuestArmouryPart[] Parts =
    [
        QuestArmouryPart.MainHand, QuestArmouryPart.OffHand, QuestArmouryPart.Head, QuestArmouryPart.Body, QuestArmouryPart.Hands,
        QuestArmouryPart.Waist, QuestArmouryPart.Legs, QuestArmouryPart.Feet, QuestArmouryPart.Ears, QuestArmouryPart.Neck, QuestArmouryPart.Wrists,
    ];

    /// <summary>Null when the category is not gear. Pieces that cover several places go to their main one.</summary>
    public static QuestEquipSlot? Of(uint category) => category switch
    {
        >= 1 and <= 11 => Single((int)category - 1),
        12 => new([11, 12], QuestArmouryPart.Rings),
        13 => Single(0),
        // Body pieces that cover head, hands, legs or feet as well.
        15 or 16 or 19 or 20 or 21 or 22 => Single(3),
        17 => new([13], QuestArmouryPart.SoulCrystal),
        // Legs and feet in one piece.
        18 => Single(6),
        _ => null,
    };

    private static QuestEquipSlot Single(int slot) => new([slot], Parts[slot]);
}
