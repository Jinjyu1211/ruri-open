namespace Ruri.Quests.Model;

/// <summary>Number of work variables a quest has.</summary>
public static class QuestVariableCount
{
    public const int Value = 6;
}

/// <summary>
/// Completion pattern of one quest variable. An unset nibble is ignored; a plain number in the
/// data sets both nibbles.
/// </summary>
public readonly record struct QuestVariableFlag(byte? High, byte? Low, QuestFlagMode Mode = QuestFlagMode.Bits)
{
    public static QuestVariableFlag FromByte(byte value) => new((byte)(value >> 4), (byte)(value & 0x0F));

    private int Mask => ((High ?? 0) << 4) | (Low ?? 0);

    /// <summary>False for a bit mask of zero: it holds for every value, so it proves nothing.</summary>
    public bool IsMeaningful => Mode == QuestFlagMode.Exact || Mask != 0;

    public bool Matches(byte variable) => Mode == QuestFlagMode.Exact
        ? new QuestVariableValue(High, Low).Matches(variable)
        : (variable & Mask) == Mask;
}

/// <summary>One accepted value of a quest variable; unset nibbles are ignored.</summary>
public readonly record struct QuestVariableValue(byte? High, byte? Low)
{
    public static QuestVariableValue FromByte(byte value) => new((byte)(value >> 4), (byte)(value & 0x0F));

    public bool Matches(byte variable) =>
        (High is not null || Low is not null)
        && (High is not { } high || variable >> 4 == high)
        && (Low is not { } low || (variable & 0x0F) == low);
}
