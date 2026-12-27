using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace Ruri.Ui.Policy;

/// <summary>One version of the embedded changelog (Data/changelog.json).</summary>
/// <param name="Version">Null for the next version (<c>"next"</c>).</param>
internal sealed record ChangelogEntry(
    Version? Version,
    string Date,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Improved,
    IReadOnlyList<string> Fixed)
{
    /// <summary>(label, lines) of the groups that have lines.</summary>
    public IEnumerable<(string Label, IReadOnlyList<string> Lines)> Groups
    {
        get
        {
            if (Added.Count > 0)
                yield return ("新增", Added);
            if (Improved.Count > 0)
                yield return ("优化", Improved);
            if (Fixed.Count > 0)
                yield return ("修复", Fixed);
        }
    }
}

internal static class Changelog
{
    public const string ResourceName = "Ruri.changelog.json";
    private const string Next = "next";

    private sealed record Row(string? Version, string? Date, List<string?>? Added, List<string?>? Improved, List<string?>? Fixed);

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private static readonly Lazy<IReadOnlyList<ChangelogEntry>> Embedded = new(static () =>
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
            if (stream is null)
                return [];
            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception)
        {
            // A broken file must not take the main window down; the page says there is nothing.
            return [];
        }
    });

    /// <summary>Newest first; the next version, when there is one, on top.</summary>
    public static IReadOnlyList<ChangelogEntry> Entries => Embedded.Value;

    /// <summary>Throws <see cref="FormatException"/> / <see cref="JsonException"/> for a file that is not right.</summary>
    public static IReadOnlyList<ChangelogEntry> Parse(string json)
    {
        var entries = (JsonSerializer.Deserialize<List<Row?>>(json, Options) ?? []).Select(Read).ToArray();
        if (entries.Select(static entry => entry.Version).Distinct().Count() != entries.Length)
            throw new FormatException("更新内容里有重复的版本。");
        return entries.OrderByDescending(static entry => entry.Version is null).ThenByDescending(static entry => entry.Version).ToArray();
    }

    private static ChangelogEntry Read(Row? row)
    {
        Version? version = null;
        if (row is null || (!string.Equals(row.Version, Next, StringComparison.OrdinalIgnoreCase) && (version = ParseVersion(row.Version)) is null))
            throw new FormatException($"更新内容的版本不对：{row?.Version}");
        return new(version, row.Date?.Trim() ?? string.Empty, Lines(row.Added), Lines(row.Improved), Lines(row.Fixed));
    }

    private static string[] Lines(List<string?>? lines)
        => lines is null ? [] : lines.Where(static line => !string.IsNullOrWhiteSpace(line)).Select(static line => line!.Trim()).ToArray();

    /// <summary>"v0.1.9.1" / "0.1.10" → four numbers; null when it is not a version.</summary>
    public static Version? ParseVersion(string? text)
        => Version.TryParse(text?.Trim().TrimStart('v', 'V'), out var version) ? Normalize(version) : null;

    public static Version Normalize(Version version)
        => new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    public static string Label(Version version) => "v" + Normalize(version).ToString(4);

    /// <summary>The notes of the next version belong to the running one once that is newer than all listed versions.</summary>
    public static bool NextIsCurrent(IReadOnlyList<ChangelogEntry> entries, Version current)
        => entries.All(entry => entry.Version is null || entry.Version < Normalize(current));

    public static bool IsCurrent(ChangelogEntry entry, IReadOnlyList<ChangelogEntry> entries, Version current)
        => entry.Version is { } version ? version == Normalize(current) : NextIsCurrent(entries, current);

    public static string Title(ChangelogEntry entry, IReadOnlyList<ChangelogEntry> entries, Version current)
        => entry.Version is { } version ? Label(version) : NextIsCurrent(entries, current) ? Label(current) : "下个版本";

    /// <summary>What the configuration keeps once the notes were opened: the version, with "+" while unreleased notes are on top.</summary>
    public static string Stamp(IReadOnlyList<ChangelogEntry> entries, Version current)
        => Normalize(current).ToString(4) + (entries.Any(static entry => entry.Version is null) && !NextIsCurrent(entries, current) ? "+" : string.Empty);

    /// <summary>True until the notes for this version were opened. Going back to an older version does not ask again.</summary>
    public static bool HasUnseen(string? seen, IReadOnlyList<ChangelogEntry> entries, Version current)
    {
        if (entries.Count == 0)
            return false;
        var opened = ReadStamp(seen);
        return opened.Version is null || opened.CompareTo(ReadStamp(Stamp(entries, current))) < 0;
    }

    private static (Version? Version, bool Next) ReadStamp(string? stamp)
    {
        var text = stamp?.Trim() ?? string.Empty;
        return (ParseVersion(text.TrimEnd('+')), text.EndsWith('+'));
    }
}
