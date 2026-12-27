using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Quests;
using Ruri.Quests.Model;

namespace Ruri.Quests.Dialogue;

/// <summary>
/// Answers of list and yes/no windows . Only what the step, its sequence or the step's own travel explains is answered;
/// everything else is refused with what was seen.
/// </summary>
public sealed class QuestDialogueMatcher
{
    // Addon rows, read from the CN client 2026-11-23.
    internal const uint AddonYes = 3;
    internal const uint AddonReturn = 196;
    internal const uint AddonSkipCutscene = 281;
    internal const uint AddonPickInstance = 2090;
    internal const uint AddonSealExchange = 3290;
    internal const uint AddonBuy = 3406;
    internal const uint AddonSkipMovie = 5882;
    internal const uint AddonLowLevelAccept = 102236;
    internal const uint AddonFavourite = 102306;
    internal const uint AddonFreeDestination = 102334;
    internal const uint AddonNameChocobo = 102391;
    internal const uint AddonHandInMateria = 102433;
    internal const uint AddonHandInHighQuality = 102434;
    internal const uint AddonTicket = 102686;
    internal static readonly uint[] AddonWard = [6355, 6541, 6542, 6713];
    internal static readonly uint[] AddonSoloDuty = [102421, 102424, 102429];

    /// <summary>Part of the key of a quest's own battle prompt.</summary>
    internal const string SoloDutyKeyPart = "INSTANCE_BATTLE_YESNO_TITLE";

    private const string TaxiSheet = "transport/ChocoboTaxiStand";
    private const string AetheryteSheet = "transport/Aetheryte";
    private const uint IslandSanctuary = 1055;

    private readonly IQuestTextSource _text;

    public QuestDialogueMatcher(IQuestTextSource text) => _text = text ?? throw new ArgumentNullException(nameof(text));

    // ---------------- lists ----------------

    public QuestAnswer AnswerList(QuestListWindow window, QuestDialogueContext context, QuestWindowState state)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        if (window.Entries.Count == 0)
            return QuestAnswer.Refuse("选项还没有读到");
        if (IsSkipPrompt(window.Prompt, state))
        {
            if (!context.Options.SkipCutscenes)
                return QuestAnswer.Refuse("设置为不跳过过场动画");
            var yes = _text.Row("Addon", AddonYes) is { IsEmpty: false } label ? IndexOf(window.Entries, new QuestExpectedText(label, false)) : -1;
            return yes >= 0 ? QuestAnswer.Press(yes, "跳过过场动画") : Unmatched(window, "找不到跳过过场动画的“是”");
        }

        if (window.Kind == QuestListKind.SelectString && AddonMatches(AddonPickInstance, window.Prompt))
            return QuestAnswer.Press(0, "选择副本区");

        if (context.Options.AnswerDialogue)
        {
            foreach (var candidate in ListCandidates(context, state))
            {
                var index = MatchList(window, candidate, state);
                if (index >= 0)
                    return QuestAnswer.Press(index, $"选择“{Short(window.Entries[index])}”");
            }
        }

        if (AnswerTravelList(window, context) is { } travel)
            return travel;

        // Quest lists of NPCs: no question, or a title (allied societies).
        if (window.Kind == QuestListKind.SelectIconString
            && (string.IsNullOrWhiteSpace(window.Prompt) || !string.IsNullOrWhiteSpace(window.Title)))
        {
            foreach (var quest in context.Quests)
            {
                if (_text.QuestName(quest) is not { Length: > 0 } name)
                    continue;
                var index = FindQuest(window.Entries, name);
                if (index >= 0)
                    return QuestAnswer.Press(index, $"选择任务“{name}”");
            }
        }

