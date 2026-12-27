using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Crafting;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 设置 › 制作: which crafting food / medicine to use and the HQ preference for each. The
// first crafting start asks for the choice once; afterwards the saved choice is used.
public sealed partial class MainWindow
{
    private const string ConsumableSetupPopupId = "选择生产食物/药酒##consumableSetup";
    private static readonly string[] ConsumableQualityLabels = ["HQ优先", "仅HQ", "仅NQ"];

    private Action? _pendingConsumableStart;
    private bool _consumableSetupRequested;

    private string _foodPickerSearch = string.Empty;
    private string _medicinePickerSearch = string.Empty;
    private IReadOnlyList<CraftingConsumableCandidate>? _consumablePickerSource;
    private IReadOnlyList<(uint ItemId, string Name)> _foodPickerItems = [];
    private IReadOnlyList<(uint ItemId, string Name)> _medicinePickerItems = [];

    private void DrawConsumableChoices(bool running)
    {
        RefreshConsumablePickerItems();
        using (LuminScope.Disabled(running || !_configuration.UseConsumables))
        {
            DrawConsumableChoice("食物", "food", _configuration.CraftFood, _foodPickerItems, ref _foodPickerSearch);
            DrawConsumableChoice("药酒", "medicine", _configuration.CraftMedicine, _medicinePickerItems, ref _medicinePickerSearch);
        }

        if (_configuration.UseConsumables && !_configuration.ConsumablesChosen)
            LuminLayout.FormHint("还没选过，首次开始制作时会询问。", SettingsLabelWidth);
    }

    private void DrawConsumableChoice(
        string label,
        string id,
        CraftingConsumablePreference preference,
        IReadOnlyList<(uint ItemId, string Name)> items,
        ref string search,
        bool save = true)
    {
        var width = LuminLayout.FormRow(label, SettingsLabelWidth);
        var comboWidth = MathF.Min(width * 0.55f, LuminTheme.S(240));
        ImGui.SetNextItemWidth(comboWidth);
        if (ImGui.BeginCombo($"##consumable-{id}", ConsumablePreview(preference, items)))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint($"##consumable-{id}-search", "搜索…", ref search, 64);

            if (ImGui.Selectable("自动（最优）", preference.Mode == CraftingConsumableChoiceMode.Auto))
                SetConsumableChoice(preference, CraftingConsumableChoiceMode.Auto, preference.ItemId, save);
            if (ImGui.Selectable("不使用", preference.Mode == CraftingConsumableChoiceMode.None))
                SetConsumableChoice(preference, CraftingConsumableChoiceMode.None, preference.ItemId, save);
            ImGui.Separator();

            if (_consumablePickerSource is null)
            {
                ImGui.TextDisabled("加载中…");
            }
            else
            {
                var query = search.Trim();
                foreach (var (itemId, name) in items)
                {
                    if (query.Length > 0 && !name.Contains(query, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var selected = preference.Mode == CraftingConsumableChoiceMode.Specific && preference.ItemId == itemId;
                    if (ImGui.Selectable($"{name}##consumable-{id}-{itemId}", selected))
                        SetConsumableChoice(preference, CraftingConsumableChoiceMode.Specific, itemId, save);
                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        using (LuminScope.Disabled(preference.IsDisabled))
        {
            var quality = LuminWidgets.ChoicePills(
                $"##consumable-{id}-quality",
                ConsumableQualityLabels,
                (int)preference.Quality,
                width: MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(210)));
            if (quality is { } index)
            {
                preference.Quality = (CraftingConsumableQuality)index;
                if (save)
                    MarkConsumablesChosen();
            }
        }
    }

    /// <summary>
    /// Holds a crafting start until the player has chosen food/medicine once. Returns true
    /// when the start was deferred to the popup.
    /// </summary>
    private bool RequestConsumableSetup(Action start)
    {
        if (!_configuration.UseConsumables || _configuration.ConsumablesChosen)
            return false;

        _pendingConsumableStart = start;
        _consumableSetupRequested = true;
        return true;
    }

    private void DrawConsumableSetupPopup()
    {
        if (_consumableSetupRequested)
        {
            _consumableSetupRequested = false;
            ImGui.OpenPopup(ConsumableSetupPopupId);
        }

        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(MathF.Min(LuminTheme.S(560), viewport.WorkSize.X - LuminTheme.S(32)), 0), ImGuiCond.Appearing);
        using var padding = LuminScope.Var(ImGuiStyleVar.WindowPadding, LuminTheme.S(18, 16));
        if (!ImGui.BeginPopupModal(ConsumableSetupPopupId, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar))
            return;

        LuminLayout.CardTitle("选择生产食物/药酒", FontAwesomeIcon.Utensils, "之后会一直用这个，可在 设置 › 制作 修改");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        RefreshConsumablePickerItems();
        DrawConsumableChoice("食物", "setup-food", _configuration.CraftFood, _foodPickerItems, ref _foodPickerSearch, save: false);
        DrawConsumableChoice("药酒", "setup-medicine", _configuration.CraftMedicine, _medicinePickerItems, ref _medicinePickerSearch, save: false);
        LuminLayout.Gap(LuminTheme.SpaceS);

        var confirmWidth = LuminButtons.Width("确定并开始");
        var cancelWidth = LuminButtons.Width("取消");
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, ImGui.GetContentRegionAvail().X - confirmWidth - cancelWidth - LuminTheme.S(8)));
        if (LuminButtons.Button("consumable-setup-cancel", "取消", null, LuminButtonKind.Ghost, cancelWidth)
            || ImGui.IsKeyPressed(ImGuiKey.Escape, false))
        {
            _pendingConsumableStart = null;
            _statusMessage = "已取消：请先选择生产食物/药酒。";
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("consumable-setup-ok", "确定并开始", null, LuminButtonKind.Primary, confirmWidth))
        {
            _configuration.ConsumablesChosen = true;
            _host.SaveConfiguration();
            var start = _pendingConsumableStart;
            _pendingConsumableStart = null;
            ImGui.CloseCurrentPopup();
            start?.Invoke();
        }

        ImGui.EndPopup();
    }

