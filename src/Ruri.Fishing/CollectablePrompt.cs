using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Ruri.Fishing;

/// <summary>
/// With Collector's Glove on, every collectable catch asks "确定要将下列道具收为收藏品吗？ 收藏价值：N" before it
/// goes into the bag (Addon rows 1463 and 3815, CN client 2026.11.03); nothing else can be done until it is answered.
/// </summary>
public static partial class CollectablePrompt
{
    /// <summary>Collectability in the question, or null when the text is another question.</summary>
    public static int? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("收为收藏品", StringComparison.Ordinal))
            return null;
        var match = Value().Match(text);
        return match.Success
            && int.TryParse(match.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
    }

    /// <summary>A catch nobody takes would only fill a bag slot: collectables do not stack.</summary>
    public static bool Keep(int collectability, int minimum) => collectability >= minimum;

    // NodeText may hold colour payloads between the label and the number; none of their bytes is a digit run
    // after the colon, so anything up to the first digit is skipped.
    [GeneratedRegex(@"收藏价值\s*[：:][^0-9]{0,40}([0-9][0-9,]*)", RegexOptions.CultureInvariant)]
    private static partial Regex Value();
}
