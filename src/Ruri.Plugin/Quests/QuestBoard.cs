using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using Ruri.Adapters.Dalamud.Quests;
using Ruri.Core.Models;
using Ruri.Core.Quests;
using Ruri.ProgressionRuns;
using Ruri.Quests.Combat;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Offers;
using Ruri.Ui.Host;
using QuestSheet = Lumina.Excel.Sheets.Quest;

namespace Ruri.QuestRuns;

/// <summary>The quest engine for the 任务 page and other modules: search index, game state, run list.</summary>
internal sealed class QuestBoard : IQuestBoard
{
    /// <summary>Game checks asked for at once, so that one read does not fill a frame.</summary>
    private const int ReadBatch = 8;

    private readonly QuestEngineHost _engine;
    private readonly ProgressionHub _hub;
    private readonly PluginConfiguration _settings;
    private readonly Lazy<Task<QuestSearchIndex>> _index;
    private volatile string _lastMessage = string.Empty;

    public QuestBoard(QuestEngineHost engine, ProgressionHub hub, PluginConfiguration settings)
    {
        _engine = engine;
        _hub = hub;
        _settings = settings;
        _index = new Lazy<Task<QuestSearchIndex>>(() => Task.Run(BuildIndexAsync));
    }

    public QuestRunList RunList { get; } = new();

    public QuestSearchIndex? Index => _index.Value.IsCompletedSuccessfully ? _index.Value.Result : null;

    public string? IndexError => _index.IsValueCreated && _index.Value.IsFaulted
        ? _engine.Paths.Error ?? $"读取任务数据失败：{_index.Value.Exception?.GetBaseException().Message}"
        : null;

    public QuestProgressView? Progress => _engine.Status is { } status
        ? new(status.QuestName, status.Sequence, status.StepIndex + 1, status.StepCount, QuestStepTexts.Of(status.Type))
        : null;

    public string LastMessage => _lastMessage;

    public static QuestCombatModuleKind ModuleOf(QuestCombatPlugin plugin) => plugin switch
    {
        QuestCombatPlugin.None => QuestCombatModuleKind.None,
        QuestCombatPlugin.PromeRotation => QuestCombatModuleKind.PromeRotation,
        QuestCombatPlugin.RotationSolver => QuestCombatModuleKind.RotationSolver,
        QuestCombatPlugin.BossMod => QuestCombatModuleKind.BossMod,
        QuestCombatPlugin.Wrath => QuestCombatModuleKind.WrathCombo,
        QuestCombatPlugin.AEAssist => QuestCombatModuleKind.AEAssist,
        _ => QuestCombatModuleKind.Automatic,
    };

    public async Task<IReadOnlyDictionary<uint, QuestCondition>> ReadConditionsAsync(IReadOnlyList<uint> quests, CancellationToken cancellationToken)
    {
        var game = await _engine.ReadsAsync().ConfigureAwait(false);
        var result = new Dictionary<uint, QuestCondition>();
        foreach (var batch in quests.Distinct().Chunk(ReadBatch))
        {
            var read = await Task.WhenAll(batch.Select(quest => ReadConditionAsync(game, quest, cancellationToken))).ConfigureAwait(false);
            for (var i = 0; i < batch.Length; i++)
                result[batch[i]] = read[i];
        }

        return result;
    }

    public async Task<IReadOnlyList<(QuestListing Quest, byte Sequence)>> ReadJournalAsync(CancellationToken cancellationToken)
    {
        var index = await _index.Value.ConfigureAwait(false);
        var accepted = await _engine.Framework.Run(ReadAccepted, cancellationToken).ConfigureAwait(false);
        return accepted
            .Select(entry => (Quest: index.Get(entry.Quest), entry.Sequence))
            .Where(static entry => entry.Quest is not null)
            .Select(static entry => (entry.Quest!, entry.Sequence))
            .ToArray();
    }

    public async Task<QuestChainPlan> PlanChainAsync(uint quest, CancellationToken cancellationToken)
    {
        var plan = await _hub.PlanQuestChainAsync(quest, includeTarget: true, cancellationToken).ConfigureAwait(false);
        var catalog = await _hub.QuestCatalogAsync().ConfigureAwait(false);
        return QuestGrandCompany.Choose(plan, _settings.QuestGrandCompany, quest, catalog.Requirement);
    }

    public Task<string> RunAsync(CancellationToken cancellationToken, uint? only = null)
        => RunList.RunAsync(RunQuestAsync, _settings.QuestListGoOn, cancellationToken, only);

