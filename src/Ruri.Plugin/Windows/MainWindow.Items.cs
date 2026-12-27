using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Preview;
using Ruri.Models;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// Item presentation helpers shared by every screen (icons, source tags, capability checks).
public sealed partial class MainWindow
{
    private void DrawItemIcon(uint iconId, float size, bool isHq = false)
    {
        var pos = ImGui.GetCursorScreenPos();
        DrawItemIconAt(iconId, size, pos, ImGui.GetWindowDrawList(), 1f, isHq);
        ImGui.Dummy(new Vector2(size, size));
    }

    /// <summary>
    /// Draws an icon slot at an explicit screen position. The placeholder vs texture decision
    /// goes through <see cref="IconSlotPolicy"/> so icon id 0, still-loading textures and
    /// failed lookups always render the fixed-size plate — never an empty cell, a per-frame
    /// texture request, or a crash.
    /// </summary>
    private void DrawItemIconAt(uint iconId, float size, Vector2 min, ImDrawListPtr drawList, float opacity, bool isHq = false)
    {
        var available = _icons.TryGetIcon(iconId, isHq, out var texture);
        var max = min + new Vector2(size, size);
        if (IconSlotPolicy.Decide(iconId, available) == IconSlotKind.Texture)
        {
            drawList.AddImageRounded(texture, min, max, Vector2.Zero, Vector2.One, LuminTheme.Col(LuminTheme.ImageTint, opacity), LuminTheme.S(LuminTheme.RadiusSm));
            return;
        }

        LuminDraw.RectFilled(drawList, min, max, LuminTheme.Col(LuminTheme.Widget, opacity), LuminTheme.S(LuminTheme.RadiusSm));
        LuminDraw.Rect(drawList, min, max, LuminTheme.Col(LuminTheme.Border, opacity), LuminTheme.S(LuminTheme.RadiusSm), 1f);
    }

    private static (LuminTone Tone, string Label) SourceTone(ItemCatalogEntry item)
    {
        var label = GetSourceLabel(item);
        var tone = item.IsCraftable
            ? LuminTone.Info
            : item.IsFish
                ? LuminTone.Accent
                : item.IsGatherable
                    ? LuminTone.Good
                    : LuminTone.Neutral;
        return (tone, label);
    }

    /// <summary>Right-aligned source tag for a search row; returns the tag width.</summary>
    private static float DrawSourceTag(ImDrawListPtr drawList, ItemCatalogEntry item, float rowTop, float rowHeight, float rightEdge, float opacity)
    {
        var (tone, label) = SourceTone(item);
        var height = ImGui.GetTextLineHeight() + LuminTheme.S(4);
        var width = LuminFeedback.ChipWidth(label);
        LuminFeedback.ChipAt(drawList, new Vector2(rightEdge - width, rowTop + (rowHeight - height) * 0.5f), label, tone, null, height, opacity);
        return width;
    }

    private static string GetSourceLabel(ItemCatalogEntry item)
        => item.IsCraftable && item.IsGatherable ? "制作 / 采集"
            : item.IsCraftable ? "制作"
            : item.IsFish ? "钓鱼"
            : item.IsGatherable ? "采集"
            : "购买";

    /// <summary>
    /// Strategy/plan errors carry raw item ids (the planning core has no name catalog);
    /// rewrite them to real names once, at the display boundary.
    /// </summary>
    // Status, timeline and plan messages are redrawn every frame; once the catalog is loaded
    // the rewrite of a given message never changes, so it is memoized (UI thread only).
    private readonly Dictionary<string, string> _itemNameRewriteCache = new(StringComparer.Ordinal);
    private Func<uint, string?>? _resolveItemName;

    private string? FormatItemNames(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        _resolveItemName ??= id => _itemCatalog.Find(id)?.Name;
        if (!_itemCatalog.IsInitialized)
        {
            _itemNameRewriteCache.Clear();
            return ItemIdTextRewriter.Rewrite(text, _resolveItemName);
        }

        if (_itemNameRewriteCache.TryGetValue(text, out var cached))
            return cached;

        if (_itemNameRewriteCache.Count >= 512)
            _itemNameRewriteCache.Clear();
        var rewritten = ItemIdTextRewriter.Rewrite(text, _resolveItemName)!;
        _itemNameRewriteCache[text] = rewritten;
        return rewritten;
    }

    private static bool CanAutomateItem(ItemCatalogEntry item)
        => item.HasAutomatedSource;

    private bool CanRequestCraftQuality(OrderDraft order)
        => order.SourceIntent is OrderSourceIntent.Automatic or OrderSourceIntent.Craft
           && _itemCatalog.Find(order.ItemId)?.IsCraftable == true;

    private bool CanRequestCollectable(OrderDraft order)
    {
        var item = _itemCatalog.Find(order.ItemId);
        if (item == null)
            return false;

        return order.SourceIntent is OrderSourceIntent.Automatic or OrderSourceIntent.Craft
                   && item.IsCraftable
               || order.SourceIntent == OrderSourceIntent.Gather
                   && item.IsGatherable
                   && !item.IsFish
                   && item.IsCollectable;
    }
}
