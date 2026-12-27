using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Game;

public sealed record RedAlertEvent(uint Row, uint SubRow, string Name, string Warning, IReadOnlyList<string> TeleportTexts, IReadOnlyList<ushort> MissionIds);

/// <summary>
/// Red alert (emergency) events from the client sheets: WKSEmergencyInfo → its problems (the
/// Lefleda teleport menu texts, which name the jobs) and WKSEmergencyMission → mission groups →
/// WKSMissionUnit ids. Replaces the upstream keyword list for the announcement hint.
/// </summary>
public sealed class RedAlertCatalog
{
    private readonly Dictionary<(uint, uint), RedAlertEvent> _events = [];

    public RedAlertCatalog(IDataManager data)
    {
        var groups = data.GetSubrowExcelSheet<WKSEmergencyMissionGroup>();
        var missions = data.GetSubrowExcelSheet<WKSEmergencyMission>();
        foreach (var row in data.GetSubrowExcelSheet<WKSEmergencyInfo>())
        {
            foreach (var s in row)
            {
                if (s.RowId == 0)
                    continue;
                var texts = s.EmergencyProblem.Where(p => p.RowId != 0)
                    .Select(p => p.ValueNullable?.EmergencyInfoTeleportText1.ValueNullable?.Text.ExtractText() ?? string.Empty)
                    .Where(t => t.Length > 0).ToArray();
                var ids = new List<ushort>();
                if (missions.HasRow(s.WKSEmergencyMissionRowId))
                {
                    foreach (var m in missions.GetRow(s.WKSEmergencyMissionRowId))
                    {
                        if (!groups.HasRow(m.WKSEmergencyMissionGroupRowId))
                            continue;
                        foreach (var g in groups.GetRow(m.WKSEmergencyMissionGroupRowId))
                            if (g.WKSMissionUnit.RowId is > 0 and <= ushort.MaxValue)
                                ids.Add((ushort)g.WKSMissionUnit.RowId);
                    }
                }

                _events[(s.RowId, s.SubrowId)] = new RedAlertEvent(
                    s.RowId,
                    s.SubrowId,
                    s.Name.ValueNullable?.Text.ExtractText() ?? string.Empty,
                    s.WKSEmergencyWarningText.ValueNullable?.Text.ExtractText() ?? string.Empty,
                    texts,
                    ids.Distinct().ToArray());
            }
        }
    }

    public int Count => _events.Count;

    public RedAlertEvent? Get(uint row, uint subRow) => _events.GetValueOrDefault((row, subRow));

    /// <summary>One-line hint: event name, the jobs it involves and where (first mission's marker).</summary>
    public static string Hint(RedAlertEvent e, MissionCatalog catalog)
    {
        var missions = e.MissionIds.Select(id => catalog.Get(id)).Where(m => m != null).Select(m => m!).ToArray();
        var jobs = missions.SelectMany(m => m.Jobs).Distinct().OrderBy(j => j).Select(CosmicJobs.Name);
        var where = missions.FirstOrDefault(m => m.MarkerRadius > 0) is { } first ? $"，区域约 X {first.MarkerX:0} / Z {first.MarkerZ:0}" : string.Empty;
        return $"{e.Name}：{string.Join("、", jobs)}{where}";
    }
}
