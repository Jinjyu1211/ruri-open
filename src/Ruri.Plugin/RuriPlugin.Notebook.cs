using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Services;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Solvers;
using Ruri.Windows;

namespace Ruri;

public sealed partial class RuriPlugin
{
    private readonly IContextMenu _recipeMenus;
    private readonly IChatGui _recipeChat;
    private readonly SolverRouter _notebookRouter = new();

    private void OnRecipeMenu(IMenuOpenedArgs args)
    {
        if (_disposing || args.AddonName != "RecipeNote" || !_recipeProvider.IsInitialized)
            return;
        var (id, resultItem) = _craftActionExecutor.ReadNotebookSelection(contextMenu: true);
        if (id == 0 || _recipeProvider.GetRecipe(id) is not { } recipe
            || resultItem != 0 && resultItem != recipe.ItemResultId)
            return;

        var name = _itemCatalog.Find(recipe.ItemResultId)?.Name ?? $"配方 #{id}";
        args.AddMenuItem(new MenuItem
        {
            PrefixChar = 'R',
            Name = $"使用 Ruri 模拟 · {name}",
            OnClicked = _ => SimulateSelectedRecipe(id),
        });
        args.AddMenuItem(new MenuItem
        {
            PrefixChar = 'R',
            Name = $"Ruri 自动制作一次 · {name}",
            OnClicked = _ => StartNotebookCraft(id, null),
        });
    }

    private void NotebookMessage(string message)
    {
        if (_disposing)
            return;
        _log.Information($"[RecipeNote] {message}");
        _recipeChat.Print(message, "Ruri");
    }

    private void SimulateSelectedRecipe(uint id)
    {
        if (_disposing)
            return;
        if (id == 0 || _craftActionExecutor.ReadNotebookSelection(false).RecipeId != id
            || _recipeProvider.GetRecipe(id) is not { } recipe || _itemCatalog.Find(recipe.ItemResultId) is not { } item)
        {
            NotebookMessage("请在制作笔记中选中需要模拟的配方。");
            return;
        }
        var assigned = _craftActionExecutor.ReadAssignedHq(id);
        if (assigned == null)
        {
            NotebookMessage("未能读取制作笔记中的材料分配，请重新选中配方。");
            return;
        }
        _mainWindow.SimulateNotebookRecipe(recipe, item, assigned);
    }

    internal void TakeOverNotebookCraft(CraftSnapshot active)
    {
        if (!active.HasUsableStep || active.IsComplete || active.IsFailed || active.IsAborted
            || active.RecipeId is not uint id || id == 0)
        {
            NotebookMessage("请先在制作笔记中开始制作，等待制作界面就绪。");
            return;
        }
        StartNotebookCraft(id, active.SessionId);
    }

