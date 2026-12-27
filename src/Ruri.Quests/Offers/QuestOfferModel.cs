using System;
using System.Collections.Generic;

namespace Ruri.Quests.Offers;

/// <summary>How a list of conditions of a quest is joined (values of the Quest sheet).</summary>
public enum QuestJoin : byte
{
    None = 0,
    All = 1,
    AtLeastOne = 2,
}

/// <param name="Sequence">Not 0: being accepted and at this sequence is enough.</param>
public readonly record struct QuestPrerequisite(ushort Quest, byte Sequence = 0);

/// <summary>What the client sheets say about accepting a quest (short quest ids).</summary>
public sealed record QuestOffer
{
    public required ushort Id { get; init; }

    public required string Name { get; init; }

    public int Level { get; init; }

    /// <summary>ClassJob rows that can accept it; empty = every class.</summary>
    public IReadOnlyList<uint> Classes { get; init; } = [];

    public byte Expansion { get; init; }

    public bool Repeatable { get; init; }

    /// <summary>QuestRepeatFlag row (weekly and similar); 0 = none.</summary>
    public byte RepeatFlag { get; init; }

    /// <summary>BeastTribe row; 0 = none.</summary>
    public uint Tribe { get; init; }

    public byte TribeRank { get; init; }

    /// <summary>Group of the daily; 3 = at most one of the group a day.</summary>
    public byte DailyPool { get; init; }

    /// <summary>Data id of the npc that offers it.</summary>
    public uint Issuer { get; init; }

    public byte GrandCompany { get; init; }

    public byte GrandCompanyRank { get; init; }

    public IReadOnlyList<QuestPrerequisite> Previous { get; init; } = [];

    public QuestJoin PreviousJoin { get; init; } = QuestJoin.All;

    /// <summary>Quests that rule this one out once they are done.</summary>
    public IReadOnlyList<ushort> Locks { get; init; } = [];

    public QuestJoin LocksJoin { get; init; }

    /// <summary>InstanceContent rows that have to be cleared.</summary>
    public IReadOnlyList<uint> Duties { get; init; } = [];

    public QuestJoin DutiesJoin { get; init; } = QuestJoin.All;

    /// <summary>Required postmoogle level.</summary>
    public byte DeliveryLevel { get; init; }

    public uint Mount { get; init; }

    public uint Festival { get; init; }

    /// <summary>Eorzea time (hhmm) it is offered from and to; both 0 = always.</summary>
    public ushort BellStart { get; init; }

    public ushort BellEnd { get; init; }

    /// <summary>SatisfactionNpc row; 0 = none.</summary>
    public uint SatisfactionNpc { get; init; }

    public byte SatisfactionLevel { get; init; }

    /// <summary>1 Limsa Lominsa, 2 Gridania, 3 Ul'dah; 0 = any.</summary>
    public byte StartTown { get; init; }
}

public readonly record struct TribeStanding(int Rank, int Reputation, int Needed);

/// <summary>What the game knows about the character. Null = not loaded.</summary>
public interface IQuestOfferState
{
    bool IsAccepted(ushort quest);

    bool IsCompleted(ushort quest);

    byte Sequence(ushort quest);

    bool IsDailyCompleted(ushort quest);

    /// <summary>Whether the society offers the daily today.</summary>
    bool IsDailyOffered(QuestOffer quest);

    bool IsRepeatFlagSet(byte flag);

    byte MaxExpansion { get; }

    int MaxLevel { get; }

    /// <summary>Best unsynced level among the classes; of all classes when the list is empty.</summary>
    int BestLevel(IReadOnlyList<uint> classes);

    uint FirstClass { get; }

    byte StartTown { get; }

    byte GrandCompany { get; }

    byte GrandCompanyRank { get; }

    TribeStanding Tribe(uint tribe);

    byte DeliveryLevel { get; }

    /// <summary>Crystarium delivery quests the server has opened; null = not loaded.</summary>
    IReadOnlySet<ushort>? OpenCrystariumQuests { get; }

    bool HasRetainers { get; }

    bool? IsAchievementComplete(int achievement);

    bool IsMountUnlocked(uint mount);

    bool IsUnlockLinkUnlocked(uint link);

    bool IsDutyCompleted(uint instanceContent);

    int SatisfactionRank(uint npc);

    bool IsFestivalActive(uint festival);

    int ChocoboRank { get; }

    int? DomanEnclaveMilestone { get; }

    /// <summary>Hours * 100 + minutes.</summary>
    int EorzeaTime { get; }

    string QuestName(ushort quest);

    string ClassNames(IReadOnlyList<uint> classes);
}
