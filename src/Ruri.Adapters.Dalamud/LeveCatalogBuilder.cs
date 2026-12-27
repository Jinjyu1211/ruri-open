using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Core.Dailies;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Builds the crafting / fishing / field leve list from the current client's sheets: Leve
/// (rewards, level, allowance cost, client Level row), CraftLeve (hand-in item, count, repeats),
/// Level + ENpcResident (client NPC and position). Battle (grand company) leves are left out.
/// </summary>
public static class LeveCatalogBuilder
{
    public static IReadOnlyList<LeveInfo> Build(ExcelModule excel)
    {
        ArgumentNullException.ThrowIfNull(excel);
        var crafts = new Dictionary<uint, (uint Item, int Count, int Repeats)>();
        foreach (var row in excel.GetSheet<CraftLeve>())
        {
            var leveId = row.Leve.RowId;
            if (leveId == 0 || row.Item.Count == 0)
                continue;
            var item = row.Item[0].RowId;
            var count = row.ItemCount.Count > 0 ? (int)row.ItemCount[0] : 1;
            if (item != 0)
                crafts[leveId] = (item, Math.Max(1, count), row.Repeats);
        }

        var gatheringLeves = excel.GetSheet<GatheringLeve>();
        var routes = excel.GetSheet<GatheringLeveRoute>();
        var npcNames = excel.GetSheet<ENpcResident>();
        var levels = excel.GetSheet<Level>();
        var result = new List<LeveInfo>();
        foreach (var leve in excel.GetSheet<Leve>())
        {
            var job = LeveSheets.JobForAssignment(leve.LeveAssignmentType.RowId);
            var name = leve.Name.ExtractText();
            if (job == 0 || string.IsNullOrWhiteSpace(name) || leve.ClassJobLevel == 0)
                continue;
            var kind = job is 16 or 17 ? LeveKind.FieldGather : job == 18 ? LeveKind.Fish : LeveKind.Craft;
            LeveNpc? client = null;
            if (levels.GetRowOrDefault(leve.LevelLevemete.RowId) is { } level && level.Object.RowId != 0)
            {
                var npcId = level.Object.RowId;
                client = new LeveNpc(npcId, npcNames.GetRowOrDefault(npcId)?.Singular.ExtractText() ?? npcId.ToString(),
                    level.Territory.RowId, new Vector3(level.X, level.Y, level.Z));
            }

            crafts.TryGetValue(leve.RowId, out var craft);
            if (kind != LeveKind.FieldGather && craft.Item == 0)
                continue;
            var field = kind == LeveKind.FieldGather ? FieldData(leve, gatheringLeves, routes, levels) : default;
            result.Add(new LeveInfo
            {
                Start = field.Start,
                Rule = field.Rule,
                NodeIds = field.Nodes ?? [],
                EventItemId = field.EventItem,
                EventItemCount = field.EventCount,
                NodesToVisit = field.Visit,
                TimeLimitMinutes = leve.TimeLimit,
                LeveId = leve.RowId,
                Name = name,
                JobId = job,
                Level = leve.ClassJobLevel,
                Kind = kind,
                AllowanceCost = Math.Max(1, (int)leve.AllowanceCost),
                ExpReward = leve.ExpReward,
                GilReward = leve.GilReward,
                ItemId = craft.Item,
                ItemCount = craft.Count,
                Repeats = craft.Repeats,
                Client = client,
                Issuer = client is null ? null : LevePlanner.IssuerFor(client),
            });
        }

        return result;
    }

    private static (LeveNpc? Start, FieldLeveRule Rule, IReadOnlyList<uint>? Nodes, uint EventItem, int EventCount, int Visit) FieldData(
        Leve leve, ExcelSheet<GatheringLeve> gatheringLeves, ExcelSheet<GatheringLeveRoute> routes, ExcelSheet<Level> levels)
    {
        LeveNpc? start = null;
        if (levels.GetRowOrDefault(leve.LevelStart.RowId) is { } level && level.Territory.RowId != 0)
            start = new LeveNpc(0, leve.PlaceNameStart.ValueNullable?.Name.ExtractText() ?? string.Empty, level.Territory.RowId,
                new Vector3(level.X, level.Y, level.Z));
        if (gatheringLeves.GetRowOrDefault(leve.DataId.RowId) is not { } data)
            return (start, FieldLeveRule.None, null, 0, 0, 0);
        var nodes = new SortedSet<uint>();
        foreach (var route in data.Route)
        {
            if (route.RowId == 0 || routes.GetRowOrDefault(route.RowId) is not { } row)
                continue;
            foreach (var point in row.GatheringPoint)
            {
                if (point.RowId != 0)
                    nodes.Add(point.RowId);
            }
        }

        var item = data.RequiredItem.Count > 0 ? data.RequiredItem[0].RowId : 0;
        var count = data.RequiredItemQuantity.Count > 0 ? (int)data.RequiredItemQuantity[0] : 0;
        return (start, LeveSheets.ParseRule(data.Rule.ValueNullable?.Rule.ExtractText() ?? string.Empty), nodes.ToArray(), item, count, data.ItemNumber);
    }
}
