using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ruri.Core.Models;

namespace Ruri.Infrastructure.Presets;

/// <summary>
/// Atomic JSON storage for preset documents. A malformed existing file disables saving until
/// the process is restarted, preventing a later UI action from silently erasing user data.
/// </summary>
public sealed class PresetFileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private bool _canSave = true;

    public PresetFileStore(string path)
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? throw new ArgumentException("A preset file path is required.", nameof(path))
            : path;
    }

    public PresetLoadResult Load()
    {
        if (!File.Exists(_path))
        {
            _canSave = true;
            return new PresetLoadResult([], true, null);
        }

        try
        {
            using var stream = File.OpenRead(_path);
            var documents = JsonSerializer.Deserialize<List<PresetDocument>>(stream, JsonOptions) ?? [];
            _canSave = true;
            return new PresetLoadResult(documents, true, null);
        }
        catch (JsonException ex)
        {
            _canSave = false;
            return new PresetLoadResult([], false, $"方案文件无法解析：{ex.Message}");
        }
        catch (IOException ex)
        {
            _canSave = false;
            return new PresetLoadResult([], false, $"方案文件无法读取：{ex.Message}");
        }
    }

    public void Save(IEnumerable<PresetDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        if (!_canSave)
            throw new InvalidOperationException("方案文件处于损坏保护状态，未覆盖原文件。");

        var parent = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var ordered = documents
            .Select(static document => document.DeepCopy())
            .OrderBy(static document => document.Name, StringComparer.Ordinal)
            .ToList();
        var temporaryPath = _path + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(ordered, JsonOptions);
            File.WriteAllText(temporaryPath, json);
            if (File.Exists(_path))
                File.Replace(temporaryPath, _path, null);
            else
                File.Move(temporaryPath, _path);
            _canSave = true;
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}