    private void StartNotebookCraft(uint id, long? session)
    {
        if (_disposing)
            return;
        if (_recipeProvider.GetRecipe(id) is not { } recipe)
        {
            NotebookMessage("未读取到配方，请重新选择。");
            return;
        }
        if (_emergencyStop.IsTriggered || !_craftActionExecutor.IsLiveExecutionAvailable)
        {
            NotebookMessage(_craftActionExecutor.LiveExecutionUnavailableReason ?? "紧急停止中，未开始制作。");
            return;
        }
        var name = _itemCatalog.Find(recipe.ItemResultId)?.Name ?? $"配方 #{id}";
        if (_cosmicHost?.Module.Engine.IsRunning == true || _operations.LiveAbandonedOperationCount > 0
            || !TryStartOperation($"制作笔记 · {name}", async ct =>
            {
                try
                {
                    var message = await RunNotebookCraftAsync(recipe, session, ct).ConfigureAwait(false);
                    await _framework.Run(() => NotebookMessage(message), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RecordCraftFailure(recipe.RecipeId, recipe.ItemResultId, ex.Message, "制作笔记接管");
                    await _framework.Run(() => NotebookMessage($"制作停止，{ex.Message}"), ct).ConfigureAwait(false);
                }
            }))
            NotebookMessage("已有任务正在运行，请先停止该任务。");
    }

    private async Task<string> RunNotebookCraftAsync(CraftRecipe recipe, long? session, CancellationToken ct)
    {
        var id = recipe.RecipeId;
        var itemId = recipe.ItemResultId;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        // Every pre-execution rejection is a failed craft attempt worth explaining in 诊断.
        string Fail(string reason)
        {
            RecordCraftOutcome(new CraftOutcomeRecord
            {
                Success = false,
                Source = "制作笔记接管",
                RecipeId = id,
                ItemId = itemId,
                FailureReason = reason,
            });
            return reason;
        }

        var previous = _craftStateObserver.GetCurrentState();
        if (session == null)
        {
            // Use the user's current HQ/NQ allocation. Never reopen the note or retry a click.
            var pressed = false;
            await _framework.RunOnTick(() =>
            {
                ct.ThrowIfCancellationRequested();
                _emergencyStop.ThrowIfTriggered();
                var player = _gameStateProvider.GetState();
                if (player.CurrentClassJobId != recipe.ClassJobId)
                    throw new InvalidOperationException("请先切换到配方对应的制作职业。");
                var safety = _securityGuard.CheckCanCraft(player);
                if (!safety.CanProceed)
                    throw new InvalidOperationException(safety.BlockReason);
                if (!_disposing && _cosmicHost?.Module.Engine.IsRunning != true)
                    pressed = _craftActionExecutor.StartSelectedRecipe(id);
            }, delayTicks: 1, cancellationToken: ct).ConfigureAwait(false);
            if (!pressed)
                return Fail("配方已切换或开始制作按钮不可用，请检查材料和制作条件。");

            for (var n = 0; n < 100; n++)
            {
                ct.ThrowIfCancellationRequested();
                var current = _craftStateObserver.GetCurrentState();
                if (current.HasUsableStep && current.SessionId != previous.SessionId)
                {
                    session = current.SessionId;
                    break;
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            if (session == null)
                return Fail("未观测到新的制作会话，未重复点击。可在制作进度窗手动接管。");
        }

        var snapshot = _craftStateObserver.GetCurrentState();
        if (!snapshot.HasUsableStep || snapshot.SessionId != session || snapshot.RecipeId != id
            || snapshot.IsComplete || snapshot.IsAborted || snapshot.IsFailed)
            return Fail("当前制作已结束或配方发生变化，未接管。");
        var state = _gameStateProvider.GetState();
        if (state.CurrentClassJobId != recipe.ClassJobId || state.Craftsmanship <= 0
            || state.Control <= 0 || state.MaxCraftingPoints <= 0)
            return Fail("制作职业或属性未就绪，未接管。");
        var check = _securityGuard.CheckCanCraft(state with { IsInCrafting = false });
        if (!check.CanProceed)
            return Fail($"未接管，{check.BlockReason}");
        var craft = MainWindow.CreateSolverCraft(recipe, state,
            new PlayerCraftingStats(state.Craftsmanship, state.Control, state.MaxCraftingPoints), 0, live: true)
            with { LiveQualityTarget = recipe.CanHq || recipe.IsCollectable ? recipe.CraftQualityMax : recipe.RequiredQuality };
        var result = await new CraftingExecutor(_notebookRouter, _logger, onOutcome: RecordCraftOutcome).ExecuteLiveAsync(
            craft, 0, _craftActionExecutor, _emergencyStop, ct, closeSessionOnSuccess: false,
            requestedSessionId: session).ConfigureAwait(false);
        var duration = result.DurationSeconds > 0 ? result.DurationSeconds : clock.Elapsed.TotalSeconds;
        var steps = result.ActionLog.Count;
        return result.Success
            ? $"制作完成，进度 {result.FinalStep?.Progress}/{recipe.CraftProgress}，品质 {result.FinalStep?.Quality}/{recipe.CraftQualityMax}，"
              + $"{steps} 步，用时 {duration:0.0} 秒。"
            : $"制作停止，{result.ErrorMessage ?? result.Result.ToString()}（已执行 {steps} 步，用时 {duration:0.0} 秒）";
    }
}
