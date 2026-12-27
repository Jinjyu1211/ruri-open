using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 总汇: every feature as a tile (state, jump, search, what runs now) and 更新内容.
public sealed partial class MainWindow
{
    private const int OverviewFeatures = 0;
    private const int OverviewChangelog = 1;
    private const int OverviewRefreshMs = 500;
    private const int OverviewQuestRefreshMs = 30_000;

    private static readonly string[] OverviewTabLabels = ["功能总汇", "更新内容"];
    private static readonly FeatureGroup[] FeatureGroups = Enum.GetValues<FeatureGroup>();

    private int _overviewTab;
    private string _featureQuery = string.Empty;
    private IReadOnlyList<Feature> _featureResults = FeatureCatalog.All;
    private FeatureContext? _featureContext;
    private readonly Dictionary<string, FeatureStatus> _featureStatuses = [];
    private long _nextFeatureRefresh;
    private IReadOnlySet<uint>? _featureQuests;
    private Task? _featureQuestRead;
    private long _nextFeatureQuestRead;

    private Version? _pluginVersion;
    private string? _versionLabel;
    private string? _changelogSeenChecked;
    private bool _changelogUnseen;
    private readonly HashSet<ChangelogEntry> _changelogToggled = [];

    private Version PluginVersion => _pluginVersion ??= _host.PluginVersion;

    private string VersionLabel => _versionLabel ??= Changelog.Label(PluginVersion);

    private bool ChangelogUnseen
    {
        get
        {
            var seen = _configuration.ChangelogSeen ?? string.Empty;
            if (!ReferenceEquals(seen, _changelogSeenChecked))
            {
                _changelogSeenChecked = seen;
                _changelogUnseen = Changelog.HasUnseen(seen, Changelog.Entries, PluginVersion);
            }

            return _changelogUnseen;
        }
    }

    private void ShowChangelog()
    {
        _selectedNavTab = NavOverview;
        _overviewTab = OverviewChangelog;
    }

