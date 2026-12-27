using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Adapters.Dalamud.Quests;
using Ruri.Core.Progression;

namespace Ruri.Adapters.Dalamud;

/// <summary>The departments of the 中庸工艺馆 from the client sheets. No Dalamud dependency.</summary>
public static class CrystariumCatalogBuilder
{
    public static IReadOnlyList<CrystariumFacet> Facets(ExcelModule excel)
    {
        ArgumentNullException.ThrowIfNull(excel);
        var ranks = excel.GetSheet<HugeCraftworksRank>();
        var candidates = Enumerable.Range(8, 11).Select(static id => (uint)id).ToArray();
        var result = new List<CrystariumFacet>();
        foreach (var row in excel.GetSheet<HugeCraftworksNpc>())
        {
            if (row.RowId >= CrystariumDeliveries.FacetNames.Count)
                continue;
            var requests = new List<CrystariumRequest>();
            for (var rank = 1; rank < row.HugeCraftworksTurnInParam.Count; rank++)
            {
                var param = row.HugeCraftworksTurnInParam[rank];
                if (param.RequestedItem.RowId == 0 || ranks.GetRowOrDefault((uint)rank) is not { CrafterLevel: > 0 } step)
                    continue;
                // Unknown0 is the gil and Unknown2 the scrips per slot (the window's agent computes the shown reward from them).
                requests.Add(new CrystariumRequest(
                    rank, param.RequestedItem.RowId, param.RequestedQuantity, step.CrafterLevel, param.Unknown2, param.Unknown0, step.ExpRewardPerItem));
            }

            var jobs = row.ClassJobCategory.ValueNullable is { } category
                ? candidates.Where(job => ClientQuestSheets.Allows(category, job)).ToArray()
                : [];
            result.Add(new CrystariumFacet(
                (int)row.RowId, row.EventNpc.RowId, row.EventNpc.ValueNullable?.Singular.ExtractText() ?? string.Empty, jobs, requests));
        }

        return result;
    }
}
