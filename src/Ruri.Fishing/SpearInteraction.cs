using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Fishing;

/// <summary>How a shadow point is opened. The gathering engine opens its nodes with the first one.</summary>
public enum SpearInteraction
{
    /// <summary>Select the point, then TargetSystem.OpenObjectInteraction (what clicking a node does).</summary>
    TargetAndOpen,

    /// <summary>Select the point, then TargetSystem.InteractWithObject without the line of sight check.</summary>
    InteractWithoutLineOfSight,
}

/// <summary>One try at opening a point: where to stand and how to interact.</summary>
public readonly record struct SpearTry(SpearInteraction How, float StandOff, string Name);

/// <summary>A game message seen while opening a point. Id 0: an error toast (text only).</summary>
public readonly record struct SpearMessage(uint Id, string Text);

/// <summary>What the client says about the player while spearfishing.</summary>
public sealed record SpearState
{
    public Vector3? Position { get; init; }
    public float Rotation { get; init; }
    public uint ClassJobId { get; init; }
    public int Level { get; init; }

    /// <summary>Equipped off-hand item; null when it could not be read, 0 when the slot is empty.</summary>
    public uint? OffHandItemId { get; init; }

    /// <summary>Quest 刺鱼的方法 is complete; null when it could not be read.</summary>
    public bool? SpearfishingUnlocked { get; init; }

    public ulong TargetId { get; init; }
    public bool Diving { get; init; }
    public bool Gathering { get; init; }

    /// <summary>First condition that stops interacting (casting, mounting, occupied …); null when free.</summary>
    public string? Busy { get; init; }

    /// <summary>All active condition flags.</summary>
    public string Conditions { get; init; } = string.Empty;

    /// <summary>The SpearFishing addon: absent, loaded, or visible.</summary>
    public string WindowState { get; init; } = string.Empty;

    public IReadOnlyList<string> VisibleAddons { get; init; } = [];
}

public static class SpearOpening
{
    /// <summary>Tries for one point, in order. All of them end without a window → the point is refused.</summary>
    public static readonly SpearTry[] Tries =
    [
        new(SpearInteraction.TargetAndOpen, 2f, "站在 2 米外选中并打开"),
        new(SpearInteraction.InteractWithoutLineOfSight, 2f, "站在 2 米外直接交互"),
        new(SpearInteraction.TargetAndOpen, 0f, "贴着点选中并打开"),
    ];

    /// <summary>Distance differences below this are not worth a trip.</summary>
    public const float StandTolerance = 1.2f;

    /// <summary>What certainly stops spearfishing before going there, in Chinese; null when nothing is known to.</summary>
    public static string? Blocker(SpearState state)
    {
        if (state.SpearfishingUnlocked == false)
            return "还没解锁刺鱼：先完成捕鱼人 61 级任务“刺鱼的方法”";
        if (state.OffHandItemId == 0)
            return "捕鱼人副手是空的，没有渔叉就不能刺鱼：装备“渔叉”（任务“刺鱼的方法”奖励，商店有售）并更新套装";
        return null;
    }

    /// <summary>
    /// Game messages that make more tries pointless, as a Chinese reason (LogMessage rows of the CN
    /// client 2026.11.03); null for anything else.
    /// </summary>
    public static string? FatalReason(SpearMessage message)
        => message.Id switch
        {
            3574 => "没有装备捕鱼用副工具（渔叉）",
            3575 => "当前职业不是捕鱼人",
            3584 => "背包已满",
            3589 => "游戏要求先选择渔叉尖",
            _ when message.Text.Contains("副工具", StringComparison.Ordinal) => "没有装备捕鱼用副工具（渔叉）",
            _ when message.Text.Contains("渔叉尖才能开始刺鱼", StringComparison.Ordinal) => "游戏要求先选择渔叉尖",
            _ when message.Text.Contains("背包已满", StringComparison.Ordinal) => "背包已满",
            _ => null,
        };

    /// <summary>Where to stand for a try: <paramref name="standOff"/> yalms from the point on the player's side, at its depth.</summary>
    public static Vector3 StandPoint(Vector3 player, float rotation, Vector3 point, float standOff)
    {
        if (standOff <= 0)
            return point;
        var direction = new Vector2(player.X - point.X, player.Z - point.Z);
        // On top of it: step back from where the player looks.
        direction = direction.Length() < 0.3f
            ? -new Vector2(MathF.Sin(rotation), MathF.Cos(rotation))
            : Vector2.Normalize(direction);
        return new Vector3(point.X + direction.X * standOff, point.Y, point.Z + direction.Y * standOff);
    }

    /// <summary>Facing from the player to the point (client convention: 0 is +Z); null when on top of it.</summary>
    public static float? Facing(Vector3 player, Vector3 point)
    {
        var x = point.X - player.X;
        var z = point.Z - player.Z;
        return x * x + z * z < 0.05f ? null : MathF.Atan2(x, z);
    }

    /// <summary>Addons visible now that were not before.</summary>
    public static IReadOnlyList<string> NewAddons(IReadOnlyList<string> before, IReadOnlyList<string> after)
        => after.Except(before, StringComparer.Ordinal).ToArray();

    /// <summary>State line for the log.</summary>
    public static string Describe(SpearState s, SpearNode node)
    {
        var distance = s.Position is { } p
            ? $"{p:0.0}, {Vector3.Distance(p, node.Position):0.0}y from point (dy {node.Position.Y - p.Y:0.0})"
            : "not readable";
        var wanted = s.Position is { } at && Facing(at, node.Position) is { } f ? $"{f:0.00}" : "-";
        return $"player {distance}, facing {s.Rotation:0.00} (to point {wanted}), "
            + $"target {(s.TargetId == node.Id ? "= point" : s.TargetId == 0 ? "none" : $"other {s.TargetId:X}")}, "
            + $"job {s.ClassJobId} lv{s.Level}, off-hand {s.OffHandItemId?.ToString() ?? "unreadable"}, "
            + $"quest {(s.SpearfishingUnlocked is { } q ? q ? "done" : "NOT done" : "unreadable")}, "
            + $"busy {s.Busy ?? "no"}, conditions [{s.Conditions}], SpearFishing addon {s.WindowState}";
    }

    /// <summary>Why no try opened the point, in Chinese.</summary>
    public static string RefusedReason(SpearState s, SpearNode node, IReadOnlyCollection<string> newAddons, IReadOnlyCollection<SpearMessage> messages)
    {
        var distance = s.Position is { } p ? $"{Vector3.Distance(p, node.Position):0.0} 米" : "未知";
        var said = messages.Select(m => m.Text).Where(t => t.Length > 0).Distinct().ToArray();
        return $"{Tries.Length} 种交互方式都没打开刺鱼窗口（距离 {distance}，目标{(s.TargetId == node.Id ? "已选中" : "没选中")}，"
            + $"等级 {s.Level}，副手 {(s.OffHandItemId is { } hand ? hand == 0 ? "空" : hand.ToString() : "读不到")}，"
            + $"刺鱼任务{(s.SpearfishingUnlocked is { } q ? q ? "已完成" : "未完成" : "读不到")}，状态 {s.Conditions}，"
            + $"新窗口 {(newAddons.Count == 0 ? "无" : string.Join("/", newAddons))}，"
            + $"游戏提示 {(said.Length == 0 ? "无" : string.Join("/", said))}）";
    }
}
