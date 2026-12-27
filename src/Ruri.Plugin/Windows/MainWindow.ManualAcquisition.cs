using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Planning.Market;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// Shown after a 自给自足 check when some materials can only be bought or exchanged.
public sealed partial class MainWindow
{
    private const string ManualAcquisitionPopupId = "需要手动购买/兑换材料##manual-acquisition-popup";
    private readonly object _manualAcquisitionPopupGate = new();
    private uint[] _manualAcquisitionItemIds = [];
    private uint[] _pendingManualAcquisitionItemIds = [];
    private bool _manualAcquisitionPopupRequested;

    private void ClearManualAcquisitionPopupRequest()
    {
        lock (_manualAcquisitionPopupGate)
        {
            _pendingManualAcquisitionItemIds = [];
            _manualAcquisitionPopupRequested = false;
        }
    }

    private void QueueManualAcquisitionPopup(MaterialStrategyResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        QueueManualAcquisitionPopup(result.ManualAcquisitionItemIds);
    }

    private void QueueManualAcquisitionPopup(IReadOnlyList<uint> itemIds)
    {
        var normalized = itemIds
            .Where(static itemId => itemId != 0)
            .Distinct()
            .Order()
            .ToArray();
        if (normalized.Length == 0)
            return;

        lock (_manualAcquisitionPopupGate)
        {
            _pendingManualAcquisitionItemIds = normalized;
            _manualAcquisitionPopupRequested = true;
        }
    }

    private void DrawManualAcquisitionPopup()
    {
        uint[]? pending = null;
        lock (_manualAcquisitionPopupGate)
        {
            if (_manualAcquisitionPopupRequested)
            {
                pending = _pendingManualAcquisitionItemIds;
                _pendingManualAcquisitionItemIds = [];
                _manualAcquisitionPopupRequested = false;
            }
        }

        if (pending is { Length: > 0 })
        {
            _manualAcquisitionItemIds = pending;
            ImGui.OpenPopup(ManualAcquisitionPopupId);
        }

        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(MathF.Min(LuminTheme.S(520), viewport.WorkSize.X - LuminTheme.S(32)), 0), ImGuiCond.Appearing);
        using var padding = LuminScope.Var(ImGuiStyleVar.WindowPadding, LuminTheme.S(18, 16));
        if (!ImGui.BeginPopupModal(ManualAcquisitionPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        LuminLayout.CardTitle("这些材料需要手动准备", FontAwesomeIcon.ExclamationTriangle, iconColor: LuminTheme.StatusWarn);
        LuminWidgets.TextWrapped(LuminTheme.TextSecondary, "当前策略为“自给自足”，以下材料无法自动制作或采集，需要在游戏内手动购买或兑换：");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var listHeight = MathF.Min(LuminTheme.S(260), (LuminTheme.S(28) + ImGui.GetStyle().ItemSpacing.Y) * _manualAcquisitionItemIds.Length + LuminTheme.S(8));
        if (ImGui.BeginChild("##manualItems", new Vector2(0, listHeight), false))
        {
            foreach (var itemId in _manualAcquisitionItemIds)
            {
                var entry = _itemCatalog.Find(itemId);
                DrawItemIcon(entry?.IconId ?? 0, LuminTheme.S(28));
                ImGui.SameLine(0, LuminTheme.S(8));
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (LuminTheme.S(28) - ImGui.GetTextLineHeight()) * 0.5f);
                ImGui.TextColored(LuminTheme.TextPrimary, entry?.Name ?? "未知物品");
                ImGui.SameLine(0, LuminTheme.S(8));
                ImGui.TextColored(LuminTheme.TextMuted, $"#{itemId}");
            }
        }

        ImGui.EndChild();
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminFeedback.Banner("manual-next", LuminTone.Info, "准备好这些材料后，请重新点击“检查计划”；也可以在计划页把材料策略改为“性价比优先”。");
        LuminLayout.Gap(LuminTheme.SpaceS);
        var width = LuminButtons.Width("知道了");
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, ImGui.GetContentRegionAvail().X - width));
        if (LuminButtons.Button("manual-ok", "知道了", null, LuminButtonKind.Primary, width) || ImGui.IsKeyPressed(ImGuiKey.Escape, false))
        {
            _manualAcquisitionItemIds = [];
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }
}
