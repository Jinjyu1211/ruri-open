using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Ruri.Fishing;

/// <summary>
/// Bite wait times Ruri has observed, per (bait or mooch fish, caught fish). Learned from the
/// player's own catches instead of shipped data; a window is trusted after enough samples.
/// </summary>
public sealed class BiteTimeBook
{
    /// <summary>Samples needed before a window is used for filtering.</summary>
    public const int MinSamples = 8;

    /// <summary>Slack added on both sides of the observed range, in seconds.</summary>
    public const double Margin = 1.0;

    private const int MaxSamplesPerKey = 64;

    private readonly Dictionary<(uint Source, uint Fish), List<double>> _samples = new();
    private readonly object _sync = new();

    public bool IsDirty { get; private set; }

    public void Record(uint source, uint fish, double seconds)
    {
        if (source == 0 || fish == 0 || seconds <= 0 || seconds > 600)
            return;
        lock (_sync)
        {
            if (!_samples.TryGetValue((source, fish), out var list))
                _samples[(source, fish)] = list = new List<double>();
            if (list.Count >= MaxSamplesPerKey)
                list.RemoveAt(0);
            list.Add(seconds);
            IsDirty = true;
        }
    }

    /// <summary>Observed wait window (with margin) once <see cref="MinSamples"/> catches were seen.</summary>
    public bool TryGetWindow(uint source, uint fish, out double min, out double max)
    {
        min = max = 0;
        lock (_sync)
        {
            if (!_samples.TryGetValue((source, fish), out var list) || list.Count < MinSamples)
                return false;
            min = double.MaxValue;
            foreach (var value in list)
            {
                min = Math.Min(min, value);
                max = Math.Max(max, value);
            }
        }

        min = Math.Max(0, min - Margin);
        max += Margin;
        return true;
    }

    public int SampleCount(uint source, uint fish)
    {
        lock (_sync)
            return _samples.TryGetValue((source, fish), out var list) ? list.Count : 0;
    }

    public void Load(string path)
    {
        if (!File.Exists(path))
            return;
        var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [];
        lock (_sync)
        {
            _samples.Clear();
            foreach (var entry in entries)
                if (entry.Source != 0 && entry.Fish != 0 && entry.Seconds is { Count: > 0 })
                    _samples[(entry.Source, entry.Fish)] = new List<double>(entry.Seconds);
            IsDirty = false;
        }
    }

    public void Save(string path)
    {
        List<Entry> entries;
        lock (_sync)
        {
            entries = new List<Entry>(_samples.Count);
            foreach (var ((source, fish), list) in _samples)
                entries.Add(new Entry { Source = source, Fish = fish, Seconds = new List<double>(list) });
            IsDirty = false;
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries));
        File.Move(temp, path, overwrite: true);
    }

    private sealed class Entry
    {
        public uint Source { get; set; }
        public uint Fish { get; set; }
        public List<double> Seconds { get; set; } = [];
    }
}
