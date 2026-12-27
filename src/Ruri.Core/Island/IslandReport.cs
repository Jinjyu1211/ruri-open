using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Ruri.Core.Island;

/// <summary>The state and the proposal in plain Chinese.</summary>
public static class IslandReport
{
    private static readonly string[] Shifts = ["大幅增加", "增加", "无变化", "减少", "大幅减少"];
    private static readonly string[] Supplies = ["完全没有", "不足", "充足", "过剩", "泛滥"];

    public static IReadOnlyList<string> State(IslandCatalog catalog, IslandState state)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(state);
        static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "?";
        var lines = new List<string>
        {
            $"在岛上：{(state.InSanctuary ? "是" : "否")}，等级 {state.Rank}（经验 {state.Experience}），进度 {state.Progress}，据点 {state.VillageLevel}，地标 {state.Landmarks}",
            $"工房：{Buildings(state.Workshops)}；仓库：{Buildings(state.Granaries)}；耕地 {state.FarmLevel} 级 {Number(state.FarmSlots)} 格，牧场 {state.PastureLevel} 级 {Number(state.PastureSlots)} 格",
            $"工房日 {Number(state.Day + 1)}，干劲 {Number(state.Groove)}，"
                + $"休息日 {(state.RestDays is { } r ? string.Join("、", r.Select(static x => x < 7 ? $"本季{x + 1}" : $"下季{x - 6}")) : "?")}，"
                + $"需求表 {Number(state.Popularity)} → {Number(state.NextPopularity)}",
        };
        if (state.Board is { } board)
        {
            lines.Add("供需：" + string.Join("，", catalog.Products.Where(p => board.ContainsKey(p.Id))
                .Select(p => $"{p.Id}{p.Name} {Supplies[(int)board[p.Id].Supply]}/{Shifts[(int)board[p.Id].Shift]}")));
        }

        if (state.Pouch is { } pouch)
        {
            lines.Add("背包：" + string.Join("，", pouch.Where(static p => p.Value > 0).OrderBy(static p => p.Key)
                .Select(p => $"{catalog.PouchName(p.Key)} {p.Value}")));
        }

        if (state.Farm is { } farm)
        {
            lines.Add("耕地：" + string.Join("，", farm.Select(s => s.SeedPouchId == 0
                ? $"{s.Slot}空"
                : $"{s.Slot}{catalog.PouchName(s.SeedPouchId)} 生长{s.Growth} 水{s.Water} 可收{s.Yield}{(s.UnderCare ? " 托管" : string.Empty)}")));
        }

        if (state.Animals is { } animals)
        {
            lines.Add("牧场：" + string.Join("，", animals.Select(a =>
                $"{a.Slot}{Animal(catalog, a.KindId)} 饱食{a.Food} 心情{a.Mood} 副产{a.Leavings1}+{a.Leavings2}{(a.ManualLeavings ? " 可手收" : string.Empty)}{(a.UnderCare ? " 托管" : string.Empty)}")));
        }

        if (state.GranaryRuns is { } runs)
        {
            lines.Add("探索：" + string.Join("，", runs.Select(g =>
                $"仓库{g.Slot + 1} 区域{g.AreaId} 剩{g.DaysLeft}天 {(g.RareCount > 0 ? $"{catalog.PouchName(g.RarePouchId)}×{g.RareCount} " : string.Empty)}普通{g.Normal.Values.Sum()}")));
        }

