using System;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Resolves place names to aetheryte ids via the Lumina Aetheryte sheet. Kept separate
/// from the unsafe dispatch so offline tests can compile and exercise the matching.
/// </summary>
public static partial class NativeTelepo
{
    public static uint TerritoryOf(global::Dalamud.Plugin.Services.IDataManager dataManager, uint aetheryteId)
        => dataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()?.GetRowOrDefault(aetheryteId)?.Territory.RowId ?? 0;

    /// <summary>
    /// Resolves a place/territory name (e.g. "遗产之地") to an aetheryte id via the
    /// Lumina Aetheryte sheet. Returns 0 when no aetheryte in that place is found,
    /// letting callers fall back to other travel providers.
    /// </summary>
    public static uint ResolveAetheryteId(global::Dalamud.Plugin.Services.IDataManager dataManager, string areaName)
    {
        if (string.IsNullOrWhiteSpace(areaName))
            return 0;

        var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>();
        if (sheet is null)
            return 0;

        uint best = 0;
        foreach (var entry in sheet)
        {
            if (!entry.IsAetheryte)
                continue;

            // CN sheet: the aetheryte's place is PlaceName (row ref) and the readable
            // name lives in Singular / AethernetName. Match against both.
            var placeText = entry.PlaceName.IsValid
                ? entry.PlaceName.Value.Name.ToString()
                : string.Empty;
            var ownText = entry.Singular.ToString();
            if (string.IsNullOrEmpty(placeText) && string.IsNullOrEmpty(ownText))
                continue;

            var matched =
                (!string.IsNullOrEmpty(placeText)
                    && (placeText.Contains(areaName, StringComparison.OrdinalIgnoreCase)
                        || areaName.Contains(placeText, StringComparison.OrdinalIgnoreCase)))
                || (!string.IsNullOrEmpty(ownText)
                    && (ownText.Contains(areaName, StringComparison.OrdinalIgnoreCase)
                        || areaName.Contains(ownText, StringComparison.OrdinalIgnoreCase)));

            if (matched)
            {
                best = entry.RowId;
                break;
            }
        }

        return best;
    }
}
