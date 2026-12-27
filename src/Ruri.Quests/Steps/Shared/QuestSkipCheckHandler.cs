using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>
/// Ends a step that is not needed. It runs for every step, so the "already
/// unlocked" checks do not depend on another condition being listed. Disabled steps end here too.
/// </summary>
public sealed class QuestSkipCheckHandler : IQuestStepHandler
{
    public int Order => QuestStepOrder.SkipCheck;

    public bool Handles(QuestStepContext context) => true;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        var world = await QuestStepWaits.WorldAsync(context, ct).ConfigureAwait(false);
        var options = new QuestSkipOptions
        {
            SkipAetherCurrents = context.Options.SkipAetherCurrents,
            SkipHardModePrimals = context.Options.SkipHardModePrimals,
        };
        // "Skip when owned" of a craft step does not know quality: the craft part counts itself.
        if (step is { Type: QuestStepType.Craft, SkipConditions.StepIf.ItemNotInInventory: not null })
            step = step with { SkipConditions = null };
        var why = QuestStepRules.Evaluate(step, world, context.Names, options) switch
        {
            QuestStepVerdict.Run => null,
            QuestStepVerdict.Disabled => "这一步在数据里停用",
            QuestStepVerdict.VariablesDoNotApply => "任务进度不需要这一步",
            QuestStepVerdict.AcceptedJobDoesNotApply or QuestStepVerdict.CurrentJobDoesNotApply => "这一步是给别的职业的",
            QuestStepVerdict.AlreadyCompleted => "这一步已经做完",
            QuestStepVerdict.AlreadyUnlocked => "已经解锁或接取",
            QuestStepVerdict.Settings => "按设置跳过",
            _ => "符合跳过条件",
        };
        if (why is not null)
            return QuestStepResult.Skipped(why);
        if (step.SkipConditions?.StepIf?.Never == true)
            return QuestStepResult.Done;

        // The snapshot may leave the unlock lists out; the game answers these directly.
        var unlocked = step.Type switch
        {
            QuestStepType.AttuneAetherCurrent when step.AetherCurrentId is { } current =>
                await context.Game.IsAetherCurrentUnlockedAsync(current, ct).ConfigureAwait(false),
            QuestStepType.AttuneAetheryte when step.Aetheryte is { } name && context.Names.Aetheryte(name) is { } row =>
                await context.Game.IsAetheryteAttunedAsync(row, ct).ConfigureAwait(false),
            QuestStepType.AttuneAethernetShard when step.AethernetShard is { } name && context.Names.AethernetShard(name) is { } row =>
                await context.Game.IsAetheryteAttunedAsync(row, ct).ConfigureAwait(false),
            _ => false,
        };
        return unlocked ? QuestStepResult.Skipped("已经解锁") : QuestStepResult.Done;
    }
}

/// <summary>The data wants other quests to come first; a ruri run only does the quests it was given.</summary>
public sealed class QuestCleanUpHandler : IQuestStepHandler
{
    public int Order => QuestStepOrder.CleanUpOtherQuests;

    public bool Handles(QuestStepContext context) => context.Step.Type == QuestStepType.CleanUpOtherQuests;

    public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct) =>
        Task.FromResult(QuestStepResult.Skipped("只做指定的任务，不插做其它任务"));
}