    // The popup saves on confirm; the settings page counts any edit as the player's choice.
    private void SetConsumableChoice(CraftingConsumablePreference preference, CraftingConsumableChoiceMode mode, uint itemId, bool save)
    {
        preference.Mode = mode;
        preference.ItemId = itemId;
        if (save)
            MarkConsumablesChosen();
    }

    private void MarkConsumablesChosen()
    {
        _configuration.ConsumablesChosen = true;
        _host.SaveConfiguration();
    }

    private static string ConsumablePreview(
        CraftingConsumablePreference preference,
        IReadOnlyList<(uint ItemId, string Name)> items)
        => preference.Mode switch
        {
            CraftingConsumableChoiceMode.None => "不使用",
            CraftingConsumableChoiceMode.Specific when preference.ItemId == 0 => "不使用",
            CraftingConsumableChoiceMode.Specific => items.FirstOrDefault(item => item.ItemId == preference.ItemId).Name
                ?? $"物品 {preference.ItemId}",
            _ => "自动（最优）",
        };

    /// <summary>Collapses the HQ/NQ catalog variants into one row per item, newest first.</summary>
    private void RefreshConsumablePickerItems()
    {
        var catalog = _host.CraftingConsumableCatalog;
        if (catalog is null || ReferenceEquals(catalog, _consumablePickerSource))
            return;

        _consumablePickerSource = catalog;
        _foodPickerItems = BuildConsumablePickerItems(catalog, CraftingConsumableKind.Food);
        _medicinePickerItems = BuildConsumablePickerItems(catalog, CraftingConsumableKind.Medicine);
    }

    internal static IReadOnlyList<(uint ItemId, string Name)> BuildConsumablePickerItems(
        IEnumerable<CraftingConsumableCandidate> catalog,
        CraftingConsumableKind kind)
        => catalog
            .Where(candidate => candidate.Kind == kind && !string.IsNullOrWhiteSpace(candidate.Name))
            .GroupBy(candidate => candidate.ItemId)
            .Select(group => (group.Key, group.First().Name))
            .OrderByDescending(item => item.Key)
            .ToArray();
}
