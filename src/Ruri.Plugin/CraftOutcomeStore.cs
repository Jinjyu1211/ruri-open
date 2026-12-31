using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Ruri.Core.Models;

namespace Ruri;

/// <summary>Atomic, corruption-safe JSON storage for the diagnostics craft outcome log.</summary>
internal sealed class CraftOutcomeStore(string path, int limit)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private bool _canSave = true;

    public IReadOnlyList<CraftOutcomeRecord> Load()
    {
        if (!File.Exists(path))
        {
            _canSave = true;
            return Array.Empty<CraftOutcomeRecord>();
        }

        try
        {
            using var stream = File.OpenRead(path);
            var entries = JsonSerializer.Deserialize<List<CraftOutcomeRecord>>(stream, JsonOptions) ?? [];
            _canSave = true;
            return entries
                .Where(static entry => entry is not null)
                .OrderByDescending(static entry => entry.OccurredUtc)
                .Take(limit)
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _canSave = false;
            return Array.Empty<CraftOutcomeRecord>();
        }
    }

    public void Append(CraftOutcomeRecord entry)
    {
        var entries = Load().ToList();
        entries.Insert(0, entry);
        Save(entries.Take(limit).ToList());
    }

    public void Save(IReadOnlyList<CraftOutcomeRecord> entries)
    {
        if (!_canSave)
            throw new InvalidOperationException("制作记录文件损坏，已暂停写入以避免覆盖原始数据。");

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(entries.Take(limit).ToList(), JsonOptions));
        if (File.Exists(path))
            File.Replace(temporary, path, null);
        else
            File.Move(temporary, path);
    }
}
