using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Dailies;

/// <summary>One custom delivery client (SatisfactionNpc row 1–12).</summary>
public sealed record CustomDeliveryNpc(
    int Row, uint NpcId, string Name, uint UnlockQuestId, int Level, uint TerritoryId, string Zone, Vector3 Position);

/// <summary>A client's request this week (read from the delivery window).</summary>
public sealed record CustomDeliveryRequest(
    int Slot, uint ItemId, string ItemName, int LowCollectability, int MidCollectability, int HighCollectability,
    bool Bonus, uint RewardItemId, int HighReward)
{
    /// <summary>Satisfaction one delivery gives (every tier gives the same). 0 at the top rank or unknown.</summary>
    public int Satisfaction { get; init; }
}

/// <summary>Who to visit this week and how many deliveries each.</summary>
public sealed record CustomDeliveryVisit(CustomDeliveryNpc Npc, int Deliveries);

/// <summary>One client on the page.</summary>
/// <param name="Rank">0 while locked.</param>
/// <param name="Planned">Deliveries the next run makes.</param>
public sealed record CustomDeliveryRow(CustomDeliveryNpc Npc, bool Unlocked, int Rank, int Used, int Planned);

/// <summary>The week as the page shows it: planned clients first, in the order of the run.</summary>
public sealed record CustomDeliveryView(int Remaining, IReadOnlyList<CustomDeliveryRow> Rows, DateTimeOffset ReadAt);

/// <summary>
/// Custom deliveries (老主顾): 12 deliveries a week in total, at most 6 per client.
/// Client table from the CN SatisfactionNpc / ENpc sheets.
/// </summary>
public static class CustomDeliveries
{
    public const int WeeklyTotal = 12;
    public const int PerClient = 6;

    public static readonly IReadOnlyList<CustomDeliveryNpc> Clients =
    [
        new(1, 1019615, "熙洛·阿里亚珀", 67087, 55, 478, "田园郡", new(-71.7f, 206.5f, 32.7f)),
        new(2, 1020337, "梅·娜格", 68541, 60, 635, "神拳痕", new(171.3f, 13.0f, -89.9f)),
        new(3, 1025878, "红", 68675, 62, 613, "红玉海", new(344.0f, -120.3f, -306.0f)),
        new(4, 1018393, "亚德基拉", 68713, 66, 478, "田园郡", new(-60.4f, 206.5f, 26.2f)),
        new(5, 1031801, "凯·希尔", 69265, 70, 820, "游末邦", new(52.8f, 83.0f, -65.4f)),
        new(6, 1033543, "艾尔·图", 69425, 70, 886, "天穹街", new(113.4f, -20.0f, -1.0f)),
        new(7, 1035211, "狄兰达尔伯爵", 69615, 70, 886, "天穹街", new(-117.0f, 0f, -134.0f)),
        new(8, 1042241, "阿梅莉安丝", 70059, 80, 962, "旧萨雷安", new(222.9f, 24.9f, -197.8f)),
        new(9, 1044547, "安登", 70251, 80, 816, "伊尔美格", new(-241.7f, 51.1f, 620.9f)),
        new(10, 1046073, "玛格拉特", 70351, 80, 956, "迷津", new(-53.6f, -29.5f, -65.1f)),
        new(11, 1048605, "尼托维凯", 70775, 90, 1190, "夏劳尼荒野", new(-358.4f, 19.7f, -105.0f)),
        new(12, 1058167, "缇索加", 70996, 90, 1185, "图莱尤拉", new(88.5f, -14.0f, 56.7f)),
    ];

