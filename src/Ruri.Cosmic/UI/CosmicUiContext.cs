using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using Item = Lumina.Excel.Sheets.Item;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Game;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.UI;

/// <summary>Shared state and helpers for the cosmic windows.</summary>
public sealed class CosmicUiContext
{
    private readonly ITextureProvider _textures;
    private readonly IDataManager _data;
    private readonly Dictionary<uint, string> _itemNames = [];
    private readonly Dictionary<uint, uint> _itemIcons = [];

    public CosmicUiContext(CosmicEngine engine, CosmicLog log, ITextureProvider textures, IDataManager data)
    {
        Engine = engine;
        Log = log;
        _textures = textures;
        _data = data;
    }

    public CosmicEngine Engine { get; }
    public CosmicLog Log { get; }
    public CosmicConfiguration Config => Engine.Config;
    public MissionCatalog Catalog => Engine.Catalog;
    public IDataManager Data => _data;

    public Action<ushort>? OpenDetail { get; set; }
    public Func<string?>? RedAlertText { get; set; }
    public Action? OpenOverlay { get; set; }
    public Action? OpenInfo { get; set; }
    public Action<string>? OpenMainPage { get; set; }

    public void Save() => Engine.Store.MarkDirty();

    public void SaveNow() => Engine.Store.SaveNow();

    public string ItemName(uint itemId)
    {
        if (itemId == 0)
            return "-";
        if (_itemNames.TryGetValue(itemId, out var n))
            return n;
        var row = _data.GetExcelSheet<Item>().GetRowOrDefault(itemId);
        n = row?.Name.ExtractText() is { Length: > 0 } s ? s : $"#{itemId}";
        _itemNames[itemId] = n;
        _itemIcons[itemId] = row?.Icon ?? 0;
        return n;
    }

    public uint ItemIcon(uint itemId)
    {
        if (!_itemIcons.TryGetValue(itemId, out var icon))
        {
            ItemName(itemId);
            icon = _itemIcons.GetValueOrDefault(itemId);
        }

        return icon;
    }

    public bool Icon(uint iconId, float size, bool grey = false)
    {
        if (iconId == 0)
        {
            ImGui.Dummy(new Vector2(size));
            return false;
        }

        var wrap = _textures.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrEmpty();
        var tint = grey ? new Vector4(0.5f, 0.5f, 0.5f, 0.8f) : Vector4.One;
        ImGui.Image(wrap.Handle, new Vector2(size), Vector2.Zero, Vector2.One, tint);
        return ImGui.IsItemHovered();
    }

    public bool IconButton(string id, uint iconId, float size, bool grey = false)
    {
        var wrap = _textures.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrEmpty();
        var tint = grey ? new Vector4(0.45f, 0.45f, 0.45f, 0.8f) : Vector4.One;
        ImGui.PushID(id);
        ImGui.Image(wrap.Handle, new Vector2(size), Vector2.Zero, Vector2.One, tint);
        var clicked = ImGui.IsItemClicked();
        ImGui.PopID();
        return clicked;
    }

    /// <summary>The mission board's gold medal (cut from ui/uld/WKSMission_hr1.tex); falls back to text.</summary>
    public void GoldMedal(float height)
    {
        var wrap = _textures.GetFromGame("ui/uld/WKSMission_hr1.tex").GetWrapOrDefault();
        if (wrap == null)
        {
            ImGui.TextColored(Gold, "金");
            return;
        }

        var uv0 = new Vector2(0.2347f, 0.35f);
        var uv1 = new Vector2(0.2959f, 0.65f);
        var aspect = (uv1.X - uv0.X) * wrap.Width / Math.Max(1f, (uv1.Y - uv0.Y) * wrap.Height);
        ImGui.Image(wrap.Handle, new Vector2(height * aspect, height), uv0, uv1);
    }

    public static unsafe bool MountUnlocked(uint mountId)
    {
        var ps = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        return ps != null && ps->IsMountUnlocked(mountId);
    }

    public static uint JobIcon(byte job) => 62100u + job;

    // Accent text colours; darker variants are used while the host's light theme is active so they
    // stay readable on light backgrounds.
    private static readonly Vector4 GoldDark = new(1f, 0.82f, 0.25f, 1f), GoldLight = new(0.66f, 0.47f, 0f, 1f);
    private static readonly Vector4 SilverDark = new(0.8f, 0.85f, 0.9f, 1f), SilverLight = new(0.38f, 0.43f, 0.5f, 1f);
    private static readonly Vector4 BronzeDark = new(0.85f, 0.55f, 0.3f, 1f), BronzeLight = new(0.6f, 0.34f, 0.12f, 1f);
    private static readonly Vector4 GreenDark = new(0.4f, 0.9f, 0.4f, 1f), GreenLight = new(0.1f, 0.52f, 0.2f, 1f);
    private static readonly Vector4 RedDark = new(0.95f, 0.35f, 0.35f, 1f), RedLight = new(0.78f, 0.14f, 0.14f, 1f);
    private static readonly Vector4 YellowDark = new(1f, 0.85f, 0.2f, 1f), YellowLight = new(0.62f, 0.45f, 0f, 1f);
    private static readonly Vector4 GreyDark = new(0.6f, 0.6f, 0.6f, 1f), GreyLight = new(0.42f, 0.42f, 0.42f, 1f);

    /// <summary>True while the host draws with a light theme (set by <see cref="BeginWindowStyle"/>).</summary>
    public static bool LightTheme { get; private set; }

