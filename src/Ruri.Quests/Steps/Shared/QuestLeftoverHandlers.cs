using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Allied;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>
/// Leaves the mount of an allied society where the quest is not done on it. Teleporting
/// takes it away; a quest without mounted actions just dismounts.
/// </summary>
public sealed class QuestAlliedMountHandler(Func<QuestElementId, QuestPath?> path) : IQuestStepHandler
{
    public int Order => QuestStepOrder.AlliedMount;

    public bool Handles(QuestStepContext context) => context.Sequence != 0
        && context.Quest != QuestElementId.Quest(AlliedSocieties.MoogleMountQuest);

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (!(await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.Mounted)
            || !AlliedSocieties.Mounts.TryGetValue(await context.Game.MountIdAsync(ct).ConfigureAwait(false), out var mount)
            || path(context.Quest) is not { } quest)
            return QuestStepResult.Done;
        // The quest is never handed in from such a mount.
        if (context.Sequence == byte.MaxValue)
            return await LeaveAsync(context, mount, ct).ConfigureAwait(false);
        if (!quest.Sequences.SelectMany(static sequence => sequence.Steps).Any(step => NeedsMount(context, step)))
            return await DismountAsync(context, ct).ConfigureAwait(false);
        // Not lent by this quest: it is left over from another one.
        return IsLent(context, quest, mount) ? QuestStepResult.Done : await LeaveAsync(context, mount, ct).ConfigureAwait(false);
    }

    private static bool NeedsMount(QuestStepContext context, QuestStep step) =>
        QuestTeleport.IsMountAction(context, step)
        || (step.Type == QuestStepType.Combat && step.KillEnemyDataIds.Contains(AlliedSocieties.MountedEnemy));

    private static bool IsLent(QuestStepContext context, QuestPath quest, AlliedMount mount) =>
        quest.Sequences.Where(sequence => sequence.Sequence > 0 && sequence.Sequence < context.Sequence)
            .SelectMany(static sequence => sequence.Steps)
            .Concat(context.SequenceSteps.Take(context.StepIndex))
            .Any(step => step.Target is { } target && mount.Issuers.Contains(target));

    private static async Task<QuestStepResult> LeaveAsync(QuestStepContext context, AlliedMount mount, CancellationToken ct)
    {
        foreach (var name in new[] { context.Step.AetheryteShortcut, mount.Aetheryte })
        {
            if (name is null || context.Names.Aetheryte(name) is not { } aetheryte
                || !await context.Game.IsAetheryteAttunedAsync(aetheryte, ct).ConfigureAwait(false)
                || await QuestTeleport.TerritoryOfAsync(context, aetheryte, ct).ConfigureAwait(false) is not { } territory)
                continue;
            context.Report("离开友好部族的坐骑");
            var result = await QuestTeleport.RunAsync(context, aetheryte, [territory], ct).ConfigureAwait(false);
            if (result.Outcome != QuestStepOutcome.Done)
                return result;
            break;
        }

        // Without a usable aetheryte, or when the mount is still there.
        return await DismountAsync(context, ct).ConfigureAwait(false);
    }

    private static async Task<QuestStepResult> DismountAsync(QuestStepContext context, CancellationToken ct) =>
        await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false)
            ? QuestStepResult.Done
            : QuestStepResult.Retry("没能离开友好部族的坐骑");
}

/// <summary>Closes a gathering window an earlier step left open.</summary>
public sealed class QuestGatheringWindowHandler : IQuestStepHandler
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Between = TimeSpan.FromSeconds(1);

    public int Order => QuestStepOrder.GatheringWindow;

    public bool Handles(QuestStepContext context) => true;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        // The collectable window closes first, the node's own window after it.
        for (var waited = TimeSpan.Zero; ; waited += Between)
        {
            if (!await context.Game.CloseGatheringAsync(ct).ConfigureAwait(false)
                // Fishing counts as gathering, too, and has no such window.
                && (await context.Game.StateAsync(ct).ConfigureAwait(false) & (QuestPlayerState.Gathering | QuestPlayerState.Fishing)) != QuestPlayerState.Gathering)
                return QuestStepResult.Done;
            if (waited >= Limit)
                return QuestStepResult.Retry("采集窗口关不掉");
            await context.Delay(Between, ct).ConfigureAwait(false);
        }
    }
}
