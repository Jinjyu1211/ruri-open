using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

/// <summary>
/// Small borderless overlay shown while ruri runs a task: the current activity, the active
/// plan step and how many items it still needs, plus the materials the remaining crafts use.
/// Visibility is driven by the plugin; position lock follows the configuration.
/// </summary>
public sealed class TaskOverlayWindow : Window, IDisposable
{
    private static readonly TimeSpan InventoryRefreshInterval = TimeSpan.FromMilliseconds(500);

    private const ImGuiWindowFlags BaseFlags = ImGuiWindowFlags.NoTitleBar
        | ImGuiWindowFlags.AlwaysAutoResize
        | ImGuiWindowFlags.NoCollapse
        | ImGuiWindowFlags.NoScrollbar
        | ImGuiWindowFlags.NoFocusOnAppearing
        | ImGuiWindowFlags.NoNav;

    private readonly Func<PluginOperationStatus?> _status;
    private readonly Func<ActiveStepInfo?> _activeStep;
    private readonly IInventoryProvider _inventory;
    private readonly IItemCatalog _itemCatalog;
    private readonly IRecipeProvider _recipeProvider;
    private readonly Func<PluginConfiguration> _config;
    private LuminUiStyleScope? _styleScope;
    private InventorySnapshot? _snapshot;
    private DateTime _snapshotAt;
    private PluginOperationStatus? _frameStatus;
    private TaskOverlayModel? _model;
    private string? _modelName;
    private string? _modelPhase;
    private bool _modelStopping;
    private ActiveStepInfo? _modelActive;
    private InventorySnapshot? _modelSnapshot;
    private long _elapsedSecond = long.MinValue;
    private string _elapsedText = string.Empty;
    private readonly Func<uint, (int Total, int Hq)> _itemCountFunc;
    private readonly Func<uint, string> _itemNameFunc;
    private readonly Func<uint, CraftRecipe?> _recipeFunc;