    public static Vector4 Gold => LightTheme ? GoldLight : GoldDark;
    public static Vector4 Silver => LightTheme ? SilverLight : SilverDark;
    public static Vector4 Bronze => LightTheme ? BronzeLight : BronzeDark;
    public static Vector4 Green => LightTheme ? GreenLight : GreenDark;
    public static Vector4 Red => LightTheme ? RedLight : RedDark;
    public static Vector4 Yellow => LightTheme ? YellowLight : YellowDark;
    public static Vector4 Grey => LightTheme ? GreyLight : GreyDark;

    /// <summary>
    /// Host style for every cosmic window (ruri pushes its Lumin theme here). Returns a scope that
    /// <see cref="EndWindowStyle"/> disposes after the window has drawn.
    /// </summary>
    public Func<IDisposable?>? WindowStyle { get; set; }

    /// <summary>Whether the host theme is light; read when a window starts drawing.</summary>
    public Func<bool>? IsLightTheme { get; set; }

    public IDisposable? BeginWindowStyle()
    {
        LightTheme = IsLightTheme?.Invoke() == true;
        try
        {
            return WindowStyle?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn($"宇宙探索窗口主题应用失败：{ex.Message}");
            WindowStyle = null;
            return null;
        }
    }

    public static void EndWindowStyle(ref IDisposable? scope)
    {
        scope?.Dispose();
        scope = null;
    }

    public static void Tooltip(string text)
    {
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    /// <summary>Builds the tooltip text only while the item is hovered.</summary>
    public static void Tooltip(Func<string> text)
    {
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text());
    }

    // UI-only snapshots of native reads; at most 250 ms stale, never used by the engine.
    private const long UiCacheMs = 250;
    private readonly Dictionary<byte, (long At, ResearchInfo Info)> _research = [];
    private readonly Dictionary<byte, (long At, int? Value)> _mastery = [];

    public ResearchInfo Research(byte job)
    {
        var now = Environment.TickCount64;
        if (_research.TryGetValue(job, out var c) && now - c.At < UiCacheMs)
            return c.Info;
        var info = Engine.Game.Research(job);
        _research[job] = (now, info);
        return info;
    }

    public int? Mastery(byte job)
    {
        var now = Environment.TickCount64;
        if (_mastery.TryGetValue(job, out var c) && now - c.At < UiCacheMs)
            return c.Value;
        var value = Engine.Game.Mastery(job);
        _mastery[job] = (now, value);
        return value;
    }

    public static void HelpMarker(string text)
    {
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        Tooltip(text);
    }

    public static string TierName(TurnInTier t) => t switch
    {
        TurnInTier.Bronze => "铜",
        TurnInTier.Silver => "银",
        TurnInTier.Gold => "金",
        TurnInTier.Critical => "红警",
        TurnInTier.Master => "大师",
        TurnInTier.SequenceGold => "序列金",
        _ => "-",
    };

    public static Vector4 TierColor(TurnInTier t) => t switch
    {
        TurnInTier.Bronze => Bronze,
        TurnInTier.Silver => Silver,
        TurnInTier.Gold or TurnInTier.SequenceGold => Gold,
        TurnInTier.Critical => Red,
        TurnInTier.Master => new Vector4(0.75f, 0.5f, 1f, 1f),
        _ => Grey,
    };

    public static string GoalName(TurnInGoal g) => g switch
    {
        TurnInGoal.Gold => "金",
        TurnInGoal.Silver => "银",
        TurnInGoal.Bronze => "铜",
        TurnInGoal.MasterGold => "达金即交",
        TurnInGoal.MasterScore => "分数目标",
        TurnInGoal.MasterTimer => "计时结束交付",
        TurnInGoal.MasterCraftCount => "制作件数目标",
        _ => g.ToString(),
    };

    public static string ResearchTypeName(byte type) => type switch
    {
        1 => "I",
        2 => "II",
        3 => "III",
        4 => "IV",
        5 => "V",
        6 => "VI",
        7 => "VII",
        _ => "?",
    };

    public static Vector4 ResearchColor(byte type) => type switch
    {
        1 => new Vector4(0.45f, 0.75f, 1f, 1f),
        2 => new Vector4(0.45f, 1f, 0.6f, 1f),
        3 => new Vector4(1f, 0.85f, 0.4f, 1f),
        4 => new Vector4(1f, 0.55f, 0.4f, 1f),
        5 => new Vector4(0.85f, 0.5f, 1f, 1f),
        6 => new Vector4(0.5f, 1f, 1f, 1f),
        _ => new Vector4(1f, 0.6f, 0.85f, 1f),
    };

    public static string AgendaGoalName(AgendaGoal g) => g switch
    {
        AgendaGoal.None => "无",
        AgendaGoal.SinusToolMax => "憧憬湾工具满阶",
        AgendaGoal.PhaennaToolMax => "法恩娜工具满阶",
        AgendaGoal.OizysToolMax => "俄匊斯工具满阶",
        AgendaGoal.AuxesiaToolMax => "奥克塞西亚工具满阶",
        AgendaGoal.ToolXpFull => "工具经验满",
        AgendaGoal.Mastery => "熟练度",
        AgendaGoal.ResearchStage => "指定研究阶段",
        AgendaGoal.Cosmocredits => "宇宙信用点",
        AgendaGoal.PlanetCredits => "星球信用点",
        AgendaGoal.Dronebits => "无人机晶片",
        AgendaGoal.ClassLevel => "职业等级",
        AgendaGoal.ClassScore => "职业宇宙分",
        AgendaGoal.AllGold => "本星球任务全金",
        _ => g.ToString(),
    };

    public static string MoonName(uint territory) => MoonRegistry.ByTerritory(territory)?.ChineseName ?? territory.ToString();
}
