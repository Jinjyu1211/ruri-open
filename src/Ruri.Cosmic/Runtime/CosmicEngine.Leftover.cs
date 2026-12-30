using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    /// <summary>After a synthesis its state lingers for a moment: only one that stays open was left behind.</summary>
    internal static readonly TimeSpan LeftoverSettle = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan QuitSynthesisLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LeftoverStartLimit = TimeSpan.FromSeconds(30);
    private DateTime? _leftoverSince;
    private List<(CraftRecipeInfo Recipe, bool CompletionOnly)>? _leftoverTries;
    private DateTime? _leftoverTrySince;
    private bool _leftoverCraft;
    private DateTime? _quitSince;
    private bool _quitPressed;

    /// <summary>A synthesis in progress (not the recipe notebook between two crafts).</summary>
    private bool SynthesisOpen => _game.Condition(CosmicCondition.Crafting) && !_game.Condition(CosmicCondition.PreparingToCraft);

    private void ResetLeftover()
    {
        _leftoverSince = _leftoverTrySince = _quitSince = null;
        _leftoverTries = null;
        _quitPressed = false;
    }

    /// <summary>
    /// A synthesis left open by a failed craft or a reload. The mission can be neither crafted on nor
    /// reported nor abandoned while it is open, and its materials are gone either way: it is taken over
    /// once as usual (unless that just failed), once for completion only, and then quit. Null when none
    /// is open, or the solver is at work on it.
    /// </summary>
    private StepStatus? LeftoverStep(MissionInfo? m, bool finish)
    {
        if (!SynthesisOpen)
        {
            ResetLeftover();
            return null;
        }

        if (_crafter.IsBusy)
            return null;
        var now = _clock.UtcNow;
        if (_leftoverSince == null || _game.Condition(CosmicCondition.ExecutingCraftingAction))
            _leftoverSince = now;
        if (now - _leftoverSince < LeftoverSettle)
            return StepStatus.Pending;
        if (finish && m != null && _quitSince == null && _game.JobId == CraftJobFor(m))
        {
            _leftoverTries ??= LeftoverTries(m);
            if (_leftoverTries.Count > 0)
                return FinishLeftover(m);
        }

        return QuitSynthesis();
    }

    private List<(CraftRecipeInfo Recipe, bool CompletionOnly)> LeftoverTries(MissionInfo m)
    {
        // The executor only takes over the recipe it is told; after a reload it is any of the mission's.
        var known = _lastCraft.Mission == m.Id ? _lastCraft.Recipe : null;
        CraftRecipeInfo[] recipes = known != null ? [known] : [.. m.Products, .. m.PreCrafts];
        var tries = new List<(CraftRecipeInfo, bool)>();
        // A stale pre-craft snapshot says nothing about quality feasibility.
        if (known == null || !_lastCraft.Failed || _crafter.LastError?.Contains("游戏里的配方数值", StringComparison.Ordinal) == true)
            tries.AddRange(recipes.Select(static r => (r, false)));
        tries.AddRange(recipes.Select(static r => (r, true)));
        return tries;
    }

    private StepStatus FinishLeftover(MissionInfo m)
    {
        var now = _clock.UtcNow;
        _leftoverTrySince ??= now;
        var (recipe, completionOnly) = _leftoverTries![0];
        if (StartCraft(m, recipe, 1, completionOnly))
        {
            _log.Info($"任务 {m} 有一个没做完的制作，{(completionOnly ? "只求做完，" : string.Empty)}接着做配方 {recipe.RecipeId}。");
            _leftoverCraft = true;
            _leftoverTries.RemoveAt(0);
            _leftoverTrySince = null;
            return StepStatus.Done;
        }

        if (now - _leftoverTrySince > LeftoverStartLimit)
        {
            _leftoverTries.RemoveAt(0);
            _leftoverTrySince = null;
        }

        return StepStatus.Pending;
    }

    /// <summary>Presses 作业中止 once and answers only its own confirmation; fails closed when the synthesis stays open.</summary>
    private StepStatus QuitSynthesis()
    {
        var now = _clock.UtcNow;
        _quitSince ??= now;
        var prompt = _game.AddonReady(SelectYesnoAddon) ? _game.ReadAddonString(SelectYesnoAddon, 0) ?? string.Empty : null;
        if (now - _quitSince > QuitSynthesisLimit)
        {
            StopWithNotice($"有一个没做完的制作中止不了，请手动中止后再开始{(prompt is { Length: > 0 } ? $"（确认框：{prompt}）" : string.Empty)}。");
            return StepStatus.Pending;
        }

        if (prompt != null)
        {
            if (_quitPressed && SynthesisQuitPrompt.Matches(prompt))
            {
                if (_throttle.Ready("quit-synthesis-yes", 2000) && Live("确认中止制作"))
                    _game.SelectYesno(true);
            }
            else if (_throttle.Ready("quit-synthesis-foreign", 5000))
            {
                _log.Warn($"中止制作时有一个认不出的确认框，未作回答：{prompt}");
            }

            return StepStatus.Pending;
        }

        if (!_quitPressed && _throttle.Ready("quit-synthesis", 1000) && Live("中止制作") && _game.QuitSynthesis())
        {
            _quitPressed = true;
            _log.Warn("没做完的制作做不下去了，已按“作业中止”。");
        }

        return StepStatus.Pending;
    }
}

/// <summary>
/// The confirmation of 作业中止 on the synthesis window. Its text is in no sheet ruri reads, so it is
/// recognised by its words: an aborted craft, and nothing about a mission.
/// </summary>
internal static class SynthesisQuitPrompt
{
    private static readonly string[] Craft = ["制作", "作业"];
    private static readonly string[] Abort = ["中止", "终止", "中断", "停止", "取消", "放弃"];

    public static bool Matches(string? text)
        => text is { Length: > 0 }
           && !text.Contains("任务", StringComparison.Ordinal)
           && Craft.Any(word => text.Contains(word, StringComparison.Ordinal))
           && Abort.Any(word => text.Contains(word, StringComparison.Ordinal));
}
