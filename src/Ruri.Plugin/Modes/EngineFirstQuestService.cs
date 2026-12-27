using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Modes;

/// <summary>
/// Quest chains by ruri's own engine behind the interface of the Questionable bridge. Quests ruri has no path for, and
/// ones its engine fails at, go to Questionable when that is loaded; from then on Questionable has the chain. A quest
/// that needs the player, or cannot be accepted, ends the chain with the reason.
/// </summary>
internal sealed class EngineFirstQuestService : IQuestAutomationService
{
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);

    private readonly IQuestAutomationService _questionable;
    private readonly Func<uint, Task<bool>> _hasPath;
    private readonly Func<uint, Action<string>, CancellationToken, Task<QuestRunResult?>> _run;
    private readonly Lock _sync = new();
    private CancellationTokenSource? _stop;
    private Task _chain = Task.CompletedTask;
    private bool _started;
    private bool _handedOver;
    private string? _current;
    private string? _detail;

    /// <param name="hasPath">Whether the engine has a path (quest sheet row).</param>
    /// <param name="run">Runs one quest to its end; null when there is no path.</param>
    public EngineFirstQuestService(
        IQuestAutomationService questionable,
        Func<uint, Task<bool>> hasPath,
        Func<uint, Action<string>, CancellationToken, Task<QuestRunResult?>> run)
    {
        _questionable = questionable ?? throw new ArgumentNullException(nameof(questionable));
        _hasPath = hasPath ?? throw new ArgumentNullException(nameof(hasPath));
        _run = run ?? throw new ArgumentNullException(nameof(run));
    }

    public QuestAutomationStatus GetStatus()
    {
        lock (_sync)
        {
            if (_started && !_chain.IsCompleted)
                return new QuestAutomationStatus(true, true, _current, _detail);
            if (_started && !_handedOver)
                return new QuestAutomationStatus(true, false, _current, _detail);
        }

        var status = _questionable.GetStatus();
        // Ruri can start a quest without Questionable; once Questionable has the chain, its absence counts.
        return status.Available || IsHandedOver ? status : new QuestAutomationStatus(true, false, null);
    }

    public async Task<AutomationResult> BeginQuestAsync(string questId, CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        if (RowOf(questId) is { } row && await _hasPath(row).ConfigureAwait(false))
            return Start(questId.Trim(), (chain, ct) => ChainAsync(chain, ct), cancellationToken);
        return await HandOverAsync(
            () => _questionable.BeginQuestAsync(questId, cancellationToken), $"ruri 没有任务 {questId} 的路径").ConfigureAwait(false);
    }

    public async Task<AutomationResult> BeginPriorityAsync(string encodedPriority, CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        var quests = DecodePriority(encodedPriority);
        var known = false;
        foreach (var quest in quests)
            known |= RowOf(quest) is { } row && await _hasPath(row).ConfigureAwait(false);
        if (known)
            return Start(quests[0], (_, ct) => ListAsync(quests, encodedPriority, ct), cancellationToken);
        return await HandOverAsync(
            () => _questionable.BeginPriorityAsync(encodedPriority, cancellationToken),
            quests.Count == 0 ? "读不懂任务优先级数据" : "ruri 没有优先级里任何任务的路径").ConfigureAwait(false);
    }

    public Task<AutomationResult> StartQuestAsync(string questId, bool single = false, CancellationToken cancellationToken = default)
        => _questionable.StartQuestAsync(questId, single, cancellationToken);

    public Task<AutomationResult> ImportPriorityAsync(string encodedPriority, CancellationToken cancellationToken = default)
        => _questionable.ImportPriorityAsync(encodedPriority, cancellationToken);

    public async Task<AutomationResult> StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? stop;
        Task chain;
        lock (_sync)
        {
            stop = _stop;
            chain = _chain;
            _stop = null;
        }

        if (stop is not null)
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await chain.WaitAsync(StopLimit, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return AutomationResult.Indeterminate("任务引擎还在停下来。");
            }

            stop.Dispose();
        }

        // Only what this service handed over: the player's own Questionable run is not touched.
        var handedOver = IsHandedOver;
        lock (_sync)
        {
            _started = _handedOver = false;
            _current = _detail = null;
        }

        return handedOver
            ? await _questionable.StopAsync(cancellationToken).ConfigureAwait(false)
            : AutomationResult.Completed("任务引擎已停止。");
    }

    /// <summary>Quest ids of an exported priority list, in order; empty when it is not one.</summary>
    internal static IReadOnlyList<string> DecodePriority(string? encoded)
    {
        var text = encoded?.Trim() ?? string.Empty;
        // "qst:", a kind, ":" and the ids joined by ";" in base 64.
        var data = text.StartsWith("qst:", StringComparison.Ordinal) ? text[(text.LastIndexOf(':') + 1)..] : string.Empty;
        var buffer = new byte[data.Length];
        if (data.Length == 0 || !Convert.TryFromBase64String(data, buffer, out var length))
            return [];
        return Encoding.UTF8.GetString(buffer, 0, length)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private bool IsHandedOver
    {
        get
        {
            lock (_sync)
                return _handedOver;
        }
    }

    private AutomationResult Start(string first, Func<string, CancellationToken, Task> chain, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var stop = _stop = new CancellationTokenSource();
            _started = true;
            _handedOver = false;
            _current = first;
            _detail = null;
            _chain = Task.Run(() => GuardAsync(chain, first, stop.Token), CancellationToken.None);
        }

        return AutomationResult.Completed("任务引擎已开始运行。");
    }

    private async Task GuardAsync(Func<string, CancellationToken, Task> chain, string first, CancellationToken cancellationToken)
    {
        try
        {
            await chain(first, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetDetail("已停止");
        }
        catch (Exception ex)
        {
            SetDetail($"任务引擎出错：{ex.Message}");
        }
    }

    /// <summary>A quest and the ones its hand-ins name as the next.</summary>
    private async Task ChainAsync(string first, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var quest = first; seen.Add(quest);)
        {
            var result = await RunAsync(quest, cancellationToken).ConfigureAwait(false);
            if (result is null or { Outcome: QuestRunOutcome.Failed })
            {
                await ContinueWithQuestionableAsync(() => _questionable.BeginQuestAsync(quest, cancellationToken)).ConfigureAwait(false);
                return;
            }

            if (!result.Success || result.Next is not { Kind: QuestElementKind.Quest } next)
                return;
            quest = next.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The quests of a list; ones that cannot be accepted yet are tried again after the others.</summary>
    private async Task ListAsync(IReadOnlyList<string> quests, string encoded, CancellationToken cancellationToken)
    {
        var open = quests.Distinct(StringComparer.Ordinal).ToList();
        var foreign = false;
        for (var progress = true; progress && open.Count > 0;)
        {
            progress = false;
            foreach (var quest in open.ToArray())
            {
                var result = await RunAsync(quest, cancellationToken).ConfigureAwait(false);
                foreign |= result is null;
                if (result is null or { Outcome: QuestRunOutcome.Blocked })
                    continue;
                if (result.Outcome is QuestRunOutcome.Failed)
                {
                    await ContinueWithQuestionableAsync(() => _questionable.BeginPriorityAsync(encoded, cancellationToken)).ConfigureAwait(false);
                    return;
                }

                if (!result.Success)
                    return;
                open.Remove(quest);
                progress |= result.Outcome is not QuestRunOutcome.AlreadyDone;
            }
        }

        if (foreign)
            await ContinueWithQuestionableAsync(() => _questionable.BeginPriorityAsync(encoded, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<QuestRunResult?> RunAsync(string quest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _current = quest;
            _detail = null;
        }

        var result = RowOf(quest) is { } row ? await _run(row, Report, cancellationToken).ConfigureAwait(false) : null;
        SetDetail(result is null ? $"ruri 没有任务 {quest} 的路径" : result.Detail);
        return result;
    }

    /// <summary>The reason stays the engine's when Questionable is not there.</summary>
    private async Task ContinueWithQuestionableAsync(Func<Task<AutomationResult>> begin)
    {
        if (!_questionable.GetStatus().Available)
            return;
        Report("改由 Questionable 继续");
        var result = await begin().ConfigureAwait(false);
        if (result.Disposition != AutomationDisposition.Completed)
        {
            SetDetail($"{Detail}；Questionable 也没有接手：{result.Detail}");
            return;
        }

        lock (_sync)
            _handedOver = true;
    }

    /// <summary>Questionable from the start.</summary>
    private async Task<AutomationResult> HandOverAsync(Func<Task<AutomationResult>> begin, string why)
    {
        if (!_questionable.GetStatus().Available)
            return AutomationResult.Rejected($"{why}，Questionable 也没装或没启用。");
        var result = await begin().ConfigureAwait(false);
        if (result.Disposition == AutomationDisposition.Completed)
        {
            lock (_sync)
                _handedOver = true;
        }

        return result;
    }

    private string? Detail
    {
        get
        {
            lock (_sync)
                return _detail;
        }
    }

    private void SetDetail(string detail)
    {
        lock (_sync)
            _detail = detail;
    }

    private static void Report(string message) => OperationProgress.Report($"练级：{message}");

    /// <summary>Quest sheet row of an ordinary quest's id.</summary>
    private static uint? RowOf(string? questId)
        => ushort.TryParse(questId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0
            ? QuestElementId.QuestRowOffset + id
            : null;
}