    private void DrawOverviewPage()
    {
        var available = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorPos();
        var pillsHeight = LuminTheme.SlotHeight(32f);
        var searchHeight = LuminTheme.SlotHeight(LuminTheme.SearchFieldHeight);
        var pillsWidth = MathF.Min(available, LuminTheme.S(230));
        var searching = _overviewTab == OverviewFeatures;
        var sideBySide = searching && available - pillsWidth >= LuminTheme.S(230);
        if (sideBySide)
            ImGui.SetCursorPos(new Vector2(start.X, start.Y + (searchHeight - pillsHeight) * 0.5f));
        if (LuminWidgets.ChoicePills("##overviewTabs", OverviewTabLabels, _overviewTab, width: pillsWidth) is { } tab)
            _overviewTab = tab;
        if (ChangelogUnseen && _overviewTab == OverviewFeatures)
        {
            var max = ImGui.GetItemRectMax();
            LuminFeedback.DotAt(ImGui.GetWindowDrawList(), new Vector2(max.X - LuminTheme.S(14), max.Y - pillsHeight * 0.5f), LuminTone.Accent);
        }

        if (searching)
        {
            if (sideBySide)
                ImGui.SetCursorPos(new Vector2(start.X + pillsWidth + LuminTheme.S(12), start.Y));
            var search = LuminWidgets.SearchField("##featureSearch", "搜索功能", ref _featureQuery, 40);
            if (search.Changed)
                _featureResults = FeatureCatalog.Search(_featureQuery);
            if (search.Submitted && _featureQuery.Trim().Length > 0 && _featureResults.Count > 0)
                OpenFeature(_featureResults[0]);
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        // The tiles scroll under the tabs and the search box.
        using (LuminScope.Id(_overviewTab))
        {
            if (ImGui.BeginChild("##overviewBody", Vector2.Zero, false))
            {
                if (_overviewTab == OverviewChangelog)
                    DrawChangelog();
                else
                    DrawFeatures();
            }

            ImGui.EndChild();
        }
    }

    // ===================== state =====================

    /// <summary>Rebuilt at most twice a second; every source is a cached status or a setting.</summary>
    private void RefreshFeatureStatuses()
    {
        var now = Environment.TickCount64;
        ReadFeatureQuests(now);
        if (_featureContext is not null && now < _nextFeatureRefresh)
            return;
        _nextFeatureRefresh = now + OverviewRefreshMs;
        _featureContext = BuildFeatureContext();
        foreach (var feature in FeatureCatalog.All)
            _featureStatuses[feature.Id] = FeatureStatusPolicy.Describe(feature, _featureContext);
    }

    private void ReadFeatureQuests(long now)
    {
        if (!GetUiGameState().IsLoggedIn)
        {
            _featureQuests = null;
            _nextFeatureQuestRead = 0;
            return;
        }

        if (now < _nextFeatureQuestRead || _featureQuestRead is { IsCompleted: false })
            return;
        _nextFeatureQuestRead = now + OverviewQuestRefreshMs;
        _featureQuestRead = Task.Run(async () =>
        {
            try
            {
                var read = await _host.ReadCompletedQuestsAsync(FeatureCatalog.Quests, CancellationToken.None).ConfigureAwait(false);
                RunOnUiThread(() => _featureQuests = read);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Feature quest read failed");
            }
        });
    }

    private FeatureContext BuildFeatureContext()
    {
        var missing = new Dictionary<FeatureNeed, string>();
        void Need(FeatureNeed need, bool there, string text)
        {
            if (!there)
                missing[need] = text;
        }

        const string NotLoaded = "没有加载";
        var cosmic = _host.CosmicStatus;
        Need(FeatureNeed.Hub, _host.Progression is not null, NotLoaded);
        Need(FeatureNeed.Quests, _host.Quests is not null, NotLoaded);
        Need(FeatureNeed.Island, _host.Island is not null, NotLoaded);
        Need(FeatureNeed.Cosmic, cosmic is { LiveEnabled: true }, cosmic is null ? NotLoaded : "Live 未开启");
        Need(FeatureNeed.QuestLeveling, _host.LevelingAvailable, "任务引擎没有加载");
        Need(FeatureNeed.GameData, _host.IsRecipeDataReady && _host.IsItemCatalogReady,
            _host.DataInitializationError is null ? "游戏数据读取中" : "游戏数据读取失败");
        Need(FeatureNeed.Gathering, Integration(Dependency.Gathering).Status.IsAvailable, "采集引擎不可用");
        Need(FeatureNeed.Fishing, Integration(Dependency.Fishing).Status.IsAvailable, "钓鱼引擎不可用");
        NeedPlugin(FeatureNeed.Vnavmesh, Dependency.Vnavmesh);
        NeedPlugin(FeatureNeed.OmniToolbox, Dependency.OmniToolbox);
        NeedPlugin(FeatureNeed.PromeRotation, Dependency.PromeRotation);

        void NeedPlugin(FeatureNeed need, Dependency dependency)
        {
            if (FeatureStatusPolicy.MissingPlugin(Integration(dependency).Status) is { } text)
                missing[need] = text;
        }

        var (available, total) = IntegrationOverviewPolicy.Count(Integrations());
        var details = new Dictionary<string, string>
        {
            ["presets"] = $"{_host.Presets.Count} 个方案",
            ["dohdol"] = $"目标 {_configuration.DohDolTargetLevel} 级",
            ["craft-settings"] = _configuration.LiveCraftingEnabled ? "本地制作已开启" : "本地制作已关闭",
            ["mode"] = UiText.OperationMode(_configuration.OperationMode),
            ["purchase"] = UiText.MarketPurchaseScope(_configuration.MarketPurchaseScope),
            ["world-travel"] = _configuration.UseDailyRoutinesWorldTravel ? "DailyRoutines" : "原生",
            ["interface"] = ThemePolicy.Label(_configuration.UiTheme),
            ["plugins"] = $"{available}/{total} 可用",
            ["changelog"] = VersionLabel,
        };
        if (_orders.Count > 0)
            details["orders"] = $"{_orders.Count} 项订单";
        if (_configuration.QuestListIds.Count > 0)
            details["quests"] = $"{_configuration.QuestListIds.Count} 个待做";
        if (!_configuration.IslandActions)
            details["island"] = "只读";
        if (_configuration.CleanRunGains)
            details["clean-gains"] = "背包快满时自动清理";

        var running = _host.IsOperationRunning
            ? FeatureCatalog.ForOperation(_host.ActiveOperationName, _configuration.OperationMode)
            : null;
        return new FeatureContext(running, cosmic?.Running == true, missing, _featureQuests, details);
    }

    // ===================== jumps =====================

    private void OpenFeature(Feature feature)
    {
        var target = feature.Target;
        _selectedNavTab = (int)target.Page;
        switch (target.Page)
        {
            case NavPage.Workspace:
                ShowWorkspaceTab(target.Tab);
                break;
            case NavPage.Delivery:
                _deliveryMode = (DeliveryMode)target.Tab;
                _deliveryUiMessage = string.Empty;
                break;
            case NavPage.Diagnostics:
                _diagnosticsTab = target.Tab;
                break;
            case NavPage.Overview:
                _overviewTab = target.Tab;
                break;
            case NavPage.Settings when target.Section is { } section:
                ShowSettingsSection(section);
                break;
        }

        LuminLayout.FocusCard(target.Card);
    }

    // ===================== tiles =====================

    private void DrawFeatures()
    {
        RefreshFeatureStatuses();
        DrawRunningStrip();
        if (ChangelogUnseen)
        {
            if (LuminFeedback.Banner("changelog-unseen", LuminTone.Info, "有新的更新内容", "查看", FontAwesomeIcon.Bullhorn))
                ShowChangelog();
            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        if (_featureResults.Count == 0)
        {
            LuminWidgets.EmptyState("没有找到", _featureQuery.Trim(), FontAwesomeIcon.Search);
            return;
        }

        var first = true;
        foreach (var group in FeatureGroups)
        {
            var any = false;
            foreach (var feature in _featureResults)
                any |= feature.Group == group;
            if (!any)
                continue;
            if (!first)
                LuminLayout.Gap(2f);
            first = false;
            LuminWidgets.SectionHeading(FeatureCatalog.GroupLabel(group), FeatureGroupIcon(group));
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() - LuminTheme.S(6));
            DrawFeatureGroup(group);
        }
    }

    private void DrawFeatureGroup(FeatureGroup group)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var gap = LuminTheme.S(8);
        var minimum = LuminTheme.S(158);
        var columns = Math.Clamp((int)((width + gap) / (minimum + gap)), 1, 7);
        var size = new Vector2(MathF.Floor((width - gap * (columns - 1)) / columns), ImGui.GetTextLineHeight() * 2f + LuminTheme.S(18));
        var column = 0;
        foreach (var feature in _featureResults)
        {
            if (feature.Group != group)
                continue;
            if (column > 0 && column < columns)
                ImGui.SameLine(0, gap);
            else
                column = 0;
            DrawFeatureTile(feature, size);
            column++;
        }
    }

