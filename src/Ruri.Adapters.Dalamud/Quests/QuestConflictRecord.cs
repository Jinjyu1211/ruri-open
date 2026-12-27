using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>What ruri has switched off in other plugins, and in which run of the game.</summary>
public sealed record QuestConflictRecord(string Game, IReadOnlyList<string> Modules, IReadOnlyList<string> Features)
{
    public static QuestConflictRecord? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<QuestConflictRecord>(json) is { Game: not null, Modules: not null, Features: not null } record ? record : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static QuestConflictRecord? Read(string file)
        => File.Exists(file) ? Parse(File.ReadAllText(file)) : null;

    /// <summary>Nothing off = no file.</summary>
    public void Write(string file)
    {
        if (Modules.Count + Features.Count == 0)
            File.Delete(file);
        else
            File.WriteAllText(file, JsonSerializer.Serialize(this));
    }

    /// <summary>Identifies this run of the game.</summary>
    public static string ThisGame()
    {
        using var process = Process.GetCurrentProcess();
        return $"{process.Id}/{process.StartTime.ToUniversalTime().Ticks}";
    }
}
