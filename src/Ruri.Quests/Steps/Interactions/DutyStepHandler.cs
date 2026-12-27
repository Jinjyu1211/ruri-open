using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>Ways to enter a duty; the names and values are the duty runner's own.</summary>
public enum QuestDutyMode
{
    Support = 1,
    Trust = 2,
    Squadron = 4,

    /// <summary>Unrestricted party.</summary>
    Regular = 8,
    Trial = 16,
    Raid = 32,
    Variant = 64,
    NoviceHall = 128,
}

/// <summary>A duty of the client.</summary>
/// <param name="Id">ContentFinderCondition row.</param>
/// <param name="ItemLevel">Required average item level.</param>
/// <param name="LevelSync">Level the player is synced to.</param>
public sealed record QuestDutyInfo(uint Id, string Name, uint Territory, int ItemLevel, int LevelSync, bool IsTrial);

/// <summary>Duties, and the plugin that runs them.</summary>
public interface IQuestDuty
{
    Task<QuestDutyInfo?> FindAsync(uint dutyId, CancellationToken ct);

    /// <summary>Solo duty of a quest.</summary>
    Task<QuestDutyInfo?> FindSoloAsync(QuestElementId quest, int index, CancellationToken ct);

    /// <summary>Duty the player is in, 0 = none.</summary>
    Task<uint> CurrentAsync(CancellationToken ct);

    Task<int> PlayerItemLevelAsync(CancellationToken ct);

    /// <summary>The runner is loaded and knows the duty.</summary>
    Task<bool> CanRunAsync(QuestDutyInfo duty, CancellationToken ct);

    /// <summary>Null on success, otherwise why not.</summary>
    Task<string?> StartAsync(QuestDutyInfo duty, QuestDutyMode mode, CancellationToken ct);

    Task<bool> IsRunningAsync(CancellationToken ct);

    /// <summary>Stops a run ruri started and gives back changed settings. Safe to call when nothing runs.</summary>
    Task StopAsync();

    /// <summary>Opens the duty finder at the duty for the player.</summary>
    Task<bool> OpenFinderAsync(uint dutyId, CancellationToken ct);
}

/// <summary>Pure decisions about duties.</summary>
public static class QuestDutyRules
{
    private const int UnrestrictedLevels = 20;
    private const int UnrestrictedItemLevels = 200;

    /// <summary>The player or the data allows the duty to be run for them.</summary>
    public static bool IsAllowed(QuestDutyOptions options, QuestInteractionSettings settings) =>
        settings.RunDuties && !settings.BlockedDuties.Contains(options.ContentFinderConditionId)
        && (options.Enabled is true || settings.AllowedDuties.Contains(options.ContentFinderConditionId));

    /// <summary>The player lets solo duties be played, and this one.</summary>
    public static bool MayRunSolo(uint dutyId, QuestInteractionSettings settings) =>
        settings.RunSoloDuties && !settings.BlockedDuties.Contains(dutyId);

    /// <summary>The data, which speaks of BossMod, or the player says that this one can be played.</summary>
    public static bool IsAllowedSolo(uint dutyId, QuestSinglePlayerDutyOptions? options, QuestInteractionSettings settings) =>
        MayRunSolo(dutyId, settings)
        && (options?.Enabled is true || settings.AllowedDuties.Contains(dutyId));

    public static QuestDutyMode Mode(QuestElementId quest, QuestDutyInfo duty, int level, int itemLevel, QuestInteractionSettings settings)
    {
        if (quest is { Kind: QuestElementKind.Quest, Value: 4646 or 4733 or 4789 or 5441 })
            return QuestDutyMode.Variant;
        if (!settings.UnrestrictedDuties)
            return QuestDutyMode.Support;
        if (quest is { Kind: QuestElementKind.Quest, Value: >= 357 and <= 360 })
            return QuestDutyMode.Regular;
        return !duty.IsTrial
            && (level - UnrestrictedLevels >= duty.LevelSync || (duty.ItemLevel > 0 && itemLevel - UnrestrictedItemLevels >= duty.ItemLevel))
            ? QuestDutyMode.Regular
            : QuestDutyMode.Support;
    }
}

