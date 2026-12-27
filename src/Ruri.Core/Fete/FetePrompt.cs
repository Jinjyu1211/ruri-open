using System;
using System.Linq;

namespace Ruri.Core.Fete;

/// <summary>
/// Which yes/no window the fête loop may confirm. The sheets hold no fête confirmation text (Addon,
/// custom/*Hwd*, Fate 1712–1716 checked 2026-11), so only a window that opened right after the loop's
/// own interaction counts, and never one that other players or the player's state open.
/// </summary>
public sealed class FetePrompt
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Words of the Addon prompts that belong to the player: raise 112/113, party / linkshell /
    /// company invites, teleport offers 166/1800, return 111, trades 102433/102434, repair
    /// 14935–14944, duels and custom matches 10716/13823, and everything that gives something up.
    /// </summary>
    private static readonly string[] PlayerWords =
    [
        "复活", "苏醒", "邀请", "组队", "小队", "团队", "部队", "战队", "通讯贝", "跨服贝", "好友", "申请", "招募",
        "传送", "返回点", "移动到", "随同", "交易", "修理", "镶嵌", "魔晶石", "优质", "对战", "决斗", "观战", "投票",
        "放弃", "退出", "离开", "解散", "丢弃", "出售", "舍弃", "金币", "购买", "登出", "结束游戏",
    ];

    private string? _shown;
    private DateTime _shownSince;
    private DateTime _interactedAt = DateTime.MinValue;
    private string? _shownAtInteraction;

    /// <summary>Call right before the loop interacts or hands something over.</summary>
    /// <param name="open">Text of the prompt open at that moment (null = none): never the loop's.</param>
    public void MarkInteraction(DateTime now, string? open)
    {
        _interactedAt = now;
        _shownAtInteraction = open;
        Observe(now, open);
    }

    /// <summary>True when the open prompt may be answered yes. False leaves it untouched.</summary>
    public bool MayConfirm(DateTime now, string? open)
    {
        Observe(now, open);
        if (string.IsNullOrWhiteSpace(open) || open == _shownAtInteraction)
            return false;
        if (PlayerWords.Any(word => open.Contains(word, StringComparison.Ordinal)))
            return false;
        return _interactedAt != DateTime.MinValue && _shownSince >= _interactedAt && _shownSince - _interactedAt <= Window;
    }

    private void Observe(DateTime now, string? open)
    {
        if (open is null)
            _shownAtInteraction = null;
        if (open == _shown)
            return;
        _shown = open;
        _shownSince = now;
    }
}