    private const string TestingLabel = "测试";

    private void DrawFeatureTile(Feature feature, Vector2 size)
    {
        var status = _featureStatuses.GetValueOrDefault(feature.Id);
        var min = ImGui.GetCursorScreenPos();
        var max = min + size;
        var clicked = ImGui.InvisibleButton("##feature-" + feature.Id, size);
        var hovered = ImGui.IsItemHovered();
        var focused = ImGui.IsItemFocused();
        if (clicked)
            OpenFeature(feature);
        if (!ImGui.IsRectVisible(min, max))
            return;

        var draw = ImGui.GetWindowDrawList();
        var rounding = LuminTheme.S(LuminTheme.RadiusMd);
        var fill = status.Running
            ? LuminPalette.Soft(LuminTone.Info, 0.16f, LuminTheme.Card)
            : hovered ? LuminPalette.Mix(LuminTheme.Card, LuminTheme.Widget, 0.8f) : LuminTheme.Card;
        LuminDraw.RectFilled(draw, min, max, LuminTheme.Col(fill), rounding);
        var border = status.Running ? LuminPalette.WithAlpha(LuminTheme.StatusInfo, 0.8f)
            : hovered || focused ? LuminTheme.BorderStrong
            : LuminTheme.Border;
        LuminDraw.Rect(draw, min, max, LuminTheme.Col(border), rounding, 1f);

        var iconRight = min.X + LuminTheme.S(38);
        LuminDraw.IconClipped(
            draw,
            new Vector2(min.X + LuminTheme.S(8), min.Y),
            new Vector2(iconRight - LuminTheme.S(2), max.Y),
            LuminTheme.Col(status.Running ? LuminTheme.StatusInfo : hovered ? LuminTheme.Accent : LuminTheme.TextMuted),
            FeatureIcon(feature),
            new Vector2(0.5f, 0.5f));

        var line = ImGui.GetTextLineHeight();
        var top = min.Y + MathF.Round((size.Y - line * 2f - LuminTheme.S(2)) * 0.5f);
        var left = iconRight + LuminTheme.S(4);
        var right = max.X - LuminTheme.S(8);
        draw.AddText(new Vector2(left, top), LuminTheme.Col(LuminTheme.TextPrimary), LuminWidgets.Ellipsize(feature.Name, right - left));
        if (feature.Testing)
        {
            var tagLeft = left + ImGui.CalcTextSize(feature.Name).X + LuminTheme.S(6);
            if (tagLeft + ImGui.CalcTextSize(TestingLabel).X <= right)
                draw.AddText(new Vector2(tagLeft, top), LuminTheme.Col(LuminPalette.ToneText(LuminTone.Warn)), TestingLabel);
        }

        var statusTop = top + line + LuminTheme.S(2);
        var textLeft = left;
        if (status.Running || status.Tone is LuminTone.Good or LuminTone.Warn)
        {
            LuminFeedback.DotAt(draw, new Vector2(left + LuminTheme.S(4), statusTop + line * 0.5f), status.Tone, status.Running);
            textLeft += LuminTheme.S(13);
        }

        var text = status.Text ?? string.Empty;
        var shown = LuminWidgets.Ellipsize(text, right - textLeft);
        var color = status.Tone is LuminTone.Good or LuminTone.Neutral ? LuminTheme.TextMuted : LuminPalette.ToneText(status.Tone);
        draw.AddText(new Vector2(textLeft, statusTop), LuminTheme.Col(color), shown);

        if (hovered && shown.Length != text.Length)
            ImGui.SetTooltip(text);
    }

