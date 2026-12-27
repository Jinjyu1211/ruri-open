using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Dailies;

/// <summary>What is being done when a leve confirmation comes up.</summary>
public enum LeveStage
{
    Accept,
    AcceptLarge,
    Start,

    /// <summary>The leve is done and the free trip back may be taken.</summary>
    Return,
    HandIn,

    /// <summary>The run's own HQ is being handed in.</summary>
    HandInHq,
    Abandon,
}

/// <summary>
/// Confirmations of the leve windows: only the ones known for what is being done get a yes, everything
/// else a no. Texts: CN sheets Addon 473, 606-608, 1092, 102434 and leve/LeveDirector.
/// </summary>
public static class LevePrompts
{
    /// <summary>Never confirmed by a leve run, whatever else the text says.</summary>
    private static readonly string[] Never =
    [
        "重新挑战", "中止", "套装", "魔晶石", "上限", "超出", "超过", "无法全额",
    ];

    public static bool IsYes(LeveStage stage, string? text)
    {
        var plain = Plain(text);
        if (plain.Length == 0 || (stage != LeveStage.Abandon && Never.Any(word => plain.Contains(word, StringComparison.Ordinal))))
            return false;
        return stage switch
        {
            // 以非推荐等级完成任务，理符的经验值报酬会减少。仍然要领取吗？
            LeveStage.Accept => plain.Contains("仍然要领取吗", StringComparison.Ordinal),

            // 确定要消耗10次受理限额来接受吗？
            LeveStage.AcceptLarge => plain.Contains("仍然要领取吗", StringComparison.Ordinal)
                                     || (plain.Contains("受理限额", StringComparison.Ordinal) && plain.Contains("接受吗", StringComparison.Ordinal)),

            // 返回点没有设在……。任务中返回会导致任务失败。要开始理符任务吗？
            LeveStage.Start => plain.Contains("要开始理符任务吗", StringComparison.Ordinal) && !plain.Contains("消耗", StringComparison.Ordinal),

            // 要回到……的理符发行人身边吗？
            LeveStage.Return => plain.Contains("要回到", StringComparison.Ordinal) && plain.Contains("理符发行人身边吗", StringComparison.Ordinal),

            // 确定要交易优质道具吗？
            LeveStage.HandInHq => plain.Contains("优质道具", StringComparison.Ordinal),

            // 确定要放弃……吗？
            LeveStage.Abandon => plain.StartsWith("确定要放弃", StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>True when the box asks to give up this very leve.</summary>
    public static bool IsAbandonOf(string? text, string leveName)
    {
        var name = Plain(leveName);
        return name.Length > 0 && IsYes(LeveStage.Abandon, text) && Plain(text).Contains(name, StringComparison.Ordinal);
    }

    /// <summary>Line breaks, spaces and control marks left out.</summary>
    public static string Plain(string? text)
        => new((text ?? string.Empty).Where(static c => !char.IsWhiteSpace(c) && !char.IsControl(c)).ToArray());
}

/// <summary>Rows of the issuers' and receivers' menus (CN sheets leve/GuildleveAssignment, leve/CraftLeveClient).</summary>
public static class LeveMenus
{
    public const string Reward = "领取报酬";
    public const string Continue = "继续交货";
    public const string Later = "稍后决定";

    /// <summary>
    /// The issuer's row for crafting or gathering leves: 制作任务 / 采集任务, or the 大规模 one (10
    /// allowances), which holds the same words. -1 when it is not there.
    /// </summary>
    public static int IssuerRow(IReadOnlyList<string> entries, bool crafting, bool large)
    {
        ArgumentNullException.ThrowIfNull(entries);
        string[] words = crafting ? ["制作任务", "制作理符"] : ["采集任务", "采集理符"];
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i] ?? string.Empty;
            if (entry.Contains("大规模", StringComparison.Ordinal) == large && words.Any(word => entry.Contains(word, StringComparison.Ordinal)))
                return i;
        }

        return -1;
    }

    public static int Row(IReadOnlyList<string> entries, string word) => MenuText.Find(entries, [word]);

    /// <summary>
    /// The receiver's 要继续交货吗？ menu: go on while the next hand-in is in the bag, else 稍后决定
    /// (never 结束任务, which gives the rest up). -1 when it is another menu.
    /// </summary>
    public static int ContinueRow(IReadOnlyList<string> entries, bool enoughForNext)
        => Row(entries, Continue) < 0 ? -1 : Row(entries, enoughForNext ? Continue : Later);
}

/// <summary>JournalDetail of a leve and what its buttons would do (Addon 469 放弃, 470 开始).</summary>
public sealed record LeveDetail(
    uint SelectedId, uint SelectedType, string Title, string StartLabel, bool StartEnabled, string GiveUpLabel, bool GiveUpEnabled)
{
    /// <summary>The journal's type of guildleves.</summary>
    public const uint LeveType = 2;

    public const string Start = "开始";
    public const string GiveUp = "放弃";

    /// <summary>The window shows this leve: by its title, or (no title readable) by the journal's selection.</summary>
    public bool Shows(uint leveId, string name)
        => LevePrompts.Plain(Title) is { Length: > 0 } title
            ? LevePrompts.Plain(name) is { Length: > 0 } wanted && title.Contains(wanted, StringComparison.Ordinal)
            : SelectedId == leveId && SelectedType == LeveType;

    /// <summary>
    /// 开始 can be pressed for this leve. The same button says 重新挑战 on a failed one (costs allowances)
    /// and 中止 on one under way.
    /// </summary>
    public bool CanStart(uint leveId, string name) => Shows(leveId, name) && StartEnabled && LevePrompts.Plain(StartLabel) == Start;

    public bool CanGiveUp(uint leveId, string name) => Shows(leveId, name) && GiveUpEnabled && LevePrompts.Plain(GiveUpLabel) == GiveUp;
}

/// <summary>
/// Leves ruri accepted, per character: only those are ever given up. Kept in the settings as
/// "character|leve" lines.
/// </summary>
public sealed class LeveLedger
{
    private readonly HashSet<(string Owner, uint LeveId)> _leves = [];

    public LeveLedger(IEnumerable<string>? lines = null)
    {
        foreach (var line in lines ?? [])
        {
            var cut = line?.LastIndexOf('|') ?? -1;
            if (cut > 0 && uint.TryParse(line![(cut + 1)..], out var id))
                _leves.Add((line[..cut], id));
        }
    }

    public IReadOnlyList<string> Lines => _leves.Select(static l => $"{l.Owner}|{l.LeveId}").Order(StringComparer.Ordinal).ToList();

    public bool Contains(string? owner, uint leveId) => !string.IsNullOrEmpty(owner) && _leves.Contains((owner, leveId));

    public bool Add(string? owner, uint leveId) => !string.IsNullOrEmpty(owner) && _leves.Add((owner, leveId));

    /// <summary>
    /// Forgets the character's leves that left the journal (handed in or given up, by whoever): taken
    /// again by hand later, they are the player's own.
    /// </summary>
    public bool Keep(string? owner, IReadOnlyCollection<uint> journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        return !string.IsNullOrEmpty(owner) && _leves.RemoveWhere(l => l.Owner == owner && !journal.Contains(l.LeveId)) > 0;
    }
}
