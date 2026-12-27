using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Island;

/// <summary>An island mammet and the row of its menu that opens its window.</summary>
/// <param name="Missing">What to say while it cannot be talked to (it is in the object table from the start, but invisible).</param>
public sealed record IslandMammet(uint NpcId, string Name, Vector3 Position, string MenuRow, string Missing);

/// <summary>
/// Where things are (CN client 2026.11.03: planevent / planlive layers, Quest, CustomTalk texts, GimmickYesNo 152).
/// </summary>
public static class IslandPlaces
{
    public const uint Territory = 1055;

    /// <summary>拉诺西亚低地 (莫拉比造船厂).</summary>
    public const uint FerryTerritory = 135;

    /// <summary>无人岛摆渡员 巴尔丁.</summary>
    public const uint FerryNpc = 1043621;

    public const string FerryName = "巴尔丁";

    public static Vector3 FerryPosition { get; } = new(174.121f, 14.0841f, 667.567f);

    /// <summary>出发！前往无人岛！</summary>
    public const uint UnlockQuest = 70179;

    /// <summary>Row of the ferryman's menu, and the question after it.</summary>
    public const string GoRow = "前往自己的小岛";

    public const string GoQuestion = "要前往你的小岛吗";

    /// <summary>Event object 移动到莫拉比造船厂.</summary>
    public const uint ExitObject = 2013100;

    public static Vector3 ExitPosition { get; } = new(-437.5f, -0.1f, 207.7f);

    public const string ExitQuestion = "要前往莫拉比造船厂吗";

    public static IslandMammet Workshop { get; } = new(1043078, "监工小员", new(-276.26f, 39.99f, 229.72f), "制定开拓工房的生产计划", "还没有开拓工房");

    public static IslandMammet Granary { get; } = new(1043081, "采集小员", new(-263.72f, 39.99f, 234.39f), "派遣探索队", "还没有探索仓库");

    public static IslandMammet Farm { get; } = new(1043465, "耕种小员", new(-256.24f, 55.19f, 134.87f), "查看耕地作物的状态", "还没有耕地");

    public static IslandMammet Pasture { get; } = new(1043466, "放牧小员", new(-269.83f, 55.20f, 134.26f), "查看牧场动物的状态", "还没有牧场");

    public static IslandMammet Exporter { get; } = new(1043464, "收购小员", new(-266.32f, 41.01f, 207.90f), "出口素材", "收购小员还没有来");

    /// <summary>The one row that holds the text; -1 when none or several do (then nothing is picked).</summary>
    public static int Row(IReadOnlyList<string> entries, string text)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(text);
        var rows = Enumerable.Range(0, entries.Count).Where(i => entries[i].Contains(text, StringComparison.Ordinal)).ToArray();
        return rows.Length == 1 ? rows[0] : -1;
    }

    /// <summary>Why the island cannot be visited, plain Chinese; null when it can.</summary>
    public static string? Obstacle(bool questDone, bool homeWorld, bool busy)
        => !questDone ? "要先完成任务「出发！前往无人岛！」（旧萨雷安大繁荣商店，前置「晓月之终途」）。"
            : !homeWorld ? "在别的服务器时去不了自己的小岛，先回原服。"
            : busy ? "现在正忙（战斗、副本、制作或对话中），等空了再去。"
            : null;
}