    // ===================== running =====================

    private void DrawRunningStrip()
    {
        var running = _host.IsOperationRunning;
        var cosmic = _featureContext?.CosmicRunning == true;
        if (!running && !cosmic)
            return;

        using (LuminLayout.Card(
                   "overview-running",
                   fill: LuminPalette.Soft(LuminTone.Info, 0.10f, LuminTheme.Card),
                   border: LuminPalette.WithAlpha(LuminTheme.StatusInfo, 0.55f),
                   padding: new Vector2(12, 8)))
        {
            if (running)
            {
                var status = _host.ActiveOperationStatus;
                var stopping = status?.IsStopping == true;
                var feature = FeatureCatalog.ForOperation(_host.ActiveOperationName, _configuration.OperationMode);
                var progress = !string.IsNullOrWhiteSpace(status?.Phase) ? status.Phase
                    : _host.Progression?.Status ?? _statusMessage;
                var name = ActiveOperationDisplayName;
                if (RunningRow("operation", name, progress, feature, stopping))
                {
                    _host.CancelActiveOperation();
                    _statusMessage = "已请求停止，正在等待当前操作退出…";
                    LuminShell.ToastShow("已请求停止", LuminShell.ToastKind.Warning);
                }

                if (_host.Progression?.LogRun is { Finished: false, Total: > 0 } log && feature?.Id is "gather-log" or "craft-log")
                    LuminFeedback.ProgressBar((float)log.Index / log.Total, LuminTheme.StatusInfo, LuminTheme.S(6));
            }

            if (cosmic && RunningRow("cosmic", "宇宙探索", _host.CosmicStatus?.StatusText, FeatureCatalog.Find("cosmic"), false))
            {
                _host.StopCosmic();
                _statusMessage = "已请求停止宇宙探索。";
                LuminShell.ToastShow("已请求停止宇宙探索", LuminShell.ToastKind.Warning);
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
    }

    /// <summary>Name, progress, 查看 and 停止 of one running thing; true when 停止 was pressed.</summary>
    private bool RunningRow(string id, string name, string? progress, Feature? feature, bool stopping)
    {
        using var scope = LuminScope.Id(id);
        var available = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorPos();
        var height = LuminTheme.SmallButtonHeight;
        var stopLabel = stopping ? "停止中…" : "停止";
        var stopWidth = LuminButtons.Width(stopLabel, FontAwesomeIcon.Stop);
        var openWidth = feature is null ? 0f : LuminButtons.Width("查看", FontAwesomeIcon.ArrowRight) + LuminTheme.S(8);
        var line = ImGui.GetTextLineHeight();
        var draw = ImGui.GetWindowDrawList();
        var screen = ImGui.GetCursorScreenPos();
        LuminFeedback.DotAt(draw, new Vector2(screen.X + LuminTheme.S(6), screen.Y + height * 0.5f), LuminTone.Info, true);

        var textWidth = MathF.Max(LuminTheme.S(60), available - LuminTheme.S(18) - stopWidth - openWidth - LuminTheme.S(10));
        var nameWidth = MathF.Min(ImGui.CalcTextSize(name).X, textWidth);
        ImGui.SetCursorPos(new Vector2(start.X + LuminTheme.S(18), start.Y + (height - line) * 0.5f));
        LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, name, textWidth);
        var rest = textWidth - nameWidth - LuminTheme.S(10);
        if (!string.IsNullOrWhiteSpace(progress) && rest > LuminTheme.S(40))
        {
            ImGui.SetCursorPos(new Vector2(start.X + LuminTheme.S(18) + nameWidth + LuminTheme.S(10), start.Y + (height - line) * 0.5f));
            LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, FormatItemNames(progress) ?? string.Empty, rest);
        }

        ImGui.SetCursorPos(new Vector2(start.X + available - stopWidth - openWidth, start.Y));
        if (openWidth > 0)
        {
            if (LuminButtons.Button("run-open", "查看", FontAwesomeIcon.ArrowRight, LuminButtonKind.Ghost, openWidth - LuminTheme.S(8), height))
                OpenFeature(feature!);
            ImGui.SameLine(0, LuminTheme.S(8));
        }

        return LuminButtons.Button("run-stop", stopLabel, FontAwesomeIcon.Stop, LuminButtonKind.Warning, stopWidth, height, enabled: !stopping);
    }

