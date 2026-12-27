using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using Ruri.Core.Dailies;
using Ruri.Quests.Dialogue;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Answers game windows from the running quest step: talk, lists, yes/no, accept, hand-in, reward,
/// point menu, shops and exchanges, deliveries, help windows and cutscene skipping. Nothing is pressed while no step is
/// set. A window nothing explains is left alone and named in <see cref="LastRefusal"/>.
/// </summary>
public sealed partial class QuestWindowResponder : IQuestWindows, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan HelpInterval = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan AskedInterval = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan TalkInterval = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan EscapeInterval = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan EscapeDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PendingTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReturnTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PurchaseTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SoloDutyWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PointMenuRetry = TimeSpan.FromSeconds(3);

    /// <summary>Clicks on one talk text: enough for a window that is slow to react.</summary>
    private const int TalkPresses = 40;

    private const int EscapesPerCutscene = 20;
    private const int PurchaseAttempts = 3;
    private const int HandInAttempts = 2;

    /// <summary>Part of no key: opens a sheet and reads none of its texts.</summary>
    private const string NoKey = "\0";

    private static readonly QuestListKind[] Lists =
        [QuestListKind.SelectString, QuestListKind.CutSceneSelectString, QuestListKind.SelectIconString];

    /// <summary>Windows that count as "the step is still talking".</summary>
    private static readonly string[] StepWindows =
    [
        QuestWindowDriver.TalkAddon, QuestWindowDriver.YesNoAddon, QuestWindowDriver.DifficultyAddon, QuestWindowDriver.PointMenuAddon,
        QuestWindowDriver.ShopAddon, QuestWindowDriver.HousingBlockAddon, NpcTradeDriver.RequestAddon,
        QuestJournalDriver.JournalAcceptAddon, QuestJournalDriver.JournalResultAddon, QuestWindowDriver.RewardItemAddon,
        QuestWindowDriver.SealShopAddon, QuestWindowDriver.ItemExchangeAddon, QuestWindowDriver.CurrencyExchangeAddon,
        QuestWindowDriver.ExchangeDialogAddon, QuestWindowDriver.AmountDialogAddon, QuestWindowDriver.CraftworksAddon, QuestWindowDriver.StudiumCraftworksAddon, QuestWindowDriver.InputAddon,
        .. Lists.Select(QuestWindowDriver.AddonName),
    ];

    private readonly IFramework _framework;
    private readonly IAddonLifecycle _lifecycle;
    private readonly IPluginLog _log;
    private readonly QuestWindowDriver _windows;
    private readonly NpcTradeDriver _trade;
    private readonly QuestJournalDriver _journal;
    private readonly IQuestTextSource _text;
    private readonly QuestDialogueMatcher _matcher;
    private readonly WindowPressGuard _guard = new();
    private readonly PointMenuProgress _points = new();
    private readonly ConcurrentDictionary<string, long> _openings = new(StringComparer.Ordinal);
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _sync = new();

    private volatile QuestDialogueContext? _context;
    private volatile string? _refusal;
    private static readonly TimeSpan StrayTime = TimeSpan.FromSeconds(8);
    private string? _stray;
    private DateTimeOffset _straySince;
    private volatile bool _working;
    private Task? _loop;
    private bool _disposed;

    // Framework thread and loop only.
    private QuestDialogueContext? _seen;
    private QuestDialogueContext? _warmed;
    private (string Content, DateTimeOffset At, string Refusal)? _asked;
    private string? _loggedRefusal;
    private DateTimeOffset _acceptPressed;
    private DateTimeOffset _highQualityOffered;
    private DateTimeOffset? _cutsceneSince;
    private DateTimeOffset _escapePressed;
    private int _escapes;
    private (int Owned, DateTimeOffset At)? _purchase;
    private int _purchaseFailures;
    private int _handInFailures;
    private DateTimeOffset? _soloDutySince;
    private DateTimeOffset _helpLookedAt;
    private string? _unsupported;
    private long _returnTicks;

    public QuestWindowResponder(
        IFramework framework,
        IAddonLifecycle lifecycle,
        IPluginLog log,
        QuestWindowDriver windows,
        NpcTradeDriver trade,
        QuestJournalDriver journal,
        IQuestTextSource text)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        _trade = trade ?? throw new ArgumentNullException(nameof(trade));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _matcher = new QuestDialogueMatcher(text);
        _lifecycle.RegisterListener(AddonEvent.PostSetup, StepWindows, OnOpened);
    }

    /// <summary>Settings used by <see cref="SetStep"/>; cutscenes and tickets come from the step.</summary>
    public QuestDialogueOptions Options { get; set; } = new();

    public string? LastRefusal => _refusal;

    public QuestDialogueContext? Context => _context;

    public void SetStep(QuestStepContext? context)
        => SetContext(context is null ? null : QuestDialogueContext.FromStep(context, Options));

    /// <summary>Starts answering for a step; null = answer nothing.</summary>
    public void SetContext(QuestDialogueContext? context)
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _context = context;
            _refusal = null;
            if (context is not null)
                _loop ??= Task.Run(() => RunAsync(_stop.Token));
        }
    }

    /// <summary>Ruri has just used Return: its question may be confirmed.</summary>
    public void NoteReturnUsed() => Interlocked.Exchange(ref _returnTicks, DateTimeOffset.UtcNow.UtcTicks);

    public async Task<bool> IsBusyAsync(CancellationToken ct)
        => _context is not null
           && (_working || (!FrameworkThreadGate.IsShuttingDown(_framework)
               && await _framework.Run(() => StepWindows.Any(_windows.IsReady), ct).ConfigureAwait(false)));

    /// <summary>
    /// For the plugin's unload (framework thread). The loop is not waited for: it needs this thread, and its
    /// token ends it. The token source is left to the loop, so that nothing observes a disposed one.
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _context = null;
        }

        _lifecycle.UnregisterListener(OnOpened);
        _stop.Cancel();
    }

    private void OnOpened(AddonEvent type, AddonArgs args) => CountOpening(args.AddonName);

    private void CountOpening(string addon) => _openings.AddOrUpdate(addon, 1, static (_, count) => count + 1);

    private long Opening(string addon) => _openings.GetValueOrDefault(addon);

    // ---------------- loop ----------------

    private enum Work
    {
        None,
        HandIn,
        AcceptByLabel,
        CompleteByLabel,
        FillCraftworks,
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !FrameworkThreadGate.IsShuttingDown(_framework))
        {
            if (_context is { } context)
            {
                try
                {
                    Warm(context);
                    var work = await _framework.Run(() => Tick(context), ct).ConfigureAwait(false);
                    if (work != Work.None)
                        await DoAsync(work, context, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _working = false;
                    if (_loggedRefusal != ex.Message)
                        _log.Error(ex, "[QuestWindows] Reading the windows failed.");
                    _loggedRefusal = ex.Message;
                    _refusal = "读取游戏窗口出错，详情见日志";
                }
            }

            try
            {
                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Opens the sheets the answers of a step are compared with (loop thread): the first use of a sheet reads it from
    /// the game's files, which would be noticed on the game thread.
    /// </summary>
    private void Warm(QuestDialogueContext context)
    {
        if (ReferenceEquals(_warmed, context))
            return;
        _warmed = context;
        var sheets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var choice in context.SequenceSteps.SelectMany(static step => step.DialogueChoices).Concat(context.ExtraChoices.Select(static extra => extra.Choice)))
        {
            if (choice.ExcelSheet is { } named)
                sheets.Add(named);
        }

        foreach (var quest in context.Quests)
        {
            _ = _text.QuestName(quest);
            if (_text.QuestSheet(quest) is { } own)
                sheets.Add(own);
        }

        foreach (var sheet in sheets.Where(static name => name.Contains('/', StringComparison.Ordinal)))
            _ = _text.KeysContaining(sheet, NoKey);
        if (context.Destination is { } territory)
            _ = _text.WarpsTo(territory);
    }

    private async Task DoAsync(Work work, QuestDialogueContext context, CancellationToken ct)
    {
        _working = true;
        try
        {
            switch (work)
            {
                case Work.HandIn:
                    await HandInAsync(context, ct).ConfigureAwait(false);
                    break;
                case Work.AcceptByLabel:
                    await _journal.AcceptQuestAsync(ct).ConfigureAwait(false);
                    break;
                case Work.CompleteByLabel:
                    await _journal.CompleteQuestAsync(ct).ConfigureAwait(false);
                    break;
                case Work.FillCraftworks:
                    await FillCraftworksAsync(context, ct).ConfigureAwait(false);
                    break;
            }
        }
        finally
        {
            _working = false;
        }
    }

    /// <summary>Looks at the windows once (framework thread) and presses at most one thing.</summary>
    private Work Tick(QuestDialogueContext context)
    {
        // The step may have ended while this was queued.
        if (!ReferenceEquals(context, _context))
            return Work.None;
        if (!ReferenceEquals(_seen, context))
        {
            _seen = context;
            _purchase = null;
            _purchaseFailures = 0;
            _handInFailures = 0;
            _soloDutySince = null;
            _helpLookedAt = default;
            _asked = null;
            ForgetExchanges();
        }

        TrackWindows();
        var now = DateTimeOffset.UtcNow;
        var state = ReadState(context, now);
        TrackCutscene(state, now);
        var refusal = string.Empty;
        var work = Work.None;
        // Most of the time no window is open, and looking each one up again is all this tick would do.
        var answered = _open.Count > 0
            && (Questions(context, state, now, ref refusal)
                || Journals(context, now, ref refusal, ref work)
                || Craftworks(context, now, ref refusal, ref work)
                || Shop(context, now, ref refusal)
                || Exchange(context, now, ref refusal)
                || ChocoboName(context, now, ref refusal)
                || Places(context, state, now, ref refusal));
        if (!answered && !HelpWindows(context, now, ref refusal) && refusal.Length == 0)
            TalkAndCutscene(context, state, now);
        Note(refusal);
        return work;
    }

    /// <summary>The window was there when this tick began.</summary>
    private bool IsOpen(string addon) => _open.Contains(addon);

    private QuestWindowState ReadState(QuestDialogueContext context, DateTimeOffset now) => new()
    {
        TargetBaseId = _windows.TargetBaseId,
        DutyActions = _windows.DutyActions,
        InCutscene = _windows.InCutscene,
        InSoloDuty = _windows.BoundByDuty && context.SequenceSteps.Any(static step => step.Type == QuestStepType.SinglePlayerDuty),
        HousingBlocksOpen = IsOpen(QuestWindowDriver.HousingBlockAddon),
        PurchasePending = _purchase is not null,
        ExchangeOrder = OpenOrder(now),
        TypedName = TypedName(now),
        AcceptPending = now - _acceptPressed < PendingTime,
        HighQualityOffered = now - _highQualityOffered < PendingTime,
        ReturnRequested = now.UtcTicks - Interlocked.Read(ref _returnTicks) < ReturnTime.Ticks,
        AetheryteSlot = context.AetheryteId is { } aetheryte ? _windows.AetheryteSlot(aetheryte) : QuestAetheryteSlot.None,
    };

    private void Note(string refusal)
    {
        if (refusal.Length == 0)
        {
            _refusal = null;
            return;
        }

        _refusal = refusal;
        if (_loggedRefusal == refusal)
            return;
        _loggedRefusal = refusal;
        _log.Information($"[QuestWindows] Not answered ({_context?.Key}): {refusal}");
    }

    // ---------------- questions ----------------

    /// <summary>Yes/no and lists; true when one is open (nothing else is pressed then).</summary>
    private bool Questions(QuestDialogueContext context, QuestWindowState state, DateTimeOffset now, ref string refusal)
    {
        if (IsOpen(QuestWindowDriver.DifficultyAddon))
        {
            var answer = QuestDialogueMatcher.AnswerDifficulty(context);
            if (answer.Kind == QuestAnswerKind.Refuse)
                refusal = answer.Why;
            else
                Press(QuestWindowDriver.DifficultyAddon, string.Empty, answer.Why, now, () => _windows.AnswerDifficulty(answer.Index), ref refusal);
            return true;
        }

        if (IsOpen(QuestWindowDriver.YesNoAddon) && _windows.ReadYesNo() is { } prompt)
        {
            if (IsAskedAgain(QuestWindowDriver.YesNoAddon, prompt, now, ref refusal))
                return true;
            var answer = _matcher.AnswerYesNo(prompt, context, state);
            switch (answer.Kind)
            {
                case QuestAnswerKind.Press:
                    Press(QuestWindowDriver.YesNoAddon, prompt, answer.Why, now, () => _windows.AnswerYesNo(answer.Index == 0), ref refusal);
                    break;
                case QuestAnswerKind.StartSoloDuty:
                    StartSoloDuty(prompt, answer, now, ref refusal);
                    break;
                default:
                    refusal = answer.Why;
                    break;
            }

            Asked(refusal);
            return true;
        }

        _soloDutySince = null;
        foreach (var kind in Lists)
        {
            if (!IsOpen(QuestWindowDriver.AddonName(kind)) || _windows.ReadList(kind) is not { } list)
                continue;
            var content = $"{list.Prompt}\n{string.Join('\n', list.Entries)}";
            if (IsAskedAgain(QuestWindowDriver.AddonName(kind), content, now, ref refusal))
                return true;
            var answer = _matcher.AnswerList(list, context, state);
            if (answer.Kind == QuestAnswerKind.Press)
            {
                Press(QuestWindowDriver.AddonName(kind), content, answer.Why, now, () => _windows.PickList(kind, answer.Index), ref refusal);
            }
            else
            {
                refusal = answer.Why;
            }

            Asked(refusal);
            return true;
        }

        return false;
    }

    /// <summary>
    /// The same question is still there: comparing it with every text again is only worth it now and then. A new
    /// window is always looked at at once.
    /// </summary>
    private bool IsAskedAgain(string addon, string text, DateTimeOffset now, ref string refusal)
    {
        var content = $"{addon}#{Opening(addon)}\n{text}";
        if (_asked is { } asked && asked.Content == content && now - asked.At < AskedInterval)
        {
            refusal = asked.Refusal;
            return true;
        }

        _asked = (content, now, string.Empty);
        return false;
    }

    private void Asked(string refusal)
    {
        if (_asked is { } asked)
            _asked = asked with { Refusal = refusal };
    }

    /// <summary>A difficulty is asked for by command; "yes" (normal) when that did not start the battle.</summary>
    private void StartSoloDuty(string prompt, QuestAnswer answer, DateTimeOffset now, ref string refusal)
    {
        if (answer.Index > 0)
        {
            if (_soloDutySince is null)
            {
                _soloDutySince = now;
                if (QuestWindowDriver.StartSoloBattle(answer.Index))
                {
                    _log.Information($"[QuestWindows] {answer.Why} (difficulty {answer.Index})");
                    return;
                }
            }
            else if (now - _soloDutySince < SoloDutyWait)
            {
                return;
            }
        }

        Press(QuestWindowDriver.YesNoAddon, prompt, answer.Why, now, () => _windows.AnswerYesNo(true), ref refusal);
    }

    // ---------------- accept, hand in, complete ----------------

    private bool Journals(QuestDialogueContext context, DateTimeOffset now, ref string refusal, ref Work work)
    {
        if (IsOpen(QuestJournalDriver.JournalAcceptAddon) && _windows.ReadAccept() is { } accept)
        {
            if (_matcher.QuestNamed(accept, context) is not { } quest)
            {
                refusal = $"要接受的不是当前任务：{string.Join(" / ", accept.Take(3))}";
                return true;
            }

            if (_windows.AcceptEnabled == false)
            {
                refusal = "接受任务的按钮是灰的（职业、等级或任务数不符？）";
                return true;
            }

            var pressed = false;
            if (Press(QuestJournalDriver.JournalAcceptAddon, quest.ToString(), $"接受任务 {quest}", now, () => pressed = _windows.PressAccept(), ref refusal, countAlways: true))
            {
                _acceptPressed = now;
                if (!pressed)
                    work = Work.AcceptByLabel;
            }

            return true;
        }

        if (IsOpen(NpcTradeDriver.RequestAddon))
        {
            if (_handInFailures >= HandInAttempts)
                refusal = "物品放不进上交窗口（数量或品质不够，或者只剩镶有魔晶石的）";
            else if (_guard.MayPress(NpcTradeDriver.RequestAddon, Opening(NpcTradeDriver.RequestAddon), string.Empty, now, PendingTime))
                work = Work.HandIn;
            return true;
        }

        // It opens over the result window.
        if (IsOpen(QuestWindowDriver.RewardItemAddon) && _windows.RewardItems() is { Count: > 0 } offered)
        {
            ChooseReward(_windows.ReadResult() ?? [], offered, context, now, ref refusal);
            return true;
        }

        if (IsOpen(QuestJournalDriver.JournalResultAddon) && _windows.ReadResult() is { } result)
        {
            Complete(result, context, now, ref refusal, ref work);
            return true;
        }

        return false;
    }

    /// <summary>The quest a result window is of: by its name, else the step's own when the game says it is ready.</summary>
    private QuestElementId? ResultOf(IReadOnlyList<string> shown, QuestDialogueContext context)
        => _matcher.QuestNamed(shown, context)
           ?? (context.Step?.Type == QuestStepType.CompleteQuest && context.Quest.QuestRowId is { } own
               && _windows.QuestSequence(own) == byte.MaxValue
               ? context.Quest
               : null);

    /// <summary>The window that asks for one reward: marks the chosen one, then completes.</summary>
    private void ChooseReward(
        IReadOnlyList<string> shown, IReadOnlyList<uint> offered, QuestDialogueContext context, DateTimeOffset now, ref string refusal)
    {
        if (ResultOf(shown, context) is not { QuestRowId: { } row } quest)
        {
            refusal = $"要选奖励的不是当前任务：{string.Join(" / ", shown.Take(3))}";
            return;
        }

        var name = QuestWindowDriver.RewardItemAddon;
        if (_windows.RewardCompleteEnabled())
        {
            Press(name, "complete", $"完成任务 {quest} 并领取奖励", now, () => _windows.PressRewardComplete(), ref refusal, countAlways: true);
            return;
        }

        var index = QuestRewardChoice.ChooseOffered(offered, _windows.OptionalRewards(row));
        if (index < 0)
        {
            refusal = "认不出可以选的任务奖励，请自己选一个";
            return;
        }

        Press(name, $"reward {index}", $"选择任务奖励「{_windows.ItemName(offered[index] % 1_000_000)}」", now,
            () => _windows.PickRewardItem(index), ref refusal, countAlways: true);
        if (refusal.Length > 0)
            refusal = "没能选择任务奖励，请自己选一个";
    }

    private void Complete(IReadOnlyList<string> shown, QuestDialogueContext context, DateTimeOffset now, ref string refusal, ref Work work)
    {
        if (ResultOf(shown, context) is not { } known)
        {
            refusal = $"要完成的不是当前任务：{string.Join(" / ", shown.Take(3))}";
            return;
        }

        var rewards = known.QuestRowId is { } row ? _windows.OptionalRewards(row) : [];
        var choice = QuestRewardChoice.Choose(rewards);
        var opening = Opening(QuestJournalDriver.JournalResultAddon);
        var name = QuestJournalDriver.JournalResultAddon;
        if (choice >= 0 && _windows.CompleteEnabled == false)
        {
            var reward = rewards[choice];
            var content = $"reward {reward.ItemId}";
            if (!_guard.IsExhausted(name, opening, content, 2))
            {
                if (!_guard.MayPress(name, opening, content, now, presses: 2))
                    return;
                var clicked = _windows.ClickReward(reward.ItemId, reward.HighQuality);
                _guard.Pressed(name, opening, content, now);
                _log.Information($"[QuestWindows] Reward {reward.ItemId} of {known}: icon {(clicked ? "clicked" : "not clickable")}");
                return;
            }

            // The icon could not be chosen; the window's own callback carries the item.
            if (!_guard.MayPress(name, opening, content, now, presses: 3))
            {
                if (_guard.IsExhausted(name, opening, content, 3))
                    refusal = "没能选择任务奖励，请自己选一个";
                return;
            }

            _windows.CompleteWithReward(reward.ItemId, reward.HighQuality);
            _guard.Pressed(name, opening, content, now);
            _log.Information($"[QuestWindows] Completed {known} with reward {reward.ItemId} by callback.");
            return;
        }

        if (_windows.CompleteEnabled == false)
        {
            refusal = "完成任务的按钮是灰的（背包满了？）";
            return;
        }

        var pressed = false;
        if (Press(name, "complete", $"完成任务 {known}", now, () => pressed = _windows.PressComplete(), ref refusal, countAlways: true) && !pressed)
            work = Work.CompleteByLabel;
    }

    private async Task HandInAsync(QuestDialogueContext context, CancellationToken ct)
    {
        var attempts = QuestHandInPlan.Attempts(context.NeedsHighQuality, context.Options.AllowHighQuality);
        var slots = await _trade.RequestSlotCountAsync(ct).ConfigureAwait(false);
        var filled = 0;
        var highQuality = false;
        for (var slot = 0; slot < slots; slot++)
        {
            if (await FillSlotAsync(slot, attempts, context, ct).ConfigureAwait(false) is not { } taken)
                break;
            filled++;
            highQuality |= QuestHandInPlan.MayBeHighQuality(taken);
        }

        for (var i = 0; i < 10 && slots > 0 && filled == slots; i++)
        {
            if (!ReferenceEquals(context, _context))
                return;
            if (highQuality)
                _highQualityOffered = DateTimeOffset.UtcNow;
            if (await _trade.HandOverAsync(ct).ConfigureAwait(false))
            {
                _guard.Pressed(NpcTradeDriver.RequestAddon, Opening(NpcTradeDriver.RequestAddon), string.Empty, DateTimeOffset.UtcNow);
                _log.Information($"[QuestWindows] Handed over {filled} slot(s) ({context.Key}).");
                return;
            }

            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        _handInFailures++;
        _log.Warning($"[QuestWindows] Hand-in filled {filled} of {slots} slot(s) ({context.Key}).");
    }

    /// <summary>Puts an item into a slot; the choice that was taken, or null.</summary>
    private async Task<HandInChoice?> FillSlotAsync(int slot, IReadOnlyList<HandInChoice> choices, QuestDialogueContext context, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!ReferenceEquals(context, _context) || !await _trade.OpenRequestSlotAsync(slot, ct).ConfigureAwait(false))
                return null;
            await Task.Delay(400, ct).ConfigureAwait(false);
            foreach (var choice in choices)
            {
                if (!await _trade.PickCandidateAsync(choice, ct).ConfigureAwait(false))
                    continue;
                await Task.Delay(400, ct).ConfigureAwait(false);
                return choice;
            }

            // A list that is open but has nothing allowed will not change.
            if (await _trade.IsVisibleAsync("ContextIconMenu", ct).ConfigureAwait(false))
                return null;
        }

        return null;
    }

    // ---------------- shop ----------------

    private bool Shop(QuestDialogueContext context, DateTimeOffset now, ref string refusal)
    {
        if (!IsOpen(QuestWindowDriver.ShopAddon))
            return false;
        if (context.Step is not { Type: QuestStepType.PurchaseItem, ItemId: { } itemId } step)
        {
            refusal = "商店打开着，但当前步骤不买东西";
            return true;
        }

        var wanted = step.ItemCount ?? 1;
        if (_purchase is { } pending)
        {
            if (_windows.Owned(itemId) != pending.Owned)
            {
                _purchase = null;
                _purchaseFailures = 0;
            }
            else if (now - pending.At < PurchaseTime)
            {
                return true;
            }
            else
            {
                _purchase = null;
                _purchaseFailures++;
            }
        }

        if (_purchaseFailures >= PurchaseAttempts)
        {
            refusal = "在商店下单后没有买到，请自己购买";
            return true;
        }

        if (_windows.FindInShop(itemId) is not { } row)
        {
            refusal = $"商店里没有「{_windows.ItemName(itemId)}」";
            return true;
        }

        var shop = _windows.ShopState(itemId, wanted, row.UnitPrice);
        var (count, problem) = QuestShopPlan.Next(shop);
        if (problem is not null)
        {
            refusal = problem;
        }
        else if (count > 0)
        {
            if (_windows.Buy(itemId, count))
            {
                _purchase = (shop.Owned, now);
                _log.Information($"[QuestWindows] Buying {itemId} x{count} at {row.UnitPrice} ({context.Key}).");
            }
        }
        else
        {
            Press(QuestWindowDriver.ShopAddon, "close", "已买够，关闭商店", now, _windows.CloseShop, ref refusal);
        }

        return true;
    }

    // ---------------- other windows ----------------

    /// <summary>Windows that ask for a place.</summary>
    private bool Places(QuestDialogueContext context, QuestWindowState state, DateTimeOffset now, ref string refusal)
    {
        if (IsOpen(QuestWindowDriver.PointMenuAddon))
        {
            var opening = Opening(QuestWindowDriver.PointMenuAddon);
            if (_points.Choice(context, opening) is not { } choice)
            {
                refusal = "没有记录这里要点哪个位置，请自己选择";
                return true;
            }

            if (Press(QuestWindowDriver.PointMenuAddon, choice.ToString(), $"选择位置 {choice}", now, () => _windows.PickPoint(choice), ref refusal, retry: PointMenuRetry))
                _points.Sent(opening);
            return true;
        }

        if (state.HousingBlocksOpen)
        {
            if (context.Destination is null)
                refusal = "住宅区列表打开着，但当前步骤不换地图";
            else
                Press(QuestWindowDriver.HousingBlockAddon, string.Empty, "选择住宅区", now, _windows.ConfirmHousingBlock, ref refusal);
            return true;
        }

        return false;
    }

    /// <summary>Help, tutorial and minigame windows; they are looked for less often, as nothing depends on the moment.</summary>
    private bool HelpWindows(QuestDialogueContext context, DateTimeOffset now, ref string refusal)
    {
        if (now - _helpLookedAt < HelpInterval)
        {
            if (_unsupported is { } still)
                refusal = still;
            return _unsupported is not null;
        }

        _helpLookedAt = now;
        _unsupported = null;
        if (context.Options.CloseHelpWindows)
        {
            ushort? quest = context.Quest.Kind == QuestElementKind.Quest ? context.Quest.Value : null;
            foreach (var window in QuestHelpWindows.Closable)
            {
                if (!window.Applies(quest))
                    continue;
                if (!_windows.IsReady(window.Addon))
                {
                    // Otherwise the presses of all its openings would be counted together.
                    _guard.Forget(window.Addon);
                    continue;
                }

                // These may stay for good (a guide the player opened); they never hold the step up.
                var ignored = string.Empty;
                if (Press(window.Addon, string.Empty, $"关闭 {window.Addon}", now, () => _windows.CloseHelp(window), ref ignored))
                    return true;
            }
        }

        foreach (var (addon, why) in QuestHelpWindows.Unsupported)
        {
            if (!_windows.IsReady(addon))
                continue;
            refusal = _unsupported = why;
            return true;
        }

        // A window nothing here knows keeps the character occupied: say which, instead of waiting for it.
        var stray = _open.Count == 0 ? _windows.StrayWindow() : null;
        if (stray is null || stray != _stray)
        {
            _stray = stray;
            _straySince = now;
            return false;
        }

        if (now - _straySince < StrayTime)
            return false;
        refusal = _unsupported = $"有不认识的窗口开着（{stray}），请关掉它";
        return true;
    }

    private void TalkAndCutscene(QuestDialogueContext context, QuestWindowState state, DateTimeOffset now)
    {
        var mayTalk = context.Options.AdvanceTalk && (!state.InCutscene || context.Options.SkipCutscenes);
        if (mayTalk && IsOpen(QuestWindowDriver.TalkAddon) && _windows.ReadTalk() is { } text)
        {
            var ignored = string.Empty;
            Press(QuestWindowDriver.TalkAddon, text, null, now, _windows.AdvanceTalk, ref ignored, retry: TalkInterval, presses: TalkPresses);
            return;
        }

        if (!state.InCutscene || !context.Options.SkipCutscenes || _cutsceneSince is not { } since
            || now - since < EscapeDelay || now - _escapePressed < EscapeInterval || _escapes >= EscapesPerCutscene)
            return;
        if (_windows.PressEscapeInCutscene())
        {
            _escapePressed = now;
            _escapes++;
        }
    }

    /// <summary>Windows that stay loaded (talk) open again without being set up again.</summary>
    private void TrackWindows()
    {
        foreach (var addon in StepWindows)
        {
            if (!_windows.IsReady(addon))
            {
                if (_open.Remove(addon))
                    _guard.Forget(addon);
            }
            else if (_open.Add(addon))
            {
                CountOpening(addon);
            }
        }
    }

    private void TrackCutscene(QuestWindowState state, DateTimeOffset now)
    {
        if (!state.InCutscene)
        {
            _cutsceneSince = null;
            _escapes = 0;
        }
        else
        {
            _cutsceneSince ??= now;
        }
    }

    /// <summary>Presses once per window content; true when it was pressed now.</summary>
    private bool Press(string addon, string content, string? what, DateTimeOffset now, Func<bool> press, ref string refusal,
        TimeSpan? retry = null, int presses = WindowPressGuard.DefaultPresses, bool countAlways = false)
    {
        var opening = Opening(addon);
        if (!_guard.MayPress(addon, opening, content, now, retry, presses))
        {
            if (_guard.IsExhausted(addon, opening, content, presses))
                refusal = $"{QuestWindowNames.Of(addon)}点了 {presses} 次没有反应";
            return false;
        }

        if (!press() && !countAlways)
            return false;
        _guard.Pressed(addon, opening, content, now);
        if (what is not null)
            _log.Information($"[QuestWindows] {addon}: {what} ({_context?.Key})");
        return true;
    }
}