        lines.AddRange(state.Problems.Select(static p => $"注意：{p}"));
        return lines;
    }

    public static IReadOnlyList<string> Plan(IslandCatalog catalog, IslandPlan plan)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(plan);
        var names = catalog.Products.ToDictionary(static p => p.Id, static p => p.Name);
        var lines = new List<string>();
        foreach (var day in plan.Workshop.Days)
        {
            var groups = day.Workshops
                .Select((s, i) => (Text: s.Count == 0 ? "空" : string.Join(" → ", s.Select(id => names.GetValueOrDefault(id, $"#{id}"))), Workshop: i + 1))
                .GroupBy(static t => t.Text)
                .Select(static g => $"工房{string.Join(string.Empty, g.Select(static t => t.Workshop))}：{g.Key}");
            lines.Add($"第 {day.Day + 1} 天（约 {day.Cowries:0} 青船币，干劲 {day.GrooveBefore}→{day.GrooveAfter}）{string.Join("；", groups)}");
        }

        if (plan.Workshop.Days.Count > 0)
        {
            lines.Add($"合计约 {plan.Workshop.Cowries:0} 青船币，材料价值 {plan.Workshop.MaterialCost:0}"
                + (plan.UncertainProducts > 0 ? $"；{plan.UncertainProducts} 种产品的需求周期还不确定，按可能性平均估算" : string.Empty));
        }

        if (plan.Missing.Count > 0)
            lines.Add("缺材料：" + string.Join("，", plan.Missing.OrderByDescending(static m => m.Value).Select(m => $"{catalog.PouchName(m.Key)} {m.Value}")));
        if (plan.Granary is { Areas.Count: > 0 } granary)
            lines.Add("仓库探索：" + string.Join("、", granary.Areas.Select(a => $"{a.Name}（{catalog.PouchName(a.RarePouchId)}）")));
        if (plan.Crops is { Changes.Count: > 0 } crops)
            lines.Add("耕地改种：" + string.Join("，", crops.Changes.GroupBy(static c => c.ToSeed).Select(g => $"{catalog.PouchName(g.Key)} × {g.Count()}")));
        if (plan.Animals.Count > 0)
        {
            lines.Add("牧场建议：" + string.Join("，", plan.Animals.Select(a => a.ReleaseKind == 0
                ? $"捕 {Animal(catalog, a.CatchKind)}"
                : $"{Animal(catalog, a.ReleaseKind)} 换 {Animal(catalog, a.CatchKind)}")));
        }

        if (plan.Route.Count > 0)
        {
            lines.Add("采集路线：" + string.Join(" → ", plan.Route.Select(s =>
                $"({s.X:0},{s.Z:0}){(s.Underground ? "洞" : string.Empty)} {string.Join("/", s.Wanted.Keys.Select(catalog.PouchName))}")));
        }

        lines.AddRange(plan.Notes.Select(static n => $"说明：{n}"));
        lines.Add($"计算用时 {plan.Elapsed.TotalMilliseconds:0} 毫秒。只读，没有执行任何操作。");
        return lines;
    }

    /// <summary>The steps a run would do, and why others are left out.</summary>
    public static IReadOnlyList<string> Actions(IslandCatalog catalog, IslandActionPlan actions)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(actions);
        var names = catalog.Products.ToDictionary(static p => p.Id, static p => p.Name);
        var lines = new List<string>();
        foreach (var day in actions.Crafts.GroupBy(static c => c.Day).OrderBy(static g => g.Key))
        {
            lines.Add($"排第 {day.Key + 1} 天：" + string.Join("；", day.GroupBy(static c => c.Workshop).OrderBy(static g => g.Key).Select(w =>
                $"工房{w.Key + 1} {string.Join(" → ", w.OrderBy(static c => c.StartSlot).Select(c => names.GetValueOrDefault(c.ProductId, $"#{c.ProductId}")))}")));
        }

        if (actions.CollectGranaries.Count > 0)
            lines.Add("收仓库：" + string.Join("、", actions.CollectGranaries.Select(static g => $"仓库 {g + 1}")));
        lines.AddRange(actions.Expeditions.Select(e => $"仓库 {e.Granary + 1} 派去{e.Area.Name}，{e.Days} 天，{e.Cost} 青船币"));
        if (actions.Leavings > 0)
            lines.Add($"收牧场：{actions.Leavings} 个畜牧素材");
        if (actions.CareYield > 0)
            lines.Add($"收托管的作物：{actions.CareYield} 个");
        if (actions.Harvest.Count > 0)
            lines.Add($"看 {actions.Harvest.Count} 块没托管的地，熟了就收");
        foreach (var group in actions.Plantings.GroupBy(static p => (p.SeedPouchId, p.Care)))
            lines.Add($"{(group.Key.Care ? "托管播种" : "播种")}：{catalog.PouchName(group.Key.SeedPouchId)} × {group.Count()}");
        if (actions.Exports.Count > 0)
        {
            lines.Add("出口：" + string.Join("，", actions.Exports.Select(e => $"{catalog.PouchName(e.PouchId)} × {e.Amount}"))
                + $"（约 {actions.Exports.Where(static e => e.Islander).Sum(static e => e.Amount * e.UnitValue)} 绿岛币、{actions.Exports.Where(static e => !e.Islander).Sum(static e => e.Amount * e.UnitValue)} 青船币）");
        }

        if (actions.Cost > 0)
            lines.Add($"一共花 {actions.Cost} 青船币");
        if (actions.IsEmpty)
            lines.Add("没有要做的事。");
        lines.AddRange(actions.Skipped.Select(static s => $"不做：{s}"));
        return lines;
    }

    /// <summary>One row of the schedule table: which workshops, and what they make.</summary>
    public static IReadOnlyList<(string Workshops, string Products)> Rows(IslandCatalog catalog, WorkshopDayPlan day)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(day);
        var names = catalog.Products.ToDictionary(static p => p.Id, static p => p.Name);
        return day.Workshops
            .Select((s, i) => (Text: s.Count == 0 ? "空" : string.Join(" → ", s.Select(id => names.GetValueOrDefault(id, $"#{id}"))), Workshop: i + 1))
            .GroupBy(static t => t.Text)
            .Select(static g => (string.Join("、", g.Select(static t => t.Workshop)), g.Key))
            .ToArray();
    }

    /// <summary>今天 / 明天 / 第 n 天.</summary>
    public static string DayName(int day, int? today)
        => today is not { } now ? $"第 {day + 1} 天" : (day - now) switch
        {
            0 => $"今天（第 {day + 1} 天）",
            1 => $"明天（第 {day + 1} 天）",
            _ => $"第 {day + 1} 天",
        };

    private static string Animal(IslandCatalog catalog, int kind)
        => catalog.Animals.FirstOrDefault(a => a.Id == kind) is { } found
            ? $"#{kind}({catalog.PouchName(found.Leaving1PouchId)}/{catalog.PouchName(found.Leaving2PouchId)})"
            : $"#{kind}";

    private static string Buildings(IReadOnlyList<IslandBuilding> buildings)
    {
        var built = buildings.Where(static b => b.Level > 0 || b.UnderConstruction).ToList();
        return built.Count == 0
            ? "无"
            : string.Join("、", built.Select(static b => $"{b.Level}级{(b.AwaitsConfirmation ? "(建好待确认)" : b.UnderConstruction ? $"(施工剩{b.HoursLeft}时)" : string.Empty)}"));
    }
}