    private async Task<QuestRunVerdict> RunQuestAsync(QuestRunEntry entry, CancellationToken cancellationToken)
    {
        Report($"任务「{entry.Name}」：开始");
        await _hub.PrepareForQuestAsync(cancellationToken).ConfigureAwait(false);
        var result = await _engine.RunAsync(entry.QuestId, Report, cancellationToken).ConfigureAwait(false);
        if (result is not null)
            Report(result.Detail);
        return Verdict(result, entry.Name);
    }

    private static QuestRunVerdict Verdict(QuestRunResult? result, string name)
    {
        if (result is null)
            return new(QuestRunState.Failed, "ruri 没有这个任务的路径");
        var state = result.Success ? QuestRunState.Done : result.Outcome is QuestRunOutcome.NeedsPlayer ? QuestRunState.NeedsPlayer : QuestRunState.Failed;
        // The list shows the name and that the player is needed already.
        var prefix = $"「{name}」";
        var detail = result.Detail.StartsWith(prefix, StringComparison.Ordinal) ? result.Detail[prefix.Length..] : result.Detail;
        return new(state, state is QuestRunState.NeedsPlayer ? detail.Replace("要你来：", "：", StringComparison.Ordinal) : detail);
    }

    private void Report(string message)
    {
        _lastMessage = message;
        _hub.Report(message);
    }

    private static async Task<QuestCondition> ReadConditionAsync(IQuestGame game, uint row, CancellationToken cancellationToken)
    {
        if (QuestElementId.FromQuestRow(row) is not { } quest)
            return new(QuestPlayState.Unknown, "任务编号不对");
        try
        {
            var progress = await game.ProgressAsync(quest, cancellationToken).ConfigureAwait(false);
            var why = progress.Accepted ? null : await game.WhyNotAcceptableAsync(quest, cancellationToken).ConfigureAwait(false);
            return QuestCondition.Of(progress.Accepted, progress.Sequence, progress.Completed, why);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new(QuestPlayState.Unknown, ex.Message);
        }
    }

    /// <summary>Normal quests and dailies of the journal. Framework thread.</summary>
    private static unsafe IReadOnlyList<(uint Quest, byte Sequence)> ReadAccepted()
    {
        var manager = QuestManager.Instance();
        if (manager == null)
            return [];
        var result = new List<(uint, byte)>();
        foreach (var quest in manager->NormalQuests)
        {
            if (quest.QuestId != 0)
                result.Add((quest.QuestId, quest.Sequence));
        }

        foreach (var quest in manager->DailyQuests)
        {
            if (quest.QuestId != 0 && manager->IsQuestAccepted(quest.QuestId))
                result.Add((quest.QuestId, QuestManager.GetQuestSequence(quest.QuestId)));
        }

        return result;
    }

    private async Task<QuestSearchIndex> BuildIndexAsync()
    {
        var library = await _engine.Paths.GetAsync().ConfigureAwait(false);
        var sheets = _engine.Sheets;
        var offers = QuestOfferBook.Load();
        var rows = _engine.Data.Excel.GetSheet<QuestSheet>();
        var quests = new List<QuestListing>();
        foreach (var path in library.Quests)
        {
            // Other kinds of paths (deliveries, daily groups) are not quests one can run by themselves.
            if (path.Disabled || path.Id.QuestRowId is not { } rowId || offers.Removed.Contains(path.Id.Value)
                || sheets.Offer(path.Id.Value) is not { } offer || rows.GetRowOrDefault(rowId) is not { } row)
                continue;
            var jobs = offer.Classes.Count == 0 ? "任意职业" : row.ClassJobCategory0.ValueNullable?.Name.ExtractText() ?? string.Empty;
            quests.Add(new QuestListing(
                rowId, sheets.NameOf(path.Id), offers.Complete(offer).Level, jobs, row.JournalGenre.ValueNullable?.Name.ExtractText() ?? string.Empty));
        }

        var index = new QuestSearchIndex(quests);
        RestoreList(index);
        _engine.Log.Information($"[Quest] {index.Count} quests with a path in this client.");
        return index;
    }

    /// <summary>The list of the last session, in front of whatever was added meanwhile.</summary>
    private void RestoreList(QuestSearchIndex index)
    {
        foreach (var quest in _settings.QuestListIds.ToArray().Reverse())
        {
            if (index.Get(quest) is { } listing && RunList.Entries.All(entry => entry.QuestId != listing.QuestId))
                RunList.AddFirst(listing.QuestId, listing.Name);
        }
    }
}
