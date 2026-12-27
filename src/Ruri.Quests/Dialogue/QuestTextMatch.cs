using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Ruri.Quests.Dialogue;

/// <summary>
/// Comparison of game texts: macro literals, dash variants, icon glyphs and whitespace do not
/// count. A window text matches as a whole, without its line breaks, or with its first line only.
/// </summary>
public static partial class QuestTextMatch
{
    private const string AnyText = "(.*)";
    internal const string AnySpace = @"\s*";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    [GeneratedRegex("<[^<>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex MacroLiteral();

    /// <summary>Comparable form of a plain text.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        // Macro literals nest ("<sheet(PlaceName,<sheet(..)>)>"): the innermost go first.
        var previous = -1;
        while (text.Length != previous)
        {
            previous = text.Length;
            text = MacroLiteral().Replace(text, string.Empty);
        }

        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (!char.IsWhiteSpace(c) && !IsIgnored(c))
                result.Append(Dash(c));
        }

        return result.ToString();
    }

    public static bool MatchesText(string? expected, string? actual)
    {
        var wanted = Normalize(expected);
        if (wanted.Length == 0 || string.IsNullOrEmpty(actual))
            return false;
        return Normalize(actual) == wanted || Normalize(FirstLine(actual)) == wanted;
    }

    /// <summary>Substring match of a pattern made by <see cref="PatternOf"/>.</summary>
    public static bool MatchesPattern(string? pattern, string? actual)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(actual))
            return false;
        try
        {
            var flat = FlattenForPattern(actual);
            return IsMatch(flat)
                   || IsMatch(flat.Replace("\n", string.Empty, StringComparison.Ordinal))
                   || IsMatch(FirstLine(flat));
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }

        bool IsMatch(string text) => Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, Timeout);
    }

    /// <summary>Whether a pattern asks for any literal text at all ("(.*)" alone matches everything).</summary>
    public static bool HasLiteral(string pattern)
        => pattern.Replace(AnyText, string.Empty, StringComparison.Ordinal).Replace(AnySpace, string.Empty, StringComparison.Ordinal).Length > 0;

    /// <summary>Pattern of a text given as fragments: literal text, or a macro (whose text is ignored).</summary>
    public static string PatternOf(IEnumerable<(string Text, bool IsMacro)> fragments)
    {
        ArgumentNullException.ThrowIfNull(fragments);
        var pattern = new StringBuilder();
        foreach (var (text, isMacro) in fragments)
        {
            if (isMacro)
            {
                pattern.Append(AnyText);
                continue;
            }

            var space = false;
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    if (!space)
                        pattern.Append(AnySpace);
                    space = true;
                    continue;
                }

                space = false;
                if (!IsIgnored(c))
                    pattern.Append(Regex.Escape(Dash(c).ToString()));
            }
        }

        return pattern.ToString();
    }

    private static string FlattenForPattern(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))
        {
            if (!IsIgnored(c))
                result.Append(c is '\n' ? c : char.IsWhiteSpace(c) ? ' ' : Dash(c));
        }

        return result.ToString();
    }

    private static string FirstLine(string text)
    {
        var end = text.IndexOfAny(['\n', '\r']);
        return end < 0 ? text : text[..end];
    }

    /// <summary>Hyphen, non-breaking hyphen and en dash are written differently in sheets and windows.</summary>
    private static char Dash(char c) => c is '‐' or '‑' or '–' ? '-' : c;

    /// <summary>Soft hyphen, control characters and the game's icon glyphs (private use area).</summary>
    private static bool IsIgnored(char c) => c is '­' or (>= '' and <= '') || (char.IsControl(c) && !char.IsWhiteSpace(c));
}
