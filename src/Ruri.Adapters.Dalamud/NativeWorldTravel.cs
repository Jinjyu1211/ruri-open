using System;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Resolves world names to World row ids via the Lumina World sheet. Kept separate from
/// the unsafe dispatch so offline tests can compile and exercise the matching.
/// </summary>
public static partial class NativeWorldTravel
{
    /// <summary>
    /// Resolves a world name (e.g. "白银乡") to its World row id via the Lumina World
    /// sheet. Returns 0 when unresolved so callers can fail closed without issuing a
    /// different travel command.
    /// </summary>
    public static uint ResolveWorldId(global::Dalamud.Plugin.Services.IDataManager dataManager, string worldName)
    {
        if (string.IsNullOrWhiteSpace(worldName))
            return 0;

        var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.World>();
        if (sheet is null)
            return 0;

        foreach (var world in sheet)
        {
            var name = world.Name.ToString();
            if (string.IsNullOrEmpty(name))
                continue;

            if (name.Equals(worldName, StringComparison.OrdinalIgnoreCase))
                return world.RowId;
        }

        return 0;
    }
}
