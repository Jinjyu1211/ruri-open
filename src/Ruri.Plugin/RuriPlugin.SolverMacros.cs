using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Ruri.Core.Models;

namespace Ruri;

public sealed partial class RuriPlugin
{
    private SolverMacroStore? _solverMacroStore;

    private SolverMacroStore SolverMacroStore
        => _solverMacroStore ??= new SolverMacroStore(
            Path.Combine(_pluginInterface.GetPluginConfigDirectory(), "solver-macros.json"));

    internal IReadOnlyList<SolverMacroEntry> LoadSolverMacros() => SolverMacroStore.Load();

    internal void SaveSolverMacros(IReadOnlyList<SolverMacroEntry> macros)
        => SolverMacroStore.Save(macros);
}

/// <summary>Atomic, fail-closed JSON storage for the local solver macro cache.</summary>
internal sealed class SolverMacroStore(string path)
{
    private const int Limit = 200;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private bool _canSave = true;

    public IReadOnlyList<SolverMacroEntry> Load()
    {
        if (!File.Exists(path))
        {
            _canSave = true;
            return Array.Empty<SolverMacroEntry>();
        }

        try
        {
            using var stream = File.OpenRead(path);
            var entries = JsonSerializer.Deserialize<List<SolverMacroEntry>>(stream, JsonOptions) ?? [];
            _canSave = true;
            return entries
                .Where(static entry => entry is not null && !string.IsNullOrWhiteSpace(entry.MacroText))
                .Take(Limit)
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _canSave = false;
            return Array.Empty<SolverMacroEntry>();
        }
    }

    public void Save(IReadOnlyList<SolverMacroEntry> entries)
    {
        if (!_canSave)
            throw new InvalidOperationException("求解器宏缓存文件损坏，已暂停写入以避免覆盖原始数据。");

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        var temporary = path + ".tmp";
        var ordered = entries
            .Where(static entry => !string.IsNullOrWhiteSpace(entry.MacroText))
            .Take(Limit)
            .ToList();
        File.WriteAllText(temporary, JsonSerializer.Serialize(ordered, JsonOptions));
        if (File.Exists(path))
            File.Replace(temporary, path, null);
        else
            File.Move(temporary, path);
    }
}