        return Unmatched(window, context.Options.AnswerDialogue ? "没有和当前任务步骤对应的选项" : "设置为自己选择对话选项");
    }

    private readonly record struct Candidate(QuestElementId Quest, QuestDialogueChoice Choice, bool CurrentStep);

    private static IEnumerable<Candidate> Choices(QuestDialogueContext context, QuestWindowState state, QuestDialogueChoiceType type)
    {
        // Inside a solo battle the choices belong to the step that started it.
        var current = state.InSoloDuty
            ? context.SequenceSteps.FirstOrDefault(static step => step.Type == QuestStepType.SinglePlayerDuty) ?? context.Step
            : context.Step;
        foreach (var choice in current?.DialogueChoices ?? [])
        {
            if (choice.Type == type)
                yield return new Candidate(context.Quest, choice, true);
        }

        foreach (var step in context.SequenceSteps)
        {
            if (ReferenceEquals(step, current))
                continue;
            foreach (var choice in step.DialogueChoices)
            {
                if (choice.Type == type)
                    yield return new Candidate(context.Quest, choice, false);
            }
        }

        foreach (var (quest, choice) in context.ExtraChoices)
        {
            if (choice.Type == type)
                yield return new Candidate(quest, choice, false);
        }
    }

    private static IEnumerable<Candidate> ListCandidates(QuestDialogueContext context, QuestWindowState state)
    {
        foreach (var candidate in Choices(context, state, QuestDialogueChoiceType.List))
            yield return candidate;
        if (context.Step is not { } step)
            yield break;

        if (step.PurchaseMenu is { } menu)
            yield return Own(context.Quest, menu.ExcelSheet, default, new QuestTextRef(null, menu.Key));
        if (step.Type == QuestStepType.UnlockTaxiStand)
        {
            // Opening the menu unlocks the stand; the answer is "cancel".
            yield return Own(context.Quest, TaxiSheet, new QuestTextRef("TEXT_CHOCOBOTAXISTAND_00000_Q1_000_1", null),
                new QuestTextRef("TEXT_CHOCOBOTAXISTAND_00000_A1_000_3", null));
        }

        if (step.Type == QuestStepType.RegisterFreeOrFavoredAetheryte && state.AetheryteSlot != QuestAetheryteSlot.None)
        {
            var answer = state.AetheryteSlot == QuestAetheryteSlot.FreeWithToken
                ? "TEXT_AETHERYTE_REGISTER_TOKEN_FAVORITE"
                : "TEXT_AETHERYTE_REGISTER_FAVORITE";
            yield return Own(context.Quest, AetheryteSheet, new QuestTextRef("TEXT_AETHERYTE_MAINMENU_TITLE", null),
                new QuestTextRef(answer, null), pattern: true);
        }
    }

    private static Candidate Own(QuestElementId quest, string sheet, QuestTextRef prompt, QuestTextRef answer, bool pattern = false)
        => new(quest, new QuestDialogueChoice
        {
            Type = QuestDialogueChoiceType.List,
            ExcelSheet = sheet,
            Prompt = prompt,
            Answer = answer,
            PromptIsRegularExpression = pattern,
            AnswerIsRegularExpression = pattern,
        }, true);

    private int MatchList(QuestListWindow window, Candidate candidate, QuestWindowState state)
    {
        var choice = candidate.Choice;
        if (choice.SpecialCondition == QuestDialogueSpecialCondition.NoDutyActions && state.DutyActions != false)
            return -1;
        if (choice.Answer.IsEmpty || (choice.Target is { } target && target != state.TargetBaseId))
            return -1;

        var hasPrompt = !string.IsNullOrWhiteSpace(window.Prompt);
        if (choice.Prompt.IsEmpty)
        {
            // Nothing but the answer tells the window apart: only for the step itself.
            if (hasPrompt || !candidate.CurrentStep || window.Kind != QuestListKind.SelectIconString)
                return -1;
        }
        else
        {
            if (Resolve(candidate.Quest, choice.ExcelSheet, choice.Prompt) is not { } prompt)
                return -1;
            // Some questions are empty texts in the client (quest 264): they go with an empty question.
            var matches = prompt.IsEmpty ? !hasPrompt : new QuestExpectedText(prompt, choice.PromptIsRegularExpression).Matches(window.Prompt);
            if (!matches)
                return -1;
        }

        if (Resolve(candidate.Quest, choice.ExcelSheet, choice.Answer) is not { IsEmpty: false } answer)
            return -1;
        if (choice.AnswerIsRegularExpression && !QuestTextMatch.HasLiteral(answer.Pattern))
            return -1;
        return IndexOf(window.Entries, new QuestExpectedText(answer, choice.AnswerIsRegularExpression));
    }

    /// <summary>Menu entry naming the step's destination, or null.</summary>
    private QuestAnswer? AnswerTravelList(QuestListWindow window, QuestDialogueContext context)
    {
        if (context.Destination is not { } territory)
            return null;
        var warps = _text.WarpsTo(territory);
        for (var i = 0; i < window.Entries.Count; i++)
        {
            var entry = window.Entries[i];
            if (warps.Any(warp => QuestTextMatch.MatchesText(warp.Question, entry) || QuestTextMatch.MatchesText(warp.Name, entry))
                || NamesIsland(territory, entry))
                return QuestAnswer.Press(i, $"前往“{Short(entry)}”");
        }

        return null;
    }

    // ---------------- yes / no ----------------

    public QuestAnswer AnswerYesNo(string? prompt, QuestDialogueContext context, QuestWindowState state)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(prompt))
            return QuestAnswer.Refuse("确认框没有文字");

        // Melded items are never handed over, whatever the step says.
        if (AddonMatches(AddonHandInMateria, prompt))
            return QuestAnswer.Refuse("要交出的道具镶有魔晶石，没有确认");
        if (IsSkipPrompt(prompt, state))
            return context.Options.SkipCutscenes ? QuestAnswer.Press(0, "跳过过场动画") : QuestAnswer.Refuse("设置为不跳过过场动画");
        if (AddonMatches(AddonBuy, prompt))
            return state.PurchasePending ? QuestAnswer.Press(0, "确认购买") : QuestAnswer.Refuse("这次购买不是任务步骤发起的");
        if (AddonMatches(AddonSealExchange, prompt))
        {
            if (state.ExchangeOrder is not { } order)
                return QuestAnswer.Refuse("这次军票兑换不是任务步骤发起的");
            return order.Matches(prompt)
                ? QuestAnswer.Press(0, $"确认兑换{order.ItemName}")
                : QuestAnswer.Refuse($"军票商店问的不是要买的东西，没有确认：“{Short(prompt)}”");
        }

        if (AddonMatches(AddonNameChocobo, prompt))
        {
            return state.TypedName is { } typed && prompt.Contains($"“{typed}”", StringComparison.Ordinal)
                ? QuestAnswer.Press(0, $"陆行鸟取名“{typed}”")
                : QuestAnswer.Refuse("陆行鸟的名字不是 ruri 填的，请自己确认");
        }

        foreach (var candidate in Choices(context, state, QuestDialogueChoiceType.YesNo).Concat(RegistrationChoices(context, state)))
        {
            var choice = candidate.Choice;
            if (choice.Prompt.IsEmpty || (choice.Target is { } target && target != state.TargetBaseId))
                continue;
            if (Resolve(candidate.Quest, choice.ExcelSheet, choice.Prompt) is not { IsEmpty: false } expected)
                continue;
            if (choice.PromptIsRegularExpression && !QuestTextMatch.HasLiteral(expected.Pattern))
                continue;
            if (!new QuestExpectedText(expected, choice.PromptIsRegularExpression).Matches(prompt))
                continue;
            if (!context.Options.AnswerDialogue)
                return QuestAnswer.Refuse("设置为自己选择对话选项");
            var yes = choice.Yes ?? true;
            return QuestAnswer.Press(yes ? 0 : 1, $"“{Short(prompt)}”选{(yes ? "是" : "否")}");
        }

        if (AddonMatches(AddonLowLevelAccept, prompt))
            return state.AcceptPending ? QuestAnswer.Press(0, "确认接受任务") : Unmatched(prompt);
        if (AddonMatches(AddonHandInHighQuality, prompt))
        {
            if (!state.HighQualityOffered)
                return QuestAnswer.Refuse("ruri 没有放入优质道具，却要求确认交易优质道具");
            return context.Options.AllowHighQuality || context.NeedsHighQuality
                ? QuestAnswer.Press(0, "确认交出优质道具")
                : QuestAnswer.Refuse("设置为不交出优质道具");
        }

        if (IsSoloDutyPrompt(prompt, context))
        {
            return context.Options.StartSoloDuties
                ? new QuestAnswer(QuestAnswerKind.StartSoloDuty, context.Options.SoloDutyDifficulty ?? 0, "开始任务战斗")
                : QuestAnswer.Refuse("任务战斗需要自己开始");
        }

        // Deliveries at the scrip cap: the player decides what to do with the scrips (4161, 2026-11-24).
        if (prompt.Contains("上限", StringComparison.Ordinal) && prompt.Contains("无法获得全部", StringComparison.Ordinal))
            return QuestAnswer.Refuse($"票据快满了，交了拿不全，先花掉一些再继续（{Short(prompt)}）");
        // The fisher answers this one itself.
        if (prompt.Contains("收为收藏品", StringComparison.Ordinal))
            return QuestAnswer.Refuse(string.Empty);

        return AnswerTravel(prompt, context, state) ?? Unmatched(prompt);
    }

    private const int VeryEasy = 2;

    /// <summary>The window asking for the difficulty of a solo battle: it comes after a wipe, so very easy without a setting.</summary>
    public static QuestAnswer AnswerDifficulty(QuestDialogueContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Step?.Type != QuestStepType.SinglePlayerDuty
            && context.SequenceSteps.All(static step => step.Type != QuestStepType.SinglePlayerDuty))
            return QuestAnswer.Refuse("当前任务步骤不是任务战斗");
        return context.Options.StartSoloDuties
            ? new QuestAnswer(QuestAnswerKind.StartSoloDuty, context.Options.SoloDutyDifficulty ?? VeryEasy, "开始任务战斗")
            : QuestAnswer.Refuse("任务战斗需要自己开始");
    }

    private static IEnumerable<Candidate> RegistrationChoices(QuestDialogueContext context, QuestWindowState state)
    {
        if (context.Step?.Type != QuestStepType.RegisterFreeOrFavoredAetheryte || state.AetheryteSlot == QuestAetheryteSlot.None)
            yield break;
        yield return new Candidate(context.Quest, new QuestDialogueChoice
        {
            Type = QuestDialogueChoiceType.YesNo,
            ExcelSheet = "Addon",
            Prompt = new QuestTextRef(null, state.AetheryteSlot == QuestAetheryteSlot.FreeWithToken ? AddonFreeDestination : AddonFavourite),
            Yes = true,
        }, true);
    }

    private QuestAnswer? AnswerTravel(string prompt, QuestDialogueContext context, QuestWindowState state)
    {
        if (AddonMatches(AddonReturn, prompt))
            return state.ReturnRequested ? QuestAnswer.Press(0, "确认返回") : QuestAnswer.Refuse("“返回”不是任务步骤发起的");
        if (AddonMatches(AddonTicket, prompt))
        {
            var use = context.Options.UseAetheryteTickets;
            return QuestAnswer.Press(use ? 0 : 1, use ? "使用传送券" : "不使用传送券");
        }

        if (context.Destination is not { } territory)
            return null;
        if (state.HousingBlocksOpen && AddonWard.Any(row => AddonMatches(row, prompt)))
            return QuestAnswer.Press(0, "确认前往住宅区");
        if (_text.WarpsTo(territory).Any(warp => QuestTextMatch.MatchesText(warp.Question, prompt) || QuestTextMatch.MatchesText(warp.Name, prompt))
            || NamesIsland(territory, prompt))
            return QuestAnswer.Press(0, $"确认前往（{Short(prompt)}）");
        return null;
    }

    /// <summary>The island's warp row carries no text in the client, so its place name has to be shown.</summary>
    private bool NamesIsland(uint territory, string text)
        => territory == IslandSanctuary
           && _text.TerritoryName(territory) is { Length: > 0 } name
           && QuestTextMatch.Normalize(text).Contains(QuestTextMatch.Normalize(name), StringComparison.Ordinal);

    private bool IsSoloDutyPrompt(string prompt, QuestDialogueContext context)
    {
        if (context.Step?.Type != QuestStepType.SinglePlayerDuty)
            return false;
        if (AddonSoloDuty.Any(row => AddonMatches(row, prompt)))
            return true;
        return _text.QuestSheet(context.Quest) is { } sheet
               && _text.KeysContaining(sheet, SoloDutyKeyPart).Any(text => !text.IsEmpty && new QuestExpectedText(text, false).Matches(prompt));
    }

    // ---------------- quest windows ----------------

    /// <summary>The step's quest whose name is among the texts of an accept or result window, or null.</summary>
    public QuestElementId? QuestNamed(IEnumerable<string> shown, QuestDialogueContext context)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(context);
        var texts = shown.Select(QuestMenuText.Normalize).Where(static text => text.Length > 0).ToArray();
        foreach (var quest in context.Quests)
        {
            if (_text.QuestName(quest) is { Length: > 0 } name && texts.Contains(QuestMenuText.Normalize(name)))
                return quest;
        }

        return null;
    }

    // ---------------- helpers ----------------

    private QuestGameText? Resolve(QuestElementId quest, string? sheet, QuestTextRef reference)
    {
        if ((sheet ?? _text.QuestSheet(quest)) is not { } named)
            return null;
        if (reference.Key is { } key)
            return _text.Key(named, key);
        return reference.RowId is { } row ? _text.Row(named, row) : null;
    }

    private bool AddonMatches(uint row, string? actual)
        => _text.Row("Addon", row) is { IsEmpty: false } text
           && QuestTextMatch.HasLiteral(text.Pattern)
           && new QuestExpectedText(text, true).Matches(actual);

    private bool IsSkipPrompt(string? prompt, QuestWindowState state)
        => state.InCutscene && (AddonMatches(AddonSkipCutscene, prompt) || AddonMatches(AddonSkipMovie, prompt));

    private static int IndexOf(IReadOnlyList<string> entries, QuestExpectedText wanted)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (wanted.Matches(entries[i]))
                return i;
        }

        return -1;
    }

    private static int FindQuest(IReadOnlyList<string> entries, string name)
    {
        // Whole names only: "X" must not pick "X（第二部分）".
        var wanted = QuestMenuText.Normalize(name);
        for (var i = 0; i < entries.Count; i++)
        {
            if (QuestMenuText.Normalize(entries[i]) == wanted)
                return i;
        }

        // Repeatable upgrades show the round after the name: "诚信为本的改良计划[第1次改良]".
        var found = -1;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = QuestMenuText.Normalize(entries[i]);
            if (!entry.StartsWith(wanted, StringComparison.Ordinal) || !(entry[wanted.Length..].TrimStart() is ['[', .., ']']))
                continue;
            if (found >= 0)
                return -1;
            found = i;
        }

        return found;
    }

    private static QuestAnswer Unmatched(string prompt) => QuestAnswer.Refuse($"确认框不是任务步骤的：“{Short(prompt)}”");

    private static QuestAnswer Unmatched(QuestListWindow window, string why)
        => QuestAnswer.Refuse($"{why}（{(string.IsNullOrWhiteSpace(window.Prompt) ? "无提问" : Short(window.Prompt))}：{string.Join(" / ", window.Entries.Select(Short))}）");

    private static string Short(string text)
    {
        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= 60 ? line : line[..60] + "…";
    }
}