    internal TaskOverlayWindow(
        Func<PluginOperationStatus?> status,
        Func<ActiveStepInfo?> activeStep,
        IInventoryProvider inventory,
        IItemCatalog itemCatalog,
        IRecipeProvider recipeProvider,
        Func<PluginConfiguration> config)
        : base("琉璃的宝石任务进度##RuriTaskOverlay", BaseFlags)
    {
        _status = status;
        _activeStep = activeStep;
        _inventory = inventory;
        _itemCatalog = itemCatalog;
        _recipeProvider = recipeProvider;
        _config = config;
        _itemCountFunc = ItemCount;
        _itemNameFunc = ItemName;
        _recipeFunc = recipeProvider.GetRecipe;
        ShowCloseButton = false;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        BgAlpha = 0.88f;
        PositionCondition = ImGuiCond.FirstUseEver;
        Position = new Vector2(80f, 260f);
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(240f, 0f),
            MaximumSize = new Vector2(340f, 560f),
        };
    }

    /// <summary>Plugin hook: open while a user task runs and the overlay is enabled.</summary>
    internal void UpdateVisibility()
    {
        // One status read per frame: Draw reuses the value captured here.
        var status = _status();
        var visible = TaskOverlayPolicy.ShouldShow(_config().ShowTaskOverlay, status);
        _frameStatus = visible ? status : null;
        if (!visible)
        {
            _snapshot = null;
            _model = null;
            _modelActive = null;
            _modelSnapshot = null;
        }
        IsOpen = visible;
    }

    public override void PreDraw()
    {
        Flags = _config().LockTaskOverlay
            ? BaseFlags | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize
            : BaseFlags;
        _styleScope?.Dispose();
        _styleScope = LuminTheme.PushGlobalStyle();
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
        if (_frameStatus is not { } status)
            return;

        var active = _activeStep();
        var snapshot = active is null ? null : RefreshSnapshot();
        var model = GetModel(status, active, snapshot);

        DrawHeader(model, status);
        if (!string.IsNullOrWhiteSpace(model.Activity))
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, model.Activity!);

        if (model.StepLabel is null)
            return;

        LuminLayout.Divider();
        ImGui.TextColored(LuminTheme.TextMuted, model.StepLabel);
        if (model.ItemName is { Length: > 0 } itemName && model.StepType is not (StepType.SwitchJob or StepType.TravelToCraftArea))
            LuminWidgets.TextWrapped(LuminTheme.TextPrimary, itemName);

        if (!model.HasItemProgress)
            return;

        if (snapshot is not { IsAvailable: true })
        {
            LuminWidgets.Caption("正在读取背包…");
            return;
        }

        LuminFeedback.Meter(model.RemainingText, model.Obtained, model.Target, ProgressColor(model));
        if (model.CraftsRemaining is { } crafts && crafts > 0)
            LuminWidgets.Caption($"还需制作 {crafts} 次");

        if (model.Lines.Count > 0)
        {
            DrawOrderLines(model);
            return;
        }

        if (model.Materials.Count == 0)
            return;

        LuminLayout.Gap(LuminTheme.SpaceXs);
        ImGui.TextColored(LuminTheme.TextMuted, "本次材料（持有 / 需要）");
        foreach (var material in model.Materials)
            DrawMaterial(material);
    }

    private const int OrderLinesBeforeScroll = 12;
    private TaskOverlayOrderLine? _scrolledTo;

    /// <summary>Every item step of the order: done ones ticked, the running one highlighted.</summary>
    private void DrawOrderLines(TaskOverlayModel model)
    {
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var done = 0;
        foreach (var line in model.Lines)
        {
            if (line.State == TaskOverlayLineState.Done)
                done++;
        }

        ImGui.TextColored(LuminTheme.TextMuted, $"整个订单 · 完成 {done}/{model.Lines.Count}（已有 / 需要）");
        var rowHeight = ImGui.GetTextLineHeightWithSpacing() + LuminTheme.S(2);
        var scroll = model.Lines.Count > OrderLinesBeforeScroll;
        if (scroll && !ImGui.BeginChild("##orderLines", new Vector2(LuminTheme.S(300), rowHeight * OrderLinesBeforeScroll), false))
        {
            ImGui.EndChild();
            return;
        }

        foreach (var line in model.Lines)
        {
            var current = line.State == TaskOverlayLineState.Current;
            if (current)
            {
                var min = ImGui.GetCursorScreenPos() - new Vector2(LuminTheme.S(4), LuminTheme.S(1));
                var max = min + new Vector2(ImGui.GetContentRegionAvail().X + LuminTheme.S(8), rowHeight);
                LuminDraw.RectFilled(ImGui.GetWindowDrawList(), min, max, LuminTheme.Col(LuminPalette.Soft(LuminTone.Accent, 0.22f, LuminTheme.Card)), LuminTheme.S(LuminTheme.RadiusSm));
                if (scroll && !ReferenceEquals(_scrolledTo, line))
                {
                    ImGui.SetScrollHereY(0.3f);
                    _scrolledTo = line;
                }
            }

            DrawOrderLine(line);
        }

        if (scroll)
            ImGui.EndChild();
    }

    private static void DrawOrderLine(TaskOverlayOrderLine line)
    {
        var (icon, iconColor) = line.State switch
        {
            TaskOverlayLineState.Done => (FontAwesomeIcon.CheckCircle, LuminTheme.StatusGood),
            TaskOverlayLineState.Current => (StepIcon(line.StepType), LuminTheme.Accent),
            TaskOverlayLineState.Failed => (FontAwesomeIcon.TimesCircle, LuminTheme.StatusBad),
            _ => (FontAwesomeIcon.Circle, LuminTheme.TextDisabled),
        };
        LuminIcons.Inline(icon, iconColor);
        ImGui.SameLine(0, LuminTheme.S(6));

        // A timed node that is not up yet shows its countdown instead of the count.
        var waitLabel = line.WaitLabel(DateTimeOffset.UtcNow);
        var value = waitLabel
            ?? (line.State == TaskOverlayLineState.Done
                ? $"{line.Needed:N0}"
                : $"{line.Have:N0} / {line.Needed:N0}");
        var valueWidth = ImGui.CalcTextSize(value).X;
        var name = line.Hq ? $"{line.Name} HQ" : line.Name;
        var nameColor = line.State switch
        {
            TaskOverlayLineState.Current => LuminTheme.TextPrimary,
            TaskOverlayLineState.Done => LuminTheme.TextMuted,
            _ => LuminTheme.TextSecondary,
        };
        LuminWidgets.TextEllipsis(nameColor, name, MathF.Max(LuminTheme.S(60), ImGui.GetContentRegionAvail().X - valueWidth - LuminTheme.S(10)));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{UiText.PlanStep(line.StepType)} {name}\n需要 {line.Needed:N0}，已有 {line.Have:N0}，还差 {line.Missing:N0}");
        ImGui.SameLine(0, LuminTheme.S(8));
        var available = ImGui.GetContentRegionAvail().X;
        if (available > valueWidth)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + available - valueWidth);
        var valueColor = waitLabel != null ? LuminTheme.StatusWarn : line.State switch
        {
            TaskOverlayLineState.Done => LuminTheme.StatusGood,
            TaskOverlayLineState.Current => LuminTheme.Accent,
            TaskOverlayLineState.Failed => LuminTheme.StatusBad,
            _ => LuminTheme.TextMuted,
        };
        ImGui.TextColored(valueColor, value);
    }

    private void DrawHeader(TaskOverlayModel model, PluginOperationStatus status)
    {
        var (icon, color) = status.IsStopping ? (FontAwesomeIcon.StopCircle, LuminTheme.StatusWarn)
            : status.IsStalled ? (FontAwesomeIcon.ExclamationTriangle, LuminTheme.StatusWarn)
            : (StepIcon(model.StepType), LuminTheme.Accent);
        LuminIcons.Inline(icon, color);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.TextColored(LuminTheme.TextPrimary, model.Title);
        var elapsed = DateTimeOffset.UtcNow - status.StartedAtUtc;
        // The text only shows whole seconds; reformat once per second.
        var second = elapsed.Ticks / TimeSpan.TicksPerSecond;
        if (second != _elapsedSecond)
        {
            _elapsedSecond = second;
            _elapsedText = elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"m\:ss");
        }
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.TextColored(LuminTheme.TextMuted, _elapsedText);
    }

    // The model only depends on the status name/phase/stopping flag, the active step and the
    // (500 ms throttled) inventory snapshot, so rebuild it only when one of those changes.
    private TaskOverlayModel GetModel(PluginOperationStatus status, ActiveStepInfo? active, InventorySnapshot? snapshot)
    {
        if (_model != null
            && string.Equals(_modelName, status.Name, StringComparison.Ordinal)
            && string.Equals(_modelPhase, status.Phase, StringComparison.Ordinal)
            && _modelStopping == status.IsStopping
            && ReferenceEquals(_modelActive, active)
            && ReferenceEquals(_modelSnapshot, snapshot))
        {
            return _model;
        }

        _modelSnapshot = snapshot;
        _model = TaskOverlayPolicy.Build(status, active, _itemCountFunc, _itemNameFunc, _recipeFunc);
        _modelName = status.Name;
        _modelPhase = status.Phase;
        _modelStopping = status.IsStopping;
        _modelActive = active;
        return _model;
    }

    private (int Total, int Hq) ItemCount(uint itemId)
        => _modelSnapshot is { IsAvailable: true } s ? s.GetItemCount(itemId) : (0, 0);

    private static void DrawMaterial(TaskOverlayMaterial material)
    {
        var value = $"{material.Have:N0} / {material.Needed:N0}";
        var valueWidth = ImGui.CalcTextSize(value).X;
        var nameWidth = Math.Max(LuminTheme.S(80), ImGui.GetContentRegionAvail().X - valueWidth - LuminTheme.S(10));
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + nameWidth);
        ImGui.TextColored(LuminTheme.TextSecondary, material.Name);
        ImGui.PopTextWrapPos();
        ImGui.SameLine(0, LuminTheme.S(8));
        var available = ImGui.GetContentRegionAvail().X;
        if (available > valueWidth)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + available - valueWidth);
        ImGui.TextColored(material.IsShort ? LuminTheme.StatusBad : LuminTheme.TextPrimary, value);
    }

    private static Vector4 ProgressColor(TaskOverlayModel model)
        => model.Remaining == 0 ? LuminTheme.StatusGood : LuminTheme.Accent;

    private static FontAwesomeIcon StepIcon(StepType? type) => type switch
    {
        StepType.Fisher => FontAwesomeIcon.Fish,
        StepType.Gather => FontAwesomeIcon.Leaf,
        StepType.Craft or StepType.QuickSynth => FontAwesomeIcon.Hammer,
        StepType.Purchase => FontAwesomeIcon.ShoppingCart,
        _ => FontAwesomeIcon.Cog,
    };

    private string ItemName(uint itemId)
        => _itemCatalog.Find(itemId)?.Name is { Length: > 0 } name ? name : $"物品 #{itemId}";

    private InventorySnapshot? RefreshSnapshot()
    {
        var now = MonotonicClock.UtcNow;
        if (_snapshot != null && now - _snapshotAt < InventoryRefreshInterval)
            return _snapshot;
        _snapshotAt = now;
        try
        {
            _snapshot = _inventory.GetSnapshot();
        }
        catch
        {
            // A failed read only blanks the progress line; it must never break the frame.
            _snapshot = null;
        }
        return _snapshot;
    }

    public void Dispose()
    {
        _styleScope?.Dispose();
        _styleScope = null;
    }
}
