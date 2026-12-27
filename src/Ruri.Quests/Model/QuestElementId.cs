using System;
using System.Globalization;

namespace Ruri.Quests.Model;

/// <summary>Which list an element id belongs to.</summary>
public enum QuestElementKind
{
    /// <summary>A row of the game's Quest sheet (key "4601").</summary>
    Quest,

    /// <summary>Allied society daily group (key "A7").</summary>
    AlliedSociety,

    /// <summary>Custom delivery client (key "S1").</summary>
    CustomDelivery,

    /// <summary>Unlock chain (key "U506").</summary>
    UnlockLink,
}

/// <summary>Key of one quest path.</summary>
public readonly record struct QuestElementId(QuestElementKind Kind, ushort Value) : IComparable<QuestElementId>
{
    /// <summary>Offset between a quest's short id and its Quest sheet row.</summary>
    public const uint QuestRowOffset = 65536;

    /// <summary>Quest sheet row, or null when the element is not a quest.</summary>
    public uint? QuestRowId => Kind == QuestElementKind.Quest ? QuestRowOffset + Value : null;

    public static QuestElementId Quest(ushort value) => new(QuestElementKind.Quest, value);

    /// <summary>Accepts both the short id (4601) and the sheet row (70137).</summary>
    public static QuestElementId? FromQuestRow(uint id) => id switch
    {
        0 or QuestRowOffset => null,
        < QuestRowOffset => Quest((ushort)id),
        < QuestRowOffset * 2 => Quest((ushort)(id - QuestRowOffset)),
        _ => null,
    };

    public static bool TryParse(string? key, out QuestElementId id)
    {
        id = default;
        if (string.IsNullOrEmpty(key))
            return false;
        QuestElementKind? kind = key[0] switch
        {
            'A' => QuestElementKind.AlliedSociety,
            'S' => QuestElementKind.CustomDelivery,
            'U' => QuestElementKind.UnlockLink,
            >= '0' and <= '9' => QuestElementKind.Quest,
            _ => null,
        };
        if (kind is not { } known)
            return false;
        var digits = known == QuestElementKind.Quest ? key.AsSpan() : key.AsSpan(1);
        if (!ushort.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value == 0)
            return false;
        id = new QuestElementId(known, value);
        return true;
    }

    public int CompareTo(QuestElementId other) =>
        Kind != other.Kind ? Kind.CompareTo(other.Kind) : Value.CompareTo(other.Value);

    /// <summary>The key used in the data file.</summary>
    public override string ToString() => Kind switch
    {
        QuestElementKind.AlliedSociety => $"A{Value}",
        QuestElementKind.CustomDelivery => $"S{Value}",
        QuestElementKind.UnlockLink => $"U{Value}",
        _ => Value.ToString(CultureInfo.InvariantCulture),
    };
}
