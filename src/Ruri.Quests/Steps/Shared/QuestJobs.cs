using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Leveling;
using Ruri.Core.Progression;
using Ruri.Quests.Engine;

namespace Ruri.Quests.Steps.Shared;

/// <summary>Class names of the data, and class changes.</summary>
internal static class QuestJobs
{
    public const uint Miner = 16;
    public const uint Botanist = 17;
    public const uint Fisher = 18;

    private const int Attempts = 3;

    private static readonly TimeSpan ChangeLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CalmLimit = TimeSpan.FromMinutes(1);

    /// <summary>Enemies that were only run past give up after a while; others have to be fought.</summary>
    private static readonly TimeSpan CombatLimit = TimeSpan.FromSeconds(10);

    /// <summary>Base class to job, and the crystal (item) that makes the class the job.</summary>
    private static readonly Dictionary<uint, (uint Job, uint Crystal)> Crystals = new()
    {
        [1] = (19, 4542),
        [2] = (20, 4543),
        [3] = (21, 4544),
        [4] = (22, 4545),
        [5] = (23, 4546),
        [6] = (24, 4547),
        [7] = (25, 4548),
        [26] = (27, 4549),
        [29] = (30, 7886),
    };

    private static readonly Dictionary<uint, string> BaseNames = new()
    {
        [1] = "剑术师",
        [2] = "格斗家",
        [3] = "斧术师",
        [4] = "枪术师",
        [5] = "弓箭手",
        [6] = "幻术师",
        [7] = "咒术师",
        [26] = "秘术师",
        [29] = "双剑师",
        [36] = "青魔法师",
    };

    public static string Name(uint job)
    {
        if (JobNames.IsCrafter(job) || JobNames.IsGatherer(job))
            return JobNames.Name(job);
        return BaseNames.TryGetValue(job, out var name) ? name : LevelingJobs.Name(job);
    }

    /// <summary>The quest is bound to classes the player has sets of, and wears another one.</summary>
    public static async Task<bool> IsOtherClassAsync(QuestStepContext context, CancellationToken ct)
        => await context.Game.AcceptJobsAsync(context.Quest, ct).ConfigureAwait(false) is { Count: > 0 } allowed
            && !allowed.Contains((await context.Game.JobAsync(ct).ConfigureAwait(false)).ClassJob);

    /// <summary>The class a step names, placeholders included; null = unknown or ambiguous.</summary>
    public static async Task<uint?> ResolveAsync(QuestStepContext context, string name, CancellationToken ct)
    {
        uint row;
        switch (name)
        {
            case "ConfiguredCombatJob":
                row = context.Options.CombatJob;
                break;
            case "ConfiguredCraftingJob":
                row = context.Options.CraftingJob;
                break;
            case "ConfiguredGatheringJob":
                row = context.Options.GatheringJob;
                break;
            case "QuestStartJob":
                row = (await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false)).AcceptedClassJob;
                break;
            default:
                var rows = context.Names.ClassJobs(name);
                return rows.Count == 1 ? rows[0] : null;
        }

        return row == 0 ? null : row;
    }

    /// <summary>
    /// The class to accept a quest with; null = stay. The player's settings decide only between classes the quest takes.
    /// </summary>
    public static uint? ChooseForAccept(IReadOnlyList<uint> allowed, uint current, QuestEngineOptions options)
    {
        if (allowed.Count == 0 || allowed.Contains(current))
            return null;
        uint[] wishes;
        if (JobNames.IsCrafter(allowed[0]))
            wishes = [options.CraftingJob, options.GatheringJob];
        else if (JobNames.IsGatherer(allowed[0]))
            wishes = [options.GatheringJob, options.CraftingJob];
        else
            wishes = [options.CombatJob];
        foreach (var wish in wishes)
        {
            if (wish != 0 && allowed.Contains(wish))
                return wish;
        }

        return allowed[0];
    }

    /// <summary>Null when the player has the class afterwards, otherwise why not.</summary>
    public static async Task<string?> EnsureAsync(QuestStepContext context, uint job, CancellationToken ct)
    {
        if (await IsAsync(context, job, ct).ConfigureAwait(false))
            return null;
        if (!await QuestStepWaits.FreeOfAsync(context, QuestPlayerState.InCombat, CombatLimit, ct).ConfigureAwait(false)
            || !await QuestStepWaits.FreeOfAsync(context, QuestStepWaits.Busy | QuestPlayerState.InCombat, CalmLimit, ct).ConfigureAwait(false))
            return "在战斗或忙碌中，换不了职业";

        var entry = Crystals.TryGetValue(job, out var known) ? known : default;
        var ownsCrystal = entry.Crystal != 0
            && (await context.Game.ItemStockAsync(entry.Crystal, ct).ConfigureAwait(false)).Total > 0;
        // With the crystal the class's gear set is the job's, so the crystal has to come off.
        if (!ownsCrystal && await TrySwitchAsync(context, job, ct).ConfigureAwait(false))
            return null;
        if (entry.Job != 0 && await BecomeBaseAsync(context, job, entry.Job, ct).ConfigureAwait(false))
            return null;
        if (ownsCrystal && await TrySwitchAsync(context, job, ct).ConfigureAwait(false))
            return null;
        return $"换不成{Name(job)}：没有这个职业的套装，或游戏没有响应";
    }

    private static async Task<bool> BecomeBaseAsync(QuestStepContext context, uint baseClass, uint job, CancellationToken ct)
    {
        if (!await IsAsync(context, job, ct).ConfigureAwait(false) && !await TrySwitchAsync(context, job, ct).ConfigureAwait(false))
            return false;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            if (await context.Game.RemoveJobCrystalAsync(ct).ConfigureAwait(false)
                && await WaitForAsync(context, baseClass, ct).ConfigureAwait(false))
                return true;
            await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        }

        return false;
    }

    private static async Task<bool> TrySwitchAsync(QuestStepContext context, uint job, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            if (await context.Game.SwitchJobAsync(job, ct).ConfigureAwait(false)
                && await WaitForAsync(context, job, ct).ConfigureAwait(false))
                return true;
            await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>How a step ends whose class could not be changed: a fight is ended first, and the step done again.</summary>
    public static async Task<QuestStepResult> RefusedAsync(QuestStepContext context, string why, CancellationToken ct) =>
        (await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat)
            ? QuestStepResult.Retry(why)
            : QuestStepResult.Failed(why);

    private static Task<bool> WaitForAsync(QuestStepContext context, uint job, CancellationToken ct) =>
        QuestStepWaits.UntilAsync(context, token => IsAsync(context, job, token), ChangeLimit, ct);

    private static async Task<bool> IsAsync(QuestStepContext context, uint job, CancellationToken ct) =>
        (await context.Game.JobAsync(ct).ConfigureAwait(false)).ClassJob == job;
}