    // ===================== 更新内容 =====================

    private void DrawChangelog()
    {
        var entries = Changelog.Entries;
        if (ChangelogUnseen)
        {
            _configuration.ChangelogSeen = Changelog.Stamp(entries, PluginVersion);
            _host.SaveConfiguration();
        }

        if (entries.Count == 0)
        {
            LuminWidgets.EmptyState("没有更新内容", VersionLabel, FontAwesomeIcon.Bullhorn);
            return;
        }

        for (var i = 0; i < entries.Count; i++)
            DrawChangelogEntry(entries, i);
    }

    private void DrawChangelogEntry(IReadOnlyList<ChangelogEntry> entries, int index)
    {
        var entry = entries[index];
        using var card = LuminLayout.Card("changelog-" + index, padding: new Vector2(12, 8));
        var expanded = index == 0 != _changelogToggled.Contains(entry);
        var current = Changelog.IsCurrent(entry, entries, PluginVersion);
        var title = Changelog.Title(entry, entries, PluginVersion);

        var height = LuminTheme.SmallButtonHeight;
        var width = ImGui.GetContentRegionAvail().X;
        var min = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##toggle", new Vector2(width, height)) && !_changelogToggled.Add(entry))
            _changelogToggled.Remove(entry);
        var hovered = ImGui.IsItemHovered();
        var draw = ImGui.GetWindowDrawList();
        var line = ImGui.GetTextLineHeight();
        var y = MathF.Round(min.Y + (height - line) * 0.5f);
        LuminDraw.IconClipped(
            draw,
            min,
            min + new Vector2(LuminTheme.S(16), height),
            LuminTheme.Col(hovered ? LuminTheme.TextPrimary : LuminTheme.TextMuted),
            expanded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight,
            new Vector2(0.5f, 0.5f));
        var x = min.X + LuminTheme.S(24);
        draw.AddText(new Vector2(x, y), LuminTheme.Col(hovered || expanded ? LuminTheme.TextPrimary : LuminTheme.TextSecondary), title);
        x += ImGui.CalcTextSize(title).X + LuminTheme.S(10);
        var chipTop = min.Y + (height - line - LuminTheme.S(4)) * 0.5f;
        if (current)
            x += LuminFeedback.ChipAt(draw, new Vector2(x, chipTop), "当前", LuminTone.Accent) + LuminTheme.S(8);
        else if (entry.Version is null)
            x += LuminFeedback.ChipAt(draw, new Vector2(x, chipTop), "未发布", LuminTone.Neutral) + LuminTheme.S(8);
        if (entry.Date.Length > 0)
            draw.AddText(new Vector2(MathF.Max(x, min.X + width - ImGui.CalcTextSize(entry.Date).X), y), LuminTheme.Col(LuminTheme.TextMuted), entry.Date);

        if (!expanded)
            return;
        foreach (var (label, lines) in entry.Groups)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Chip(label, label switch { "新增" => LuminTone.Good, "优化" => LuminTone.Info, _ => LuminTone.Warn });
            foreach (var text in lines)
                ChangelogLine(text);
        }
    }

    private static void ChangelogLine(string text)
    {
        var pos = ImGui.GetCursorScreenPos();
        LuminDraw.CircleFilled(
            ImGui.GetWindowDrawList(),
            new Vector2(pos.X + LuminTheme.S(8), MathF.Round(pos.Y + ImGui.GetTextLineHeight() * 0.5f)),
            LuminTheme.S(2),
            LuminTheme.Col(LuminTheme.TextMuted),
            12);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + LuminTheme.S(18));
        LuminWidgets.TextWrapped(LuminTheme.TextSecondary, text);
    }

    // ===================== icons =====================

    private static FontAwesomeIcon FeatureGroupIcon(FeatureGroup group) => group switch
    {
        FeatureGroup.Production => FontAwesomeIcon.Hammer,
        FeatureGroup.Gathering => FontAwesomeIcon.Leaf,
        FeatureGroup.LevelingAndQuests => FontAwesomeIcon.MapSigns,
        FeatureGroup.Dailies => FontAwesomeIcon.CalendarDay,
        FeatureGroup.Exchange => FontAwesomeIcon.ExchangeAlt,
        FeatureGroup.Firmament => FontAwesomeIcon.Cloud,
        FeatureGroup.CosmicAndRelic => FontAwesomeIcon.Rocket,
        FeatureGroup.Items => FontAwesomeIcon.Boxes,
        _ => FontAwesomeIcon.Cog,
    };

    private static FontAwesomeIcon FeatureIcon(Feature feature) => feature.Id switch
    {
        "orders" => FontAwesomeIcon.ClipboardList,
        "plan" => FontAwesomeIcon.Tasks,
        "monitor" => FontAwesomeIcon.Heartbeat,
        "craft-log" => FontAwesomeIcon.BookOpen,
        "profit" => FontAwesomeIcon.ChartLine,
        "presets" => FontAwesomeIcon.Bookmark,
        "history" => FontAwesomeIcon.History,
        "craft-settings" => FontAwesomeIcon.Utensils,
        "solver" => FontAwesomeIcon.Brain,
        "gather" => FontAwesomeIcon.Seedling,
        "gather-log" => FontAwesomeIcon.BookOpen,
        "fishing" => FontAwesomeIcon.Fish,
        "dohdol" => FontAwesomeIcon.ArrowUp,
        "trade-quests" => FontAwesomeIcon.University,
        "combat-leveling" => FontAwesomeIcon.ShieldAlt,
        "quests" => FontAwesomeIcon.ListOl,
        "quest-search" => FontAwesomeIcon.Search,
        "quest-journal" => FontAwesomeIcon.Book,
        "quest-settings" => FontAwesomeIcon.SlidersH,
        "allied" => FontAwesomeIcon.Handshake,
        "gc-supply" => FontAwesomeIcon.Flag,
        "leves" => FontAwesomeIcon.Scroll,
        "custom-delivery" => FontAwesomeIcon.UserFriends,
        "collectables" => FontAwesomeIcon.Route,
        "exchange" => FontAwesomeIcon.ExchangeAlt,
        "balances" => FontAwesomeIcon.Coins,
        "firmament" => FontAwesomeIcon.Landmark,
        "diadem" => FontAwesomeIcon.Cloud,
        "lottery" => FontAwesomeIcon.TicketAlt,
        "fete" => FontAwesomeIcon.Gift,
        "cosmic" => FontAwesomeIcon.Rocket,
        "cosmic-relic" => FontAwesomeIcon.Satellite,
        "relic-tools" => FontAwesomeIcon.Tools,
        "island" => FontAwesomeIcon.UmbrellaBeach,
        "delivery" => FontAwesomeIcon.Truck,
        "listing" => FontAwesomeIcon.Store,
        "retainer" => FontAwesomeIcon.Users,
        "reprice" => FontAwesomeIcon.Tags,
        "reduction" => FontAwesomeIcon.Gem,
        "desynth" => FontAwesomeIcon.Recycle,
        "clean-gains" => FontAwesomeIcon.Broom,
        "mode" => FontAwesomeIcon.PlayCircle,
        "maintenance" => FontAwesomeIcon.Wrench,
        "purchase" => FontAwesomeIcon.ShoppingCart,
        "world-travel" => FontAwesomeIcon.Globe,
        "interface" => FontAwesomeIcon.Palette,
        "plugins" => FontAwesomeIcon.Plug,
        "json" => FontAwesomeIcon.Code,
        "changelog" => FontAwesomeIcon.ListUl,
        _ => FeatureGroupIcon(feature.Group),
    };
}