/// <summary>Hands a duty over to the duty runner, or to the player.</summary>
internal sealed class DutyStepHandler(IQuestDuty duties, Func<QuestInteractionSettings> settings) : IQuestStepHandler
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);

    /// <summary>The runner walks, repairs and queues before it enters.</summary>
    private static readonly TimeSpan EnterLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GivenUp = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(90);

    public int Order => QuestInteractionOrder.Duty;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.Duty;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.DutyOptions is not { } options)
            return QuestStepResult.Failed("数据没有写是哪个副本");
        if (await duties.FindAsync(options.ContentFinderConditionId, ct).ConfigureAwait(false) is not { } duty)
            return QuestStepResult.NeedsPlayer($"客户端里找不到副本 {options.ContentFinderConditionId}");
        if (await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false) || await QuestStepWaits.FlagsMatchAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        var inside = await duties.CurrentAsync(ct).ConfigureAwait(false) == duty.Id;
        var running = inside && await duties.IsRunningAsync(ct).ConfigureAwait(false);
        if (inside && !running)
            return QuestStepResult.NeedsPlayer($"已经在副本「{duty.Name}」里，请自己打完");
        if (!running)
        {
            if (!QuestDutyRules.IsAllowed(options, settings()) || !await duties.CanRunAsync(duty, ct).ConfigureAwait(false))
            {
                if (!options.LowPriority)
                    await duties.OpenFinderAsync(duty.Id, ct).ConfigureAwait(false);
                return QuestStepResult.NeedsPlayer($"请打副本「{duty.Name}」（AutoDuty 没有加载、没有这个副本的路径，或不允许自动打）");
            }

            var itemLevel = await duties.PlayerItemLevelAsync(ct).ConfigureAwait(false);
            if (itemLevel < duty.ItemLevel)
                return QuestStepResult.NeedsPlayer($"副本「{duty.Name}」要装等 {duty.ItemLevel}，现在是 {itemLevel}");
            var level = (await context.Game.JobAsync(ct).ConfigureAwait(false)).Level;
            var mode = QuestDutyRules.Mode(context.Quest, duty, level, itemLevel, settings());
            await QuestStepWaits.IdleAsync(context, QuestStepWaits.IdleLimit, ct).ConfigureAwait(false);
            context.Report($"用 AutoDuty 打副本「{duty.Name}」");
            if (await duties.StartAsync(duty, mode, ct).ConfigureAwait(false) is { } why)
            {
                await duties.StopAsync().ConfigureAwait(false);
                return QuestStepResult.NeedsPlayer($"AutoDuty 没能开始副本「{duty.Name}」：{why}");
            }
        }

        try
        {
            return await WaitAsync(context, duty, inside, ct).ConfigureAwait(false);
        }
        finally
        {
            await duties.StopAsync().ConfigureAwait(false);
        }
    }

    private async Task<QuestStepResult> WaitAsync(QuestStepContext context, QuestDutyInfo duty, bool entered, CancellationToken ct)
    {
        var enter = new QuestTimer(context, EnterLimit);
        var idle = TimeSpan.Zero;
        var run = TimeSpan.Zero;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var inside = await duties.CurrentAsync(ct).ConfigureAwait(false) == duty.Id;
            entered |= inside;
            var running = await duties.IsRunningAsync(ct).ConfigureAwait(false);
            if (entered && !inside && !running)
                return QuestStepResult.Done;
            if (!entered)
            {
                idle = running ? TimeSpan.Zero : idle + Poll;
                if (idle >= GivenUp)
                    return QuestStepResult.NeedsPlayer($"AutoDuty 没有进入副本「{duty.Name}」就停下了");
                if (enter.Expired())
                    return QuestStepResult.NeedsPlayer($"等了 {EnterLimit.TotalMinutes:0} 分钟，AutoDuty 没有进入副本「{duty.Name}」");
            }
            else
            {
                run += Poll;
                idle = inside && !running ? idle + Poll : TimeSpan.Zero;
                if (idle >= GivenUp)
                    return QuestStepResult.NeedsPlayer($"AutoDuty 在副本「{duty.Name}」里停下了，请自己打完");
                if (run >= RunLimit)
                    return QuestStepResult.NeedsPlayer($"副本「{duty.Name}」打了 {RunLimit.TotalMinutes:0} 分钟还没有结束");
            }

            await context.Delay(Poll, ct).ConfigureAwait(false);
        }
    }
}
