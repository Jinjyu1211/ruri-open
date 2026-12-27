using System;
using System.Collections.Generic;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Automation;
using Ruri.Core.Dailies;
using Ruri.Core.Fete;
using Ruri.Core.Models;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

/// <summary>Guards before a window is answered or something is handed over.</summary>
public sealed class PromptGuardTests
{
    private static readonly string[] SheetTexts =
    [
        "要修理当前所有装备吗？\n费用：", "要修理当前所有装备吗？\n",
        "确定要接连将装备中、兵装库、物品分页内\n所有可以修理的装备都修好吗？\n",
    ];

    [Theory]
    [InlineData("要修理当前所有装备吗？\n消耗：8级暗物质 × 12", RepairPromptKind.SelfRepair)]
    [InlineData("要修理当前所有装备吗？\r消耗：8级暗物质 × 12\r没有所需暗物质，将使用更高级的暗物质替代。", RepairPromptKind.SelfRepair)]
    [InlineData("确定要接连将装备中、兵装库、物品分页内\n所有可以修理的装备都修好吗？\n消耗：8级暗物质 × 3", RepairPromptKind.SelfRepair)]
    [InlineData("要修理当前所有装备吗？\n费用：1,234", RepairPromptKind.NpcRepair)]
    [InlineData("确定要接受修理请求吗？", RepairPromptKind.Other)]
    [InlineData("接受某人发动的“完全复活”吗？", RepairPromptKind.Other)]
    [InlineData("确定要交易优质道具吗？", RepairPromptKind.Other)]
    [InlineData("", RepairPromptKind.Other)]
    [InlineData(null, RepairPromptKind.Other)]
    public void RepairPrompt_OnlyRepairAllIsAnswered(string? prompt, RepairPromptKind expected)
    {
        Assert.Equal(expected, RepairPrompt.Classify(prompt, SheetTexts));
        Assert.Equal(expected, RepairPrompt.Classify(prompt));
    }

    private static readonly HandInCandidate Nq = new(100, false, 0);
    private static readonly HandInCandidate Hq = new(100, true, 0);
    private static readonly HandInCandidate NqMelded = new(100, false, 1);
    private static readonly HandInCandidate HqMelded = new(100, true, 2);

    [Fact]
    public void HandIn_TakesTheQualityAskedForAndNeverMelded()
    {
        var nq = new HandInChoice(HandInQuality.Nq);
        var hq = new HandInChoice(HandInQuality.PreferHq);
        Assert.Equal(1, nq.Pick([Hq, Nq], 2));
        Assert.Equal(-1, nq.Pick([Hq, HqMelded], 2));
        Assert.Equal(-1, nq.Pick([Hq], 1));
        Assert.Equal(1, hq.Pick([Nq, Hq], 2));
        Assert.Equal(1, hq.Pick([HqMelded, Nq], 2));
        Assert.Equal(-1, hq.Pick([HqMelded, NqMelded], 2));
        Assert.Equal(1, HandInChoice.Any.Pick([HqMelded, Hq], 2));
        Assert.Equal(-1, HandInChoice.Any.Pick([NqMelded], 1));
        Assert.Equal(0, new HandInChoice(HandInQuality.Nq, AllowMateria: true).Pick([NqMelded, Nq], 2));
    }

    [Fact]
    public void HandIn_UnreadableListTakesOnlyASingleRow()
    {
        foreach (var quality in Enum.GetValues<HandInQuality>())
        {
            var choice = new HandInChoice(quality);
            Assert.Equal(0, choice.Pick(null, 1));
            Assert.Equal(-1, choice.Pick(null, 2));
            Assert.Equal(-1, choice.Pick([Nq], 2));
            Assert.Equal(-1, choice.Pick([Nq, Hq, Nq], 2));
            Assert.Equal(-1, choice.Pick([], 0));
        }
    }

    [Theory]
    [InlineData(true, 0, 0, 3, true)] // asked for, none owned before
    [InlineData(true, 2, 2, 3, false)] // only the player's own
    [InlineData(true, 2, 5, 3, true)] // the run made three more
    [InlineData(true, 2, 4, 3, false)]
    [InlineData(false, 0, 1, 1, true)] // came out HQ by chance
    [InlineData(false, 1, 1, 1, false)]
    public void HandIn_HqOnlyBeyondWhatThePlayerHad(bool preferHq, int before, int now, int needed, bool expected)
        => Assert.Equal(expected, HandInChoice.HqAllowed(preferHq, before, now, needed));

    [Fact]
    public void Folklore_NeededOnlyWithoutAnOrdinaryNode()
    {
        Assert.Equal(0u, FolkloreRules.RequiredCategory(0, []));
        Assert.Equal(7u, FolkloreRules.RequiredCategory(0, [7, 7]));
        Assert.Equal(0u, FolkloreRules.RequiredCategory(0, [7, 0]));
        Assert.Equal(0u, FolkloreRules.RequiredCategory(0, [0, 7]));
        Assert.Equal(9u, FolkloreRules.RequiredCategory(9, []));
    }

