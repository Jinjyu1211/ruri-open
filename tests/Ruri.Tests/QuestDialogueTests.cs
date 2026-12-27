using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Dailies;
using Ruri.Quests.Dialogue;
using Ruri.Quests.Model;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestDialogueTests
{
    private const string Sheet = "quest/046/TstAaa001_04601";
    private static readonly QuestElementId Quest = QuestElementId.Quest(4601);
    private static readonly QuestWindowState NoState = new() { DutyActions = false };

    private sealed class FakeText : IQuestTextSource
    {
        public Dictionary<(string Sheet, string Key), QuestGameText> Keys { get; } = [];

        public Dictionary<(string Sheet, uint Row), QuestGameText> Rows { get; } = [];

        public Dictionary<uint, QuestWarpText[]> Warps { get; } = [];

        public Dictionary<ushort, string> Names { get; } = new() { [4601] = "宇宙尽头的咖啡厅", [4602] = "另一个任务" };

        public FakeText()
        {
            Addon(3, "是");
            Addon(196, "要返回到<>吗？");
            Addon(281, "要跳过这段过场动画吗？");
            Addon(2090, "“<>”被分成了多个副本区。<>请选择准备前往的副本区。");
            Addon(3290, "“<>”×<>需要提交<>张军票。<>要交换吗？");
            Addon(102391, "确定将陆行鸟命名为“<>”吗？");
            Addon(3406, "确定要以<>的价格购买<>×<>吗？");
            Addon(5882, "确定要跳过动画吗？");
            Addon(6355, "要移动到<>第<>区吗？");
            Addon(102236, "当前职业等级低于该任务等级，所获得的经验值会减少。确定要接受任务吗？");
            Addon(102306, "要将这里添加到收藏夹吗？");
            Addon(102421, "要开始“<>”的战斗吗？<><>※此任务是等级同步任务，<>");
            Addon(102433, "确定要交易镶有魔晶石的道具吗？<>镶嵌的魔晶石会被一同交易过去。");
            Addon(102434, "确定要交易优质道具吗？");
            Addon(102686, "要消耗<>(持有数量：<>)进行免费传送吗？");
            Keys[(Sheet, "Q1")] = QuestGameText.Plain("要怎么回答？");
            Keys[(Sheet, "A1")] = QuestGameText.Plain("先喝咖啡");
            Keys[(Sheet, "A2")] = QuestGameText.Plain("先干活");
            Keys[(Sheet, "EMPTY")] = QuestGameText.Plain(string.Empty);
            Keys[(Sheet, "YN")] = QuestGameText.Plain("要搬运箱子吗？");
            Keys[(Sheet, "TEXT_X_INSTANCE_BATTLE_YESNO_TITLE")] = QuestGameText.Plain("要开始“利剑与铁拳的交锋”的战斗吗？");
        }

        /// <summary>"&lt;&gt;" stands for a macro.</summary>
        public static QuestGameText Macros(string text, string? evaluated = null)
        {
            var fragments = new List<(string, bool)>();
            var parts = text.Split("<>");
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                    fragments.Add((string.Empty, true));
                if (parts[i].Length > 0)
                    fragments.Add((parts[i], false));
            }

            var plain = string.Concat(parts);
            return new QuestGameText(evaluated is null ? [plain] : [plain, evaluated], QuestTextMatch.PatternOf(fragments));
        }

        private void Addon(uint row, string text) => Rows[("Addon", row)] = Macros(text);

        public string? QuestSheet(QuestElementId quest) => quest == Quest ? Sheet : null;

        public string? QuestName(QuestElementId quest) => quest.Kind == QuestElementKind.Quest ? Names.GetValueOrDefault(quest.Value) : null;

        public QuestGameText? Key(string sheet, string key) => Keys.GetValueOrDefault((sheet, key));

        public QuestGameText? Row(string sheet, uint rowId) => Rows.GetValueOrDefault((sheet, rowId));

        public IReadOnlyList<QuestGameText> KeysContaining(string sheet, string keyPart)
            => Keys.Where(entry => entry.Key.Sheet == sheet && entry.Key.Key.Contains(keyPart)).Select(static entry => entry.Value).ToArray();

        public IReadOnlyList<QuestWarpText> WarpsTo(uint territory) => Warps.GetValueOrDefault(territory) ?? [];

        public string? TerritoryName(uint territory) => territory == 1055 ? "无人岛" : null;
    }

    private static QuestDialogueChoice List(string? prompt, string answer) => new()
    {
        Type = QuestDialogueChoiceType.List,
        Prompt = new QuestTextRef(prompt, null),
        Answer = new QuestTextRef(answer, null),
    };

    private static QuestDialogueChoice YesNo(string prompt, bool yes = true) => new()
    {
        Type = QuestDialogueChoiceType.YesNo,
        Prompt = new QuestTextRef(prompt, null),
        Yes = yes,
    };

    private static QuestStep Step(params QuestDialogueChoice[] choices) => new()
    {
        Type = QuestStepType.Interact,
        Territory = 1,
        DialogueChoices = choices,
    };

    private static QuestDialogueContext Context(QuestStep step, params QuestStep[] more) => new()
    {
        Quest = Quest,
        Sequence = 1,
        Step = step,
        SequenceSteps = [step, .. more],
    };

    private static QuestListWindow Menu(string? prompt, params string[] entries) => new(QuestListKind.SelectString, prompt, entries);

    private static QuestListWindow IconMenu(string? prompt, params string[] entries) => new(QuestListKind.SelectIconString, prompt, entries);

    private static QuestDialogueMatcher Matcher(FakeText? text = null) => new(text ?? new FakeText());

    private static void AssertPress(int index, QuestAnswer answer)
    {
        Assert.Equal(QuestAnswerKind.Press, answer.Kind);
        Assert.Equal(index, answer.Index);
    }

    private static void AssertRefused(QuestAnswer answer)
    {
        Assert.Equal(QuestAnswerKind.Refuse, answer.Kind);
        Assert.NotEmpty(answer.Why);
    }

    // ---------------- texts ----------------

    [Theory]
    [InlineData("要怎么回答？", "要怎么回答？", true)]
    [InlineData("要怎么回答？", "要怎么\n回答？", true)]
    [InlineData("要怎么回答？", "要怎么回答？\n第二行", true)]
    [InlineData("A–B", "A-B", true)]
    [InlineData("使用 陆行鸟", "使用　陆行鸟", true)]
    [InlineData("<italic(1)>“凝梦”<italic(0)>仙子", "“凝梦”仙子", true)]
    [InlineData("<sheet(PlaceName,<sheet(Aetheryte,lnum1,8)>,0)>去", "去", true)]
    [InlineData("任务", "任务", true)]
    [InlineData("要怎么回答？", "要怎么回答", false)]
    [InlineData("", "", false)]
    [InlineData("回答", "要怎么回答", false)]
    public void PlainTextsIgnoreMacrosSpacesAndDashes(string expected, string actual, bool matches)
        => Assert.Equal(matches, QuestTextMatch.MatchesText(expected, actual));

    [Fact]
    public void PatternsMatchMacrosAndAreNotAnchored()
    {
        var pattern = FakeText.Macros("交纳委托品（<>：剩余<>次）").Pattern;
        Assert.True(QuestTextMatch.MatchesPattern(pattern, "交纳委托品（西丝蒂：剩余6次）"));
        Assert.True(QuestTextMatch.MatchesPattern(pattern, "1. 交纳委托品（西丝\n蒂：剩余6次）"));
        Assert.False(QuestTextMatch.MatchesPattern(pattern, "交纳委托品"));
        // Regex characters of the text are literal.
        Assert.False(QuestTextMatch.MatchesPattern(FakeText.Macros("a.c(<>)").Pattern, "abc(1)"));
        Assert.False(QuestTextMatch.HasLiteral(FakeText.Macros("<>").Pattern));
        Assert.False(QuestTextMatch.MatchesPattern(string.Empty, "任何文字"));
    }

    [Fact]
    public void EvaluatedMacrosAreComparedToo()
    {
        var text = new QuestExpectedText(FakeText.Macros("要获取<>吗？", "要获取古老的卷轴吗？"), false);
        Assert.True(text.Matches("要获取古老的卷轴吗？"));
        Assert.False(text.Matches("要获取别的东西吗？"));
    }

    // ---------------- lists ----------------

    [Fact]
    public void ListAnswersTheStepsChoice()
        => AssertPress(1, Matcher().AnswerList(Menu("要怎么回答？", "先干活", "先喝咖啡"), Context(Step(List("Q1", "A1"))), NoState));

    [Fact]
    public void ListAnswersAChoiceOfAnotherStepOfTheSequence()
        => AssertPress(0, Matcher().AnswerList(Menu("要怎么回答？", "先干活", "先喝咖啡"), Context(Step(), Step(List("Q1", "A2"))), NoState));

    [Fact]
    public void CurrentStepComesBeforeTheOthers()
        => AssertPress(1, Matcher().AnswerList(Menu("要怎么回答？", "先干活", "先喝咖啡"),
            Context(Step(List("Q1", "A1")), Step(List("Q1", "A2"))), NoState));

    [Theory]
    [InlineData("别的问题？")]
    [InlineData(null)]
    public void ListWithAnotherQuestionIsRefused(string? prompt)
        => AssertRefused(Matcher().AnswerList(Menu(prompt, "先干活", "先喝咖啡"), Context(Step(List("Q1", "A1"))), NoState));

    [Fact]
    public void ListWithoutTheAnswerIsRefused()
        => AssertRefused(Matcher().AnswerList(Menu("要怎么回答？", "先干活", "离开"), Context(Step(List("Q1", "A1"))), NoState));

    [Fact]
    public void MissingTextsAreRefused()
        => AssertRefused(Matcher().AnswerList(Menu("要怎么回答？", "先干活"), Context(Step(List("NOPE", "A2"), List("Q1", "NOPE"))), NoState));

    [Fact]
    public void EmptyQuestionOfTheSheetGoesWithAnEmptyQuestion()
    {
        var context = Context(Step(List("EMPTY", "A1")));
        AssertPress(0, Matcher().AnswerList(Menu(string.Empty, "先喝咖啡"), context, NoState));
        AssertRefused(Matcher().AnswerList(Menu("要怎么回答？", "先喝咖啡"), context, NoState));
    }

    [Fact]
    public void ChoiceWithoutQuestionNeedsAMenuWithoutQuestionOfTheStepItself()
    {
        var choice = List(null, "A1");
        AssertPress(1, Matcher().AnswerList(IconMenu(string.Empty, "交谈", "先喝咖啡"), Context(Step(choice)), NoState));
        AssertRefused(Matcher().AnswerList(IconMenu("要做什么？", "先喝咖啡"), Context(Step(choice)), NoState));
        AssertRefused(Matcher().AnswerList(Menu(null, "先喝咖啡"), Context(Step(choice)), NoState));
        AssertRefused(Matcher().AnswerList(IconMenu(null, "先喝咖啡"), Context(Step(), Step(choice)), NoState));
    }

    [Fact]
    public void TargetOfAChoiceMustBeTargeted()
    {
        var context = Context(Step(List("Q1", "A1") with { Target = 2011009 }));
        var menu = Menu("要怎么回答？", "先喝咖啡");
        AssertRefused(Matcher().AnswerList(menu, context, NoState with { TargetBaseId = 5 }));
        AssertPress(0, Matcher().AnswerList(menu, context, NoState with { TargetBaseId = 2011009 }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void NoDutyActionsSkipsTheChoiceUnlessKnownAbsent(bool? dutyActions)
    {
        var context = Context(Step(
            List("Q1", "A1") with { SpecialCondition = QuestDialogueSpecialCondition.NoDutyActions },
            List("Q1", "A2")));
        var menu = Menu("要怎么回答？", "先喝咖啡", "先干活");
        AssertPress(1, Matcher().AnswerList(menu, context, NoState with { DutyActions = dutyActions }));
        AssertPress(0, Matcher().AnswerList(menu, context, NoState));
    }

    [Fact]
    public void QuestListPicksTheQuestByItsWholeName()
    {
        var context = Context(Step() with { Type = QuestStepType.AcceptQuest, PickUpQuestId = 4602 });
        AssertPress(1, Matcher().AnswerList(IconMenu(null, "闲聊", "宇宙尽头的咖啡厅"), context, NoState));
        AssertPress(0, Matcher().AnswerList(IconMenu(null, "另一个任务", "闲聊"), context, NoState));
        AssertRefused(Matcher().AnswerList(IconMenu(null, "宇宙尽头的咖啡厅（后篇）", "闲聊"), context, NoState));
        AssertRefused(Matcher().AnswerList(IconMenu("要做什么？", "宇宙尽头的咖啡厅"), context, NoState));
        // Allied society lists have a title.
        AssertPress(0, Matcher().AnswerList(IconMenu("要做什么？", "宇宙尽头的咖啡厅") with { Title = "今天的任务" }, context, NoState));
    }

    [Fact]
    public void ShopMenuAndTaxiStand()
    {
        var text = new FakeText();
        text.Rows[("GilShop", 262174)] = QuestGameText.Plain("购买杂货");
        text.Keys[("transport/ChocoboTaxiStand", "TEXT_CHOCOBOTAXISTAND_00000_Q1_000_1")] = QuestGameText.Plain("要做什么？");
        text.Keys[("transport/ChocoboTaxiStand", "TEXT_CHOCOBOTAXISTAND_00000_A1_000_3")] = QuestGameText.Plain("取消");
        var shop = Context(Step() with { Type = QuestStepType.PurchaseItem, PurchaseMenu = new QuestPurchaseMenu("GilShop", 262174) });
        AssertPress(1, Matcher(text).AnswerList(IconMenu(null, "购买武器", "购买杂货"), shop, NoState));
        AssertRefused(Matcher(text).AnswerList(IconMenu(null, "购买武器"), shop, NoState));
        var taxi = Context(Step() with { Type = QuestStepType.UnlockTaxiStand });
        AssertPress(2, Matcher(text).AnswerList(Menu("要做什么？", "使用陆行鸟运输", "听取说明", "取消"), taxi, NoState));
    }

    [Fact]
    public void AetheryteRegistrationNeedsAFreeSlot()
    {
        var text = new FakeText();
        text.Keys[("transport/Aetheryte", "TEXT_AETHERYTE_MAINMENU_TITLE")] = FakeText.Macros("<>");
        text.Keys[("transport/Aetheryte", "TEXT_AETHERYTE_REGISTER_FAVORITE")] = FakeText.Macros("<> 添加到收藏夹");
        var context = Context(Step() with { Type = QuestStepType.RegisterFreeOrFavoredAetheryte });
        var menu = Menu("乌尔达哈", "城内传送", " 添加到收藏夹");
        AssertPress(1, Matcher(text).AnswerList(menu, context, NoState with { AetheryteSlot = QuestAetheryteSlot.Favourite }));
        AssertRefused(Matcher(text).AnswerList(menu, context, NoState));
        AssertPress(0, Matcher(text).AnswerYesNo("要将这里添加到收藏夹吗？", context, NoState with { AetheryteSlot = QuestAetheryteSlot.Favourite }));
        AssertRefused(Matcher(text).AnswerYesNo("要将这里添加到收藏夹吗？", context, NoState));
    }

    [Fact]
    public void CutsceneSkipOnlyInACutsceneAndWhenAllowed()
    {
        var menu = Menu("要跳过这段过场动画吗？", "是", "否");
        var context = Context(Step());
        var inCutscene = NoState with { InCutscene = true };
        AssertPress(0, Matcher().AnswerList(menu, context, inCutscene));
        AssertPress(0, Matcher().AnswerYesNo("要跳过这段过场动画吗？", context, inCutscene));
        AssertRefused(Matcher().AnswerList(menu, context, NoState));
        AssertRefused(Matcher().AnswerList(menu with { Entries = ["好", "不好"] }, context, inCutscene));
        AssertRefused(Matcher().AnswerList(menu, context with { Options = new QuestDialogueOptions { SkipCutscenes = false } }, inCutscene));
    }

    [Fact]
    public void InstanceListTakesTheFirst()
        => AssertPress(0, Matcher().AnswerList(Menu("“图莱尤拉”被分成了多个副本区。\n请选择准备前往的副本区。", "1区", "2区"), Context(Step()), NoState));

    [Fact]
    public void PlayerPicksDialogueWhenSetSo()
    {
        var options = new QuestDialogueOptions { AnswerDialogue = false };
        var context = Context(Step(List("Q1", "A1"), YesNo("YN"))) with { Options = options };
        AssertRefused(Matcher().AnswerList(Menu("要怎么回答？", "先喝咖啡"), context, NoState));
        AssertRefused(Matcher().AnswerYesNo("要搬运箱子吗？", context, NoState));
    }

    // ---------------- yes / no ----------------

    [Fact]
    public void YesNoAnswersTheStepsChoice()
    {
        AssertPress(0, Matcher().AnswerYesNo("要搬运箱子吗？", Context(Step(YesNo("YN"))), NoState));
        AssertPress(1, Matcher().AnswerYesNo("要搬运箱子吗？", Context(Step(YesNo("YN", yes: false))), NoState));
    }

    [Theory]
    [InlineData("确定要放弃任务吗？")]
    [InlineData("要接受某人发来的传送邀请吗？")]
    [InlineData("")]
    [InlineData(null)]
    public void UnrelatedYesNoIsRefused(string? prompt)
        => AssertRefused(Matcher().AnswerYesNo(prompt, Context(Step(YesNo("YN"))), NoState));

    [Fact]
    public void ChoiceWithoutQuestionNeverAnswersYesNo()
        => AssertRefused(Matcher().AnswerYesNo("确定要丢弃吗？", Context(Step(new QuestDialogueChoice { Type = QuestDialogueChoiceType.YesNo, Yes = true })), NoState));

    [Fact]
    public void PatternWithoutLiteralNeverAnswersYesNo()
    {
        var text = new FakeText();
        text.Keys[(Sheet, "ANY")] = FakeText.Macros("<>");
        AssertRefused(Matcher(text).AnswerYesNo("确定要丢弃吗？", Context(Step(YesNo("ANY") with { PromptIsRegularExpression = true })), NoState));
    }

    [Fact]
    public void TravelIsConfirmedOnlyToTheStepsTerritory()
    {
        var text = new FakeText();
        text.Warps[128] = [new QuestWarpText("要前往4层的利姆萨·罗敏萨飞艇坪吗？", "4层：利姆萨·罗敏萨飞艇坪")];
        const string Prompt = "要前往4层的利姆萨·罗敏萨飞艇坪吗？";
        AssertPress(0, Matcher(text).AnswerYesNo(Prompt, Context(Step() with { TargetTerritory = 128 }), NoState));
        AssertRefused(Matcher(text).AnswerYesNo(Prompt, Context(Step() with { TargetTerritory = 129 }), NoState));
        AssertRefused(Matcher(text).AnswerYesNo(Prompt, Context(Step()), NoState));
        AssertPress(1, Matcher(text).AnswerList(IconMenu(null, "闲聊", "4层：利姆萨·罗敏萨飞艇坪"), Context(Step() with { TargetTerritory = 128 }), NoState));
        // The step before may be the one that travels.
        var previous = Step() with { TargetTerritory = 128 };
        var after = Step();
        AssertPress(0, Matcher(text).AnswerYesNo(Prompt,
            new QuestDialogueContext { Quest = Quest, Step = after, StepIndex = 1, SequenceSteps = [previous, after] }, NoState));
    }

    [Fact]
    public void IslandNeedsItsName()
    {
        var context = Context(Step() with { TargetTerritory = 1055 });
        AssertPress(0, Matcher().AnswerYesNo("要前往无人岛吗？", context, NoState));
        AssertRefused(Matcher().AnswerYesNo("确定要丢弃吗？", context, NoState));
    }

    [Fact]
    public void ReturnTicketsAndWards()
    {
        var context = Context(Step() with { TargetTerritory = 339 });
        const string Return = "要返回到利姆萨·罗敏萨下层甲板吗？";
        AssertRefused(Matcher().AnswerYesNo(Return, context, NoState));
        AssertPress(0, Matcher().AnswerYesNo(Return, context, NoState with { ReturnRequested = true }));
        const string Ticket = "要消耗传送网使用券(持有数量：12)进行免费传送吗？";
        AssertPress(1, Matcher().AnswerYesNo(Ticket, context, NoState));
        AssertPress(0, Matcher().AnswerYesNo(Ticket, context with { Options = new QuestDialogueOptions { UseAetheryteTickets = true } }, NoState));
        const string Ward = "要移动到海雾村第3区吗？";
        AssertPress(0, Matcher().AnswerYesNo(Ward, context, NoState with { HousingBlocksOpen = true }));
        AssertRefused(Matcher().AnswerYesNo(Ward, context, NoState));
        AssertRefused(Matcher().AnswerYesNo("要放弃房屋吗？", context, NoState with { HousingBlocksOpen = true }));
    }

    [Fact]
    public void PurchaseIsConfirmedOnlyWhenRuriOrdered()
    {
        const string Prompt = "确定要以1,200的价格购买木工锯×3吗？";
        AssertRefused(Matcher().AnswerYesNo(Prompt, Context(Step()), NoState));
        AssertPress(0, Matcher().AnswerYesNo(Prompt, Context(Step()), NoState with { PurchasePending = true }));
    }

    [Theory]
    [InlineData("“双蛇党陆行鸟券”×1需要提交200张军票。\n要交换吗？", true)]
    [InlineData("“双蛇党陆行鸟券”×2需要提交200张军票。\n要交换吗？", false)]
    [InlineData("“双蛇党陆行鸟券”×1需要提交2,000张军票。\n要交换吗？", false)]
    [InlineData("“黑涡团陆行鸟券”×1需要提交200张军票。\n要交换吗？", false)]
    public void SealExchangeIsConfirmedOnlyForTheOrder(string prompt, bool confirmed)
    {
        AssertRefused(Matcher().AnswerYesNo(prompt, Context(Step()), NoState));
        var answer = Matcher().AnswerYesNo(prompt, Context(Step()), NoState with { ExchangeOrder = new QuestExchangeOrder("双蛇党陆行鸟券", 1, 200) });
        Assert.Equal(confirmed ? QuestAnswerKind.Press : QuestAnswerKind.Refuse, answer.Kind);
    }

    [Fact]
    public void OrderReadsNumbersWithSeparators()
    {
        Assert.True(new QuestExchangeOrder("3号箱", 10, 12345).Matches("“3号箱”×10需要提交12,345张军票。"));
        Assert.False(new QuestExchangeOrder("3号箱", 10, 12345).Matches("“3号箱”×10需要提交12,345张军票，另加1张。"));
        Assert.False(new QuestExchangeOrder(string.Empty, 1, 1).Matches("×1需要提交1张军票。"));
    }

    [Fact]
    public void ChocoboNameIsConfirmedOnlyWhenRuriTypedIt()
    {
        const string Prompt = "确定将陆行鸟命名为“小黄”吗？";
        AssertRefused(Matcher().AnswerYesNo(Prompt, Context(Step()), NoState));
        AssertRefused(Matcher().AnswerYesNo(Prompt, Context(Step()), NoState with { TypedName = "小黑" }));
        AssertPress(0, Matcher().AnswerYesNo(Prompt, Context(Step()), NoState with { TypedName = "小黄" }));
    }

    [Theory]
    [InlineData(" 小黄 ", "小黄")]
    [InlineData("Boko", "Boko")]
    [InlineData("B", null)]
    [InlineData("Bo ko", null)]
    [InlineData("Boko1", null)]
    [InlineData("abcdefghijklmnopqrstu", null)]
    [InlineData(null, null)]
    public void ChocoboNames(string? name, string? clean) => Assert.Equal(clean, QuestChocoboName.Clean(name));

    [Theory]
    [InlineData(0, 10, 500, 1, null)]
    [InlineData(1, 10, 500, 0, null)]
    [InlineData(0, 10, 199, 0, "军票不够")]
    [InlineData(0, 0, 500, 0, "背包没有空位")]
    public void ExchangePlan(int owned, int room, long seals, int count, string? problem)
    {
        var (next, why) = QuestExchangePlan.Next(new QuestExchangeState(1, owned, room, [new QuestExchangeCost("军票", 200, seals)]));
        Assert.Equal(count, next);
        if (problem is null)
            Assert.Null(why);
        else
            Assert.Contains(problem, why);
    }

    [Fact]
    public void ExchangePlanNeedsEveryCost()
    {
        Assert.NotNull(QuestExchangePlan.Next(new QuestExchangeState(3, 0, 99, [])).Problem);
        Assert.NotNull(QuestExchangePlan.Next(new QuestExchangeState(3, 0, 99, [new("甲", 1, 9), new("乙", 4, 9)])).Problem);
        Assert.Equal(3, QuestExchangePlan.Next(new QuestExchangeState(3, 0, 99, [new("甲", 1, 9), new("乙", 3, 9)])).Count);
        Assert.Equal(2, QuestExchangePlan.Next(new QuestExchangeState(3, 1, 99, [new("甲", 1, 9)])).Count);
    }

    [Fact]
    public void ExchangeWindowRows()
    {
        var values = new Dictionary<int, uint> { [4] = 3, [1066] = 10, [1067] = 47750, [1068] = 12, [1311] = 7, [457] = 500, [86] = 1500 };
        uint? Value(int index) => values.TryGetValue(index, out var value) ? value : null;
        var row = QuestExchangeWindow.Find(Value, 47750, true);
        Assert.Equal((7u, 500u), (row!.Index, row.Costs.Single().Amount));
        Assert.Null(QuestExchangeWindow.Find(Value, 99, true));
        // Paid in items, but there is no item cost.
        Assert.Null(QuestExchangeWindow.Find(Value, 47750, false));
        values[3141 + 3] = 26807;
        Assert.Null(QuestExchangeWindow.Find(Value, 47750, false));
        values[2775 + 3] = 600;
        Assert.Equal([(26807u, 600u)], QuestExchangeWindow.Find(Value, 47750, false)!.Costs);
        // Twice in the list: not known which one.
        values[1068] = 47750;
        Assert.Null(QuestExchangeWindow.Find(Value, 47750, true));
        values[1068] = 12;
        values[4] = 4000;
        Assert.Null(QuestExchangeWindow.Find(Value, 47750, true));
        values.Remove(4);
        Assert.Null(QuestExchangeWindow.Find(Value, 47750, true));
    }

    [Fact]
    public void SealShopEntries()
    {
        var entry = new QuestSealShopEntry(2, 1, 1, 6, 200, 1);
        Assert.Null(QuestSealShop.WhyNot(entry, 2, 1));
        Assert.NotNull(QuestSealShop.WhyNot(entry, 1, 9));
        Assert.NotNull(QuestSealShop.WhyNot(entry, 2, 0));
        Assert.NotNull(QuestSealShop.WhyNot(entry with { Tier = 2 }, 2, 9));
        Assert.NotNull(QuestSealShop.WhyNot(entry with { Category = 2 }, 2, 9));
        Assert.NotNull(QuestSealShop.WhyNot(null, 2, 9));
    }

    [Fact]
    public void Deliveries()
    {
        IReadOnlyList<QuestStep> steps =
        [
            new() { Type = QuestStepType.Craft, Territory = 962, ItemId = 35588, ItemCount = 6 },
            new() { Type = QuestStepType.CompleteQuest, Territory = 962 },
        ];
        bool[] some = [true, true, false, true, true, true];
        bool[] all = [true, true, true, true, true, true];
        Assert.Equal(new QuestCraftworksStep(QuestCraftworksAction.Fill, 2), QuestCraftworksPlan.Next(new(35588, some, 6, false), steps));
        Assert.Equal(new QuestCraftworksStep(QuestCraftworksAction.Fill, 2), QuestCraftworksPlan.Next(new(535588, some, 6, false), steps));
        Assert.Equal(QuestCraftworksAction.Refuse, QuestCraftworksPlan.Next(new(35588, some, 5, false), steps).Action);
        Assert.Equal(QuestCraftworksAction.Refuse, QuestCraftworksPlan.Next(new(35589, some, 6, false), steps).Action);
        Assert.Equal(QuestCraftworksAction.Refuse, QuestCraftworksPlan.Next(new(35588, [], 6, true), steps).Action);
        Assert.Equal(QuestCraftworksAction.Deliver, QuestCraftworksPlan.Next(new(35588, all, 6, true), steps).Action);
        Assert.Equal(QuestCraftworksAction.Wait, QuestCraftworksPlan.Next(new(35588, all, 6, false), steps).Action);
        var gathered = new QuestStep
        {
            Type = QuestStepType.Gather, Territory = 1185, ItemsToGather = [new QuestGatherItem { ItemId = 43899, ItemCount = 6, Collectability = 600 }],
        };
        Assert.Equal([43899u], QuestCraftworksPlan.ItemsOf([gathered]));
    }

    [Fact]
    public void LowLevelAcceptIsConfirmedOnlyAfterAccepting()
    {
        const string Prompt = "当前职业等级低于该任务等级，所获得的经验值会减少。确定要接受任务吗？";
        AssertRefused(Matcher().AnswerYesNo(Prompt, Context(Step()), NoState));
        AssertPress(0, Matcher().AnswerYesNo(Prompt, Context(Step()), NoState with { AcceptPending = true }));
    }

    [Fact]
    public void HighQualityHandInIsConfirmedOnlyWhenOfferedAndAllowed()
    {
        const string Prompt = "确定要交易优质道具吗？";
        var offered = NoState with { HighQualityOffered = true };
        AssertRefused(Matcher().AnswerYesNo(Prompt, Context(Step()), NoState));
        AssertPress(0, Matcher().AnswerYesNo(Prompt, Context(Step()), offered));
        var never = new QuestDialogueOptions { AllowHighQuality = false };
        AssertRefused(Matcher().AnswerYesNo(Prompt, Context(Step()) with { Options = never }, offered));
        AssertPress(0, Matcher().AnswerYesNo(Prompt,
            Context(Step() with { ItemQuality = QuestItemQuality.HighQuality }) with { Options = never }, offered));
    }

    [Fact]
    public void MeldedItemsAreNeverHandedOver()
        => AssertRefused(Matcher().AnswerYesNo("确定要交易镶有魔晶石的道具吗？\n镶嵌的魔晶石会被一同交易过去。", Context(Step()), NoState with { HighQualityOffered = true }));

    [Theory]
    [InlineData("要开始“利剑与铁拳的交锋”的战斗吗？")]
    [InlineData("要开始“终末”的战斗吗？\n\n※此任务是等级同步任务，\n　超过上限时会自动调整")]
    public void SoloBattleStartsOnlyWhenSetSo(string prompt)
    {
        var step = Step() with { Type = QuestStepType.SinglePlayerDuty };
        AssertRefused(Matcher().AnswerYesNo(prompt, Context(step) with { Options = new QuestDialogueOptions { StartSoloDuties = false } }, NoState));
        var start = new QuestDialogueOptions { StartSoloDuties = true, SoloDutyDifficulty = 2 };
        var answer = Matcher().AnswerYesNo(prompt, Context(step) with { Options = start }, NoState);
        Assert.Equal(QuestAnswerKind.StartSoloDuty, answer.Kind);
        Assert.Equal(2, answer.Index);
        AssertRefused(Matcher().AnswerYesNo(prompt, Context(Step()) with { Options = start }, NoState));
        AssertRefused(QuestDialogueMatcher.AnswerDifficulty(Context(step) with { Options = new QuestDialogueOptions { StartSoloDuties = false } }));
        AssertRefused(QuestDialogueMatcher.AnswerDifficulty(Context(Step()) with { Options = start }));
        Assert.Equal(QuestAnswerKind.StartSoloDuty, QuestDialogueMatcher.AnswerDifficulty(Context(step) with { Options = start }).Kind);
    }

    // ---------------- quest windows ----------------

    [Fact]
    public void AcceptWindowMustNameAQuestOfTheStep()
    {
        var context = Context(Step() with { NextQuestId = 4602 });
        Assert.Equal(Quest, Matcher().QuestNamed(["宇宙尽头的咖啡厅", "等级 80"], context));
        Assert.Equal(QuestElementId.Quest(4602), Matcher().QuestNamed(["另一个任务"], context));
        Assert.Null(Matcher().QuestNamed(["另一个任务"], Context(Step())));
        Assert.Null(Matcher().QuestNamed([], context));
    }

    [Fact]
    public void RewardChoicePrefersUpgradeThenPriceThenFirst()
    {
        static QuestRewardOption Option(uint id, uint price, int? upgrade = null, int count = 1, bool hq = false) => new(id, count, hq, price, upgrade);

        Assert.Equal(-1, QuestRewardChoice.Choose([]));
        Assert.Equal(1, QuestRewardChoice.Choose([Option(1, 900, 3), Option(2, 5, 10), Option(3, 9999)]));
        Assert.Equal(2, QuestRewardChoice.Choose([Option(1, 10, -4), Option(2, 5, 0), Option(3, 20)]));
        Assert.Equal(1, QuestRewardChoice.Choose([Option(1, 100), Option(2, 60, count: 2)]));
        Assert.Equal(1, QuestRewardChoice.Choose([Option(1, 100), Option(2, 100, hq: true)]));
        Assert.Equal(0, QuestRewardChoice.Choose([Option(1, 0), Option(2, 0)]));
    }

    [Fact]
    public void HandInTakesNormalQualityFirstAndNeverMelded()
    {
        HandInCandidate[] offered = [new(10, true, 0), new(10, false, 1), new(10, false, 0)];
        HandInCandidate[] onlyHq = [new(10, true, 0)];
        int Take(HandInCandidate[] candidates, bool needs, bool allow)
        {
            foreach (var choice in QuestHandInPlan.Attempts(needs, allow))
            {
                var index = choice.Pick(candidates, candidates.Length);
                if (index >= 0)
                    return index;
            }

            return -1;
        }

        Assert.Equal(2, Take(offered, needs: false, allow: true));
        Assert.Equal(0, Take(offered, needs: true, allow: false));
        Assert.Equal(0, Take(onlyHq, needs: false, allow: true));
        Assert.Equal(-1, Take(onlyHq, needs: false, allow: false));
        Assert.Equal(-1, Take([new HandInCandidate(10, true, 2)], needs: true, allow: true));
    }

    [Fact]
    public void ShopBuysWhatIsMissingAndAffordable()
    {
        Assert.Equal((3, null), QuestShopPlan.Next(new QuestShopState(5, 2, 1000, 100, 99)));
        Assert.Equal((0, null), QuestShopPlan.Next(new QuestShopState(5, 5, 1000, 100, 99)));
        Assert.Equal((99, null), QuestShopPlan.Next(new QuestShopState(150, 0, 100_000, 1, 99)));
        Assert.Equal(0, QuestShopPlan.Next(new QuestShopState(5, 2, 299, 100, 99)).Count);
        Assert.NotNull(QuestShopPlan.Next(new QuestShopState(5, 2, 299, 100, 99)).Problem);
        Assert.NotNull(QuestShopPlan.Next(new QuestShopState(5, 2, 1000, 100, 0)).Problem);
        Assert.NotNull(QuestShopPlan.Next(new QuestShopState(5, 2, 1000, 0, 99)).Problem);
    }

    [Fact]
    public void PointMenuUsesOneChoicePerOpening()
    {
        var points = new PointMenuProgress();
        var context = Context(Step() with { PointMenuChoices = [3, 4] });
        Assert.Equal(3, points.Choice(context, 1));
        points.Sent(1);
        Assert.Equal(3, points.Choice(context, 1));
        Assert.Equal(4, points.Choice(context, 2));
        points.Sent(2);
        Assert.Null(points.Choice(context, 3));
        Assert.Equal(3, points.Choice(context with { StepIndex = 1 }, 4));
        Assert.Null(points.Choice(Context(Step()) with { StepIndex = 2 }, 5));
    }

    [Fact]
    public void GuardPressesAWindowOnceAndRetriesLater()
    {
        var guard = new WindowPressGuard();
        var now = DateTimeOffset.UnixEpoch;
        Assert.True(guard.MayPress("A", 1, "x", now));
        guard.Pressed("A", 1, "x", now);
        Assert.False(guard.MayPress("A", 1, "x", now + TimeSpan.FromMilliseconds(300)));
        Assert.True(guard.MayPress("A", 1, "y", now));
        Assert.True(guard.MayPress("A", 2, "x", now));
        for (var i = 1; i < WindowPressGuard.DefaultPresses; i++)
        {
            now += WindowPressGuard.DefaultRetry;
            Assert.True(guard.MayPress("A", 1, "x", now));
            guard.Pressed("A", 1, "x", now);
        }

        Assert.False(guard.MayPress("A", 1, "x", now + TimeSpan.FromMinutes(1)));
        Assert.True(guard.IsExhausted("A", 1, "x"));
        guard.Forget("A");
        Assert.True(guard.MayPress("A", 1, "x", now));
    }

    [Fact]
    public void HelpWindowsOfOneQuestStayForOthers()
    {
        var book = QuestHelpWindows.Closable.Single(static window => window.Addon == "AkatsukiNote");
        Assert.True(book.Applies(4526));
        Assert.False(book.Applies(4601));
        Assert.False(book.Applies(null));
        Assert.True(QuestHelpWindows.Closable.Single(static window => window.Addon == "Guide").Applies(null));
    }
}