    /// <summary>
    /// The visits for the rest of the week: newest (best-paying) clients first, each up to its
    /// remaining 6, until the weekly total is spent. 红 sits on the sea floor (needs swimming),
    /// so she goes last. With <paramref name="ranks"/> the highest rank goes first: the pay grows with
    /// the rank (140 scrips at rank 1 to 180 at rank 5), far more than with the client.
    /// </summary>
    public static IReadOnlyList<CustomDeliveryVisit> Plan(
        int remainingTotal, IReadOnlyList<int> usedPerClient, ISet<int> unlockedRows, IReadOnlyList<int>? ranks = null)
    {
        ArgumentNullException.ThrowIfNull(usedPerClient);
        ArgumentNullException.ThrowIfNull(unlockedRows);
        var left = Math.Clamp(remainingTotal, 0, WeeklyTotal);
        var visits = new List<CustomDeliveryVisit>();
        foreach (var npc in Clients.OrderBy(static c => c.Row == 3)
                     .ThenByDescending(c => ranks is not null && c.Row - 1 < ranks.Count ? ranks[c.Row - 1] : 0)
                     .ThenByDescending(static c => c.Level).ThenByDescending(static c => c.Row))
        {
            if (left <= 0)
                break;
            if (!unlockedRows.Contains(npc.Row))
                continue;
            var used = npc.Row - 1 < usedPerClient.Count ? usedPerClient[npc.Row - 1] : 0;
            var count = Math.Min(PerClient - used, left);
            if (count <= 0)
                continue;
            visits.Add(new CustomDeliveryVisit(npc, count));
            left -= count;
        }

        return visits;
    }

    /// <summary>What the page shows: the visits of the next run, then the other unlocked clients, then the locked ones.</summary>
    public static CustomDeliveryView View(
        int remaining, IReadOnlyList<int> used, ISet<int> unlockedRows, IReadOnlyList<int> ranks, IReadOnlyList<CustomDeliveryVisit> visits, DateTimeOffset readAt)
    {
        ArgumentNullException.ThrowIfNull(used);
        ArgumentNullException.ThrowIfNull(unlockedRows);
        ArgumentNullException.ThrowIfNull(ranks);
        ArgumentNullException.ThrowIfNull(visits);
        static int At(IReadOnlyList<int> values, int row) => row - 1 < values.Count ? values[row - 1] : 0;
        var planned = visits.Select(static v => v.Npc.Row).ToHashSet();
        var rows = visits.Select(v => new CustomDeliveryRow(v.Npc, true, At(ranks, v.Npc.Row), At(used, v.Npc.Row), v.Deliveries))
            .Concat(Clients.Where(c => !planned.Contains(c.Row))
                .OrderByDescending(c => unlockedRows.Contains(c.Row))
                .ThenByDescending(static c => c.Row)
                .Select(c => unlockedRows.Contains(c.Row)
                    ? new CustomDeliveryRow(c, true, At(ranks, c.Row), At(used, c.Row), 0)
                    : new CustomDeliveryRow(c, false, 0, 0, 0)))
            .ToArray();
        return new CustomDeliveryView(Math.Clamp(remaining, 0, WeeklyTotal), rows, readAt);
    }

    /// <summary>The same visits with clients of one zone next to each other, the zone the player stands in first.</summary>
    public static IReadOnlyList<CustomDeliveryVisit> ByTravel(IReadOnlyList<CustomDeliveryVisit> visits, uint currentTerritory)
    {
        ArgumentNullException.ThrowIfNull(visits);
        return visits.GroupBy(static v => v.Npc.TerritoryId)
            .OrderByDescending(g => g.Key == currentTerritory)
            .SelectMany(static g => g)
            .ToList();
    }

    /// <summary>
    /// Deliveries until the client's next rank, which changes what it asks for (copies made beyond it
    /// cannot be handed in). Unknown values or the top rank: no limit.
    /// </summary>
    public static int UntilRankUp(int satisfaction, int required, int perDelivery)
        => required <= 0 || perDelivery <= 0 || satisfaction < 0 || satisfaction >= required
            ? int.MaxValue
            : (required - satisfaction + perDelivery - 1) / perDelivery;

    /// <summary>The window asks for this item in this slot (an unread window is not a change).</summary>
    public static bool StillRequested(IReadOnlyList<CustomDeliveryRequest> requests, CustomDeliveryRequest choice)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(choice);
        return requests.Count == 0 || requests.Any(r => r.Slot == choice.Slot && r.ItemId == choice.ItemId);
    }

    /// <summary>
    /// Which of the client's three requests to fill: the one paying the most per delivery at the top
    /// tier, crafted first on ties (the crafting pipeline is the most reliable source).
    /// </summary>
    public static CustomDeliveryRequest? Choose(IEnumerable<CustomDeliveryRequest> requests, Func<CustomDeliveryRequest, bool> canMake)
        => requests.Where(r => r.ItemId != 0 && canMake(r))
            .OrderByDescending(static r => r.HighReward)
            .ThenByDescending(static r => r.Bonus)
            .ThenBy(static r => r.Slot)
            .FirstOrDefault();
}
