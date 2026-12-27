using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Quests.Model;

namespace Ruri.Quests.Dialogue;

/// <summary>A text of the client's sheets, prepared for comparing with what a window shows.</summary>
/// <param name="Texts">
/// Plain forms: with its macros left out, and (when the client can evaluate them) with the macros
/// replaced by what they show.
/// </param>
/// <param name="Pattern">Regular expression: the literal parts, with "(.*)" for every macro.</param>
public sealed record QuestGameText(IReadOnlyList<string> Texts, string Pattern)
{
    /// <summary>Nothing in it at all; a text of macros only is not empty.</summary>
    public bool IsEmpty => Texts.All(string.IsNullOrWhiteSpace) && Pattern.Replace(QuestTextMatch.AnySpace, string.Empty, StringComparison.Ordinal).Length == 0;

    /// <summary>A text without macros.</summary>
    public static QuestGameText Plain(string text) => new([text], QuestTextMatch.PatternOf([(text, false)]));

    public override string ToString() => Texts.Count == 0 ? string.Empty : Texts[^1];
}

/// <summary>Confirmation and menu label of one way to another territory (Warp sheet).</summary>
public sealed record QuestWarpText(string Question, string Name);

/// <summary>Texts of the running client in its own language; null or empty when there is no such row.</summary>
public interface IQuestTextSource
{
    /// <summary>Dialogue sheet of a quest, "quest/046/…_04601".</summary>
    string? QuestSheet(QuestElementId quest);

    string? QuestName(QuestElementId quest);

    /// <summary>Text of a key in a dialogue sheet.</summary>
    QuestGameText? Key(string sheet, string key);

    /// <summary>Text of a row, for the sheets named in the quest data and the dialogue sheets.</summary>
    QuestGameText? Row(string sheet, uint rowId);

    /// <summary>Texts of a dialogue sheet whose key contains <paramref name="keyPart"/>.</summary>
    IReadOnlyList<QuestGameText> KeysContaining(string sheet, string keyPart);

    /// <summary>Ways to a territory.</summary>
    IReadOnlyList<QuestWarpText> WarpsTo(uint territory);

    /// <summary>Place name of a territory.</summary>
    string? TerritoryName(uint territory);
}

/// <summary>A text a window is expected to show.</summary>
public readonly record struct QuestExpectedText(QuestGameText Text, bool IsPattern)
{
    public bool Matches(string? actual) => IsPattern
        ? QuestTextMatch.MatchesPattern(Text.Pattern, actual)
        : Text.Texts.Any(text => QuestTextMatch.MatchesText(text, actual));
}
