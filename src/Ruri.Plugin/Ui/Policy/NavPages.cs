using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Ui.Policy;

/// <summary>
/// Main window pages. The numbers are the page identities (preview scenes and jumps use them);
/// the order on screen comes from <see cref="NavCatalog.Groups"/>.
/// </summary>
internal enum NavPage
{
    Workspace = 0,
    Presets = 1,
    Profit = 2,
    Delivery = 3,
    History = 4,
    Cosmic = 5,
    Leveling = 6,
    Quests = 7,
    Scrips = 8,
    Inventory = 9,
    Relic = 10,
    Island = 11,
    Settings = 12,
    Diagnostics = 13,
    Overview = 14,
}

/// <summary>Entries of the navigation rail under one small heading (null: no heading).</summary>
internal sealed record NavPageGroup(string? Heading, IReadOnlyList<NavPage> Pages);

internal static class NavCatalog
{
    public static readonly int PageCount = Enum.GetValues<NavPage>().Length;

    public static readonly IReadOnlyList<NavPageGroup> Groups =
    [
        new(null, [NavPage.Overview]),
        new("生产", [NavPage.Workspace, NavPage.Presets, NavPage.Profit, NavPage.History]),
        new("养成", [NavPage.Leveling, NavPage.Quests, NavPage.Scrips, NavPage.Relic]),
        new("玩法", [NavPage.Cosmic, NavPage.Island]),
        new("物品", [NavPage.Inventory, NavPage.Delivery]),
        new("系统", [NavPage.Settings, NavPage.Diagnostics]),
    ];

    public static string Label(NavPage page) => page switch
    {
        NavPage.Workspace => "工作台",
        NavPage.Presets => "方案",
        NavPage.Profit => "收益",
        NavPage.Delivery => "发货",
        NavPage.History => "记录",
        NavPage.Cosmic => "宇宙探索",
        NavPage.Leveling => "练级",
        NavPage.Quests => "任务",
        NavPage.Scrips => "票据",
        NavPage.Inventory => "整理",
        NavPage.Relic => "肝武",
        NavPage.Island => "无人岛",
        NavPage.Settings => "设置",
        NavPage.Diagnostics => "诊断",
        NavPage.Overview => "总汇",
        _ => page.ToString(),
    };
}

internal enum NavRailMode
{
    /// <summary>Icon + label rows under small headings.</summary>
    Rows,

    /// <summary>Icon + label rows, groups separated by a line.</summary>
    RowsCompact,

    /// <summary>Icons only, two per row.</summary>
    Grid,
}

/// <param name="ItemHeight">Height of one row (design px).</param>
/// <param name="GroupGap">Space before every group but the first (heading or line).</param>
internal readonly record struct NavRailLayout(NavRailMode Mode, float Width, float ItemHeight, float GroupGap, float ContentHeight);

/// <summary>Picks the rail form that shows every page without scrolling. Design pixels.</summary>
internal static class NavRailPolicy
{
    public const float RowsWidth = 112f;
    public const float GridWidth = 84f;
    public const float PaddingY = 5f;
    public const float MinCell = 22f;

    private const float MaxRow = 34f;
    private const float MinRow = 24f;
    private const float MinCompactRow = 22f;
    private const float MaxCell = 38f;
    private const float HeadingGap = 21f;
    private const float LineGap = 8f;

    public static NavRailLayout Compute(float height, IReadOnlyList<int> groupSizes)
    {
        ArgumentNullException.ThrowIfNull(groupSizes);
        var room = MathF.Max(0f, height - PaddingY * 2f);
        var items = Math.Max(1, groupSizes.Sum());
        var headings = Math.Max(0, groupSizes.Count - 1);

        var row = MathF.Min(MaxRow, MathF.Floor((room - headings * HeadingGap) / items));
        if (row >= MinRow)
            return new(NavRailMode.Rows, RowsWidth, row, HeadingGap, row * items + headings * HeadingGap);
        row = MathF.Min(MaxRow, MathF.Floor((room - headings * LineGap) / items));
        if (row >= MinCompactRow)
            return new(NavRailMode.RowsCompact, RowsWidth, row, LineGap, row * items + headings * LineGap);

        var rows = Math.Max(1, groupSizes.Sum(static size => (size + 1) / 2));
        var cell = Math.Clamp(MathF.Floor((room - headings * LineGap) / rows), MinCell, MaxCell);
        return new(NavRailMode.Grid, GridWidth, cell, LineGap, cell * rows + headings * LineGap);
    }
}
