using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Ui.Lumin;
using Ruri.Ui.Views;

namespace Ruri.Windows;

/// <summary>
/// Live crafting progress panel: shows the in-progress synthesis state
/// (progress/quality/durability/CP meters, condition, buffs) read-only from the observer,
/// plus the action-pacing controls that take effect immediately.
/// Visibility is driven by the plugin: the window is only open while crafting.
/// </summary>
public sealed partial class CraftProgressWindow : Window, IDisposable
{
    private readonly Func<ICraftStateObserver> _observer;
    private Action<CraftSnapshot>? _takeOver;
    private Func<bool>? _busy;
    private readonly IRecipeProvider _recipeProvider;
    private readonly IItemCatalog _itemCatalog;
    private readonly Func<PluginConfiguration> _config;
    private readonly Action _saveConfig;
    private readonly Func<float> _animationLockSeconds;
    private LuminUiStyleScope? _styleScope;
    private uint? _cachedRecipeId;
    private string _cachedRecipeName = "未知配方";

    internal CraftProgressWindow(
        Func<ICraftStateObserver> observer,
        IRecipeProvider recipeProvider,
        IItemCatalog itemCatalog,
        Func<PluginConfiguration> config,
        Action saveConfig,
        Func<float> animationLockSeconds)
        : base("琉璃的宝石制作进度###RuriCraftProgress",
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse)
    {
        _observer = observer;
        _recipeProvider = recipeProvider;
        _itemCatalog = itemCatalog;
        _config = config;
        _saveConfig = saveConfig;
        _animationLockSeconds = animationLockSeconds;
        ShowCloseButton = false;
        RespectCloseHotkey = false;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(300f, 0f),
            MaximumSize = new Vector2(400f, 720f),
        };
    }

    public override void PreDraw()
    {
        _styleScope?.Dispose();
        _styleScope = LuminTheme.PushGlobalStyle();
        // Window.SizeConstraints is scaled by Dalamud; do not scale it a second time.
        base.PreDraw();
    }

    public override void PostDraw()
    {
        base.PostDraw();
        _styleScope?.Dispose();
        _styleScope = null;
    }

    public override void Draw()
    {
        var snapshot = _observer().GetCurrentState();
        if (!snapshot.IsCrafting && !snapshot.IsPreparingToCraft)
            return;

        LuminIcons.Inline(FontAwesomeIcon.Hammer, LuminTheme.Accent);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.TextColored(LuminTheme.TextMuted, "制作中");
        LuminWidgets.TextWrapped(LuminTheme.TextPrimary, ResolveRecipeName(snapshot.RecipeId));
        LuminLayout.Gap(LuminTheme.SpaceXs);
        CraftProgressView.Draw(snapshot, showHeader: false);
        if (_takeOver != null && snapshot.HasUsableStep && !snapshot.IsComplete && !snapshot.IsFailed && !snapshot.IsAborted)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (LuminButtons.Button("notebook-takeover", "交给 Ruri 制作本件", FontAwesomeIcon.Play,
                    LuminButtonKind.Primary, enabled: _busy?.Invoke() != true && !snapshot.IsActionExecuting,
                    disabledReason: "已有任务在运行或当前动作尚未结算。",
                    tooltip: "从当前进度、品质、耐久和 CP 继续，只完成这一件。/ruri stop 可停止。"))
                _takeOver(snapshot);
        }
        DrawPacingControls();
    }

    /// <summary>Action-delay controls, effective immediately for the next action.</summary>
    private void DrawPacingControls()
    {
        LuminLayout.Divider();
        if (!ImGui.CollapsingHeader("动作节奏"))
            return;

        var cfg = _config();
        var replicate = cfg.ReplicateMacroDelay;
        if (LuminWidgets.Switch("使用宏延迟", "长动作 3 秒，短动作 2 秒，与游戏宏的 <wait> 一致。", ref replicate))
        {
            cfg.ReplicateMacroDelay = replicate;
            _saveConfig();
        }

        if (!replicate)
        {
            var delay = cfg.CraftActionDelayMs;
            ImGui.TextColored(LuminTheme.TextSecondary, "动作间隔（毫秒）");
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderInt("##craftDelay", ref delay, 0, CraftActionPacing.AutoDelayMaxMs, "%d ms"))
                cfg.CraftActionDelayMs = Math.Clamp(delay, 0, CraftActionPacing.AutoDelayMaxMs);
            // Persist once when the drag ends, not on every frame of the drag.
            if (ImGui.IsItemDeactivatedAfterEdit())
                _saveConfig();
        }

        try
        {
            var lockSeconds = _animationLockSeconds();
            if (lockSeconds > 0f)
                ImGui.TextColored(LuminTheme.TextMuted, $"动画锁：{lockSeconds:0.0}s");
        }
        catch
        {
            // ActionManager not addressable outside a craft; ignore.
        }
    }

    private string ResolveRecipeName(uint? recipeId)
    {
        if (recipeId == _cachedRecipeId)
            return _cachedRecipeName;

        _cachedRecipeId = recipeId;
        _cachedRecipeName = "未知配方";
        if (recipeId is not { } id)
            return _cachedRecipeName;
        var recipe = _recipeProvider.GetRecipe(id);
        _cachedRecipeName = recipe != null && _itemCatalog.Find(recipe.ItemResultId) is { } item
            ? item.Name
            : $"配方 #{id}";
        return _cachedRecipeName;
    }

    public void Dispose()
    {
        _styleScope?.Dispose();
        _styleScope = null;
    }
}
