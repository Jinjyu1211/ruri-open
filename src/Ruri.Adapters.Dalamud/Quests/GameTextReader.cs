using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;
using Ruri.Quests.Dialogue;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Turns game strings into the plain texts and patterns the dialogue matcher compares.</summary>
public static class GameTextReader
{
    /// <summary>Text of a window: line breaks stay, spaces and hyphens become plain characters, other macros go.</summary>
    public static string WindowText(ReadOnlySeStringSpan text)
    {
        var result = new StringBuilder();
        foreach (var payload in text)
        {
            if (payload.Type == ReadOnlySePayloadType.Text)
                result.Append(Encoding.UTF8.GetString(payload.Body));
            else if (payload.Type == ReadOnlySePayloadType.Macro)
                result.Append(payload.MacroCode == MacroCode.NewLine ? "\n" : Literal(payload.MacroCode));
        }

        return result.ToString();
    }

    public static unsafe string WindowText(byte* text) => text == null ? string.Empty : WindowText(new ReadOnlySeStringSpan(text));

    /// <summary>Text of a sheet: line breaks and macros left out.</summary>
    public static string SheetText(ReadOnlySeString text) => WindowText(text.AsSpan()).Replace("\n", string.Empty, StringComparison.Ordinal);

    /// <summary>The literal parts of a sheet text and the places of its macros.</summary>
    public static IReadOnlyList<(string Text, bool IsMacro)> Fragments(ReadOnlySeString text)
    {
        var result = new List<(string, bool)>();
        foreach (var payload in text)
        {
            if (payload.Type == ReadOnlySePayloadType.Text)
                result.Add((Encoding.UTF8.GetString(payload.Body.Span), false));
            else if (payload.Type == ReadOnlySePayloadType.Macro)
                result.Add((string.Empty, true));
        }

        return result;
    }

    /// <summary>The text has macros whose result depends on the game (not just line breaks, spaces and hyphens).</summary>
    public static bool HasDynamicMacros(ReadOnlySeString text)
        => text.Any(static payload => payload.Type == ReadOnlySePayloadType.Macro
                                      && payload.MacroCode is not (MacroCode.NewLine or MacroCode.SoftHyphen)
                                      && Literal(payload.MacroCode).Length == 0);

    public static QuestGameText GameText(ReadOnlySeString text, string? evaluated)
    {
        var plain = SheetText(text);
        IReadOnlyList<string> texts = string.IsNullOrEmpty(evaluated) || evaluated == plain ? [plain] : [plain, evaluated];
        return new QuestGameText(texts, QuestTextMatch.PatternOf(Fragments(text)));
    }

    private static string Literal(MacroCode code) => code switch
    {
        MacroCode.NonBreakingSpace => " ",
        MacroCode.Hyphen => "-",
        _ => string.Empty,
    };
}