    [Fact]
    public void Folklore_BuyRules()
    {
        Assert.Null(FolkloreRules.BuyProblem(true, 3200, 1600, "书", "紫票"));
        Assert.Null(FolkloreRules.BuyProblem(true, 1600, 1600, "书", "紫票"));
        Assert.Contains("只有 1599", FolkloreRules.BuyProblem(true, 1599, 1600, "书", "紫票"));
        Assert.Contains("设置", FolkloreRules.BuyProblem(false, 9999, 1600, "书", "紫票"));
        Assert.NotNull(FolkloreRules.BuyProblem(true, 9999, 0, "书", "紫票"));
        Assert.Contains("花 1600 紫票", FolkloreRules.PurchaseNote("鱼", "书", 1600, "紫票", 4000));
        Assert.True(new PluginConfiguration().AutoBuyFolklore);
    }

    [Fact]
    public void Fete_OnlyPromptsOpenedRightAfterItsOwnInteraction()
    {
        var t = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        var prompts = new FetePrompt();
        // Nothing done yet: the player's prompt.
        Assert.False(prompts.MayConfirm(t, "要参加吗？"));
        // Still the same prompt while the loop interacts: not its own.
        prompts.MarkInteraction(t.AddSeconds(1), "要参加吗？");
        Assert.False(prompts.MayConfirm(t.AddSeconds(1.5), "要参加吗？"));
        // Closed, then opened by the interaction.
        prompts.MarkInteraction(t.AddSeconds(10), null);
        Assert.False(prompts.MayConfirm(t.AddSeconds(11), null));
        Assert.True(prompts.MayConfirm(t.AddSeconds(12), "要交出玩偶吗？"));
        // It may be answered later too, it opened in time.
        Assert.True(prompts.MayConfirm(t.AddSeconds(20), "要交出玩偶吗？"));
        // Too late after the interaction.
        prompts.MarkInteraction(t.AddSeconds(30), null);
        Assert.False(prompts.MayConfirm(t.AddSeconds(33.5), "要交出玩偶吗？"));
    }

    [Theory]
    [InlineData("接受复活吗？")]
    [InlineData("接受某人发动的“完全复活”吗？")]
    [InlineData("收到了某人发动的传送，要随同前往“天穹街”吗？")]
    [InlineData("某人邀请您的小队进行自定赛。\n要进行对战吗？")]
    [InlineData("确定要交易优质道具吗？")]
    [InlineData("确定要移动到“某服”吗？")]
    [InlineData("确定要接受修理请求吗？")]
    [InlineData("陷入无法战斗状态。\n要传送到返回点吗？")]
    public void Fete_NeverAnswersThePlayersPrompts(string prompt)
    {
        var t = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        var prompts = new FetePrompt();
        prompts.MarkInteraction(t, null);
        Assert.False(prompts.MayConfirm(t.AddSeconds(1), prompt));
    }

    [Fact]
    public void WorldVisit_RecognisesOnlyItsOwnWindows()
    {
        Assert.True(WorldVisitWindows.IsAetheryteMenu(["都市传送网", "跨界传送（前往其他服务器游玩）", "取消"]));
        Assert.True(WorldVisitWindows.IsAetheryteMenu([" 设置返回点", "取消"]));
        Assert.False(WorldVisitWindows.IsAetheryteMenu(["出售道具", "雇员探险", "取消"]));
        Assert.False(WorldVisitWindows.IsAetheryteMenu([]));
        Assert.True(WorldVisitWindows.IsVisitConfirm("确定要移动到“萌芽池”吗？", "萌芽池"));
        Assert.False(WorldVisitWindows.IsVisitConfirm("确定要移动到“神意之地”吗？", "萌芽池"));
        Assert.False(WorldVisitWindows.IsVisitConfirm("确定要移动到系统自动分配的副本区吗？", "萌芽池"));
        Assert.False(WorldVisitWindows.IsVisitConfirm("收到了萌芽池的某人的组队邀请", "萌芽池"));
        Assert.False(WorldVisitWindows.IsVisitConfirm(null, "萌芽池"));
        Assert.True(WorldVisitWindows.ShouldClose(openBefore: false, recognised: true, interacted: true));
        Assert.False(WorldVisitWindows.ShouldClose(openBefore: true, recognised: true, interacted: true));
        Assert.False(WorldVisitWindows.ShouldClose(openBefore: false, recognised: false, interacted: true));
        Assert.False(WorldVisitWindows.ShouldClose(openBefore: false, recognised: true, interacted: false));
    }

    [Theory]
    [InlineData(635u, "神拳痕", 635u, "神拳痕", true)]
    [InlineData(131u, "", 130u, "乌尔达哈来生回廊", false)]
    [InlineData(0u, "乌尔达哈现世回廊", 130u, "乌尔达哈来生回廊", false)]
    [InlineData(0u, "神拳痕", 635u, "神拳痕", true)]
    [InlineData(0u, "", 635u, "神拳痕", false)]
    [InlineData(0u, "", 635u, "", false)]
    public void Purchase_VendorPositionNeedsTheSameZone(uint offerId, string offerName, uint currentId, string currentName, bool expected)
        => Assert.Equal(expected, OmniToolboxPurchaseAdapter.IsVendorZone(offerId, offerName, currentId, currentName));
}
