using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Game;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;
using Ruri.Cosmic.UI;
using Ruri.Fishing;

namespace Ruri.Cosmic;

/// <summary>Dalamud services the cosmic module needs (injected by the plugin).</summary>
public sealed record CosmicServices(
    IDalamudPluginInterface PluginInterface,
    IFramework Framework,
    IClientState ClientState,
    IObjectTable Objects,
    ICondition Condition,
    IGameGui GameGui,
    ITargetManager Targets,
    IChatGui Chat,
    IDataManager Data,
    ITextureProvider Textures,
    IPluginLog Log,
    ICommandManager Commands,
    IGameConfig? GameConfig);

/// <summary>
/// Composition root for cosmic exploration: builds the catalog from the client sheets, the engine,
/// windows, the <c>/rcosmic</c> command and ruri-namespaced IPC, and ticks the engine every frame.
/// </summary>
public sealed class CosmicModule : IDisposable
{
    public const string Command = "/rcosmic";
    private const string IpcPrefix = "Ruri.Cosmic.";

    private readonly CosmicServices _s;
    private readonly CosmicSideEffects _effects;
    private readonly List<Action> _unregister = [];
    private bool _disposed;

    public CosmicModule(CosmicServices services, ICosmicCrafter crafter, InPlaceFisherPort fisherPort, Func<FishingActionSettings> fishingSettings, WindowSystem windows)
    {
        _s = services;
        var configDir = services.PluginInterface.GetPluginConfigDirectory();
        Log = new CosmicLog(services.Log);
        Store = new CosmicConfigStore(Path.Combine(configDir, "ruri-cosmic.json"), Log.Warn);

        var catalog = LuminaMissionSource.Load(services.Data, Log.Warn);
        var scores = LoadScores(configDir);
        var routes = new RouteStore(Path.Combine(configDir, "cosmic-routes"));
        var spots = new FishingSpotStore(Path.Combine(configDir, "cosmic-fishing-spots.json"));
        IReadOnlyDictionary<uint, CriticalSpot> criticalSpots = new Dictionary<uint, CriticalSpot>();
        try
        {
            // Built-in recorded data first; the user's route folder overrides the same route ids.
            foreach (var r in IceData.ParseRoutes(Resource("ice.gather-routes.json")))
                routes.Put(r);
            spots.LoadBuiltIn(IceData.MatchFishingAreas(IceData.ParseFishing(Resource("ice.fishing-spots.json")), catalog));
            criticalSpots = IceData.ParseCriticalSpots(Resource("ice.red-alert-spots.json"));
        }
        catch (Exception ex)
        {
            Log.Warn($"内置宇宙探索数据读取失败（会改为边跑边学）：{ex.Message}");
        }

        routes.LoadUserDirectory(Log.Warn);
        if (CosmicConfigMigration.PatchForCatalog(Store.Config, catalog, FishingStrategies.Has))
            Store.SaveNow();

        Game = new CosmicGame(services.ClientState, services.Objects, services.Condition, services.GameGui, services.Targets,
            services.Chat, services.Data, services.PluginInterface, services.GameConfig, Log.Error);
        _effects = new CosmicSideEffects(services.PluginInterface, Log.Warn);
        var pi = services.PluginInterface;
        var running = pi.GetIpcSubscriber<bool>("MissFisher.Manager.IsRunning");
        var paused = pi.GetIpcSubscriber<bool>("MissFisher.Manager.AngleWindowState.IsPaused");
        var preparing = pi.GetIpcSubscriber<bool>("MissFisher.Manager.AngleWindowState.IsAutoPreparing");
        var waiting = pi.GetIpcSubscriber<bool>("MissFisher.Manager.AngleWindowState.IsWaiting");
        MfState ReadMf()
        {
            if (!services.Commands.Commands.ContainsKey("/mf")) return MfState.Missing;
            return MissFisherRouter.ReadSession(running.InvokeFunc, paused.InvokeFunc,
                preparing.InvokeFunc, waiting.InvokeFunc);
        }

        var fisher = new MissFisherRouter(new CosmicFisherBridge(fisherPort, fishingSettings),
            () => Store.Config, ReadMf, line => services.Commands.ProcessCommand(line), () => DateTime.UtcNow, s => Log.Info(s));
        Engine = new CosmicEngine(Game, new VnavmeshNavigation(services.PluginInterface), crafter, fisher,
            Store, catalog, scores, routes, spots, new SystemClock(), Log, _effects)
        {
            LiveEnabled = Store.Config.LiveEnabled,
            CriticalSpots = criticalSpots,
        };

        _redAlerts = new RedAlertCatalog(services.Data);
        var ctx = new CosmicUiContext(Engine, Log, services.Textures, services.Data) { RedAlertText = () => _redAlertText };
        Ui = ctx;
        Main = new CosmicMainWindow(ctx)
        {
            LiveToggled = live =>
            {
                Store.Config.LiveEnabled = live;
                Store.SaveNow();
            },
            PlaySound = _effects.PlayStopSound,
            DependencyProbe = Dependencies,
            NotificationMasterProbe = () => _effects.NotificationMasterAvailable,
        };
        Overlay = new CosmicOverlay(ctx);
        Detail = new MissionDetailWindow(ctx, Main);
        Info = new CosmicInfoWindow(ctx);
        ctx.OpenDetail = id => Detail.Show(id);
        ctx.OpenOverlay = () => Overlay.IsOpen = true;
        ctx.OpenInfo = () => Info.IsOpen = true;
        ctx.OpenMainPage = Main.OpenPage;
        windows.AddWindow(Main);
        windows.AddWindow(Overlay);
        windows.AddWindow(Detail);
        windows.AddWindow(Info);
        _windows = windows;
        Engine.OverlayVisibilityRequested += open => Overlay.IsOpen = open;

        _debug = new CosmicDebugDraw(Engine, Game, services.GameGui);
        services.PluginInterface.UiBuilder.Draw += _debug.Draw;
        services.Framework.Update += OnUpdate;
        services.Commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "琉璃宇宙探索。/rcosmic help 查看子命令。",
            ShowInHelp = true,
        });
        RegisterIpc();
        Log.Info($"宇宙探索任务字典：{catalog.Count} 个任务，路线 {routes.Count} 条，内置钓场 {spots.BuiltInCount} 个，红警地点 {criticalSpots.Count} 个，"
            + $"基础分 {scores.Count} 条，学习分 {Store.Config.LearnedScores.Count} 条。");
    }

    private readonly WindowSystem _windows;
    private readonly CosmicDebugDraw _debug;
    private readonly RedAlertCatalog _redAlerts;
    private (uint, uint) _lastAlert;
    private string? _redAlertText;
    private DateTime _alertCheckedAt;

    public CosmicEngine Engine { get; }
    public CosmicGame Game { get; }
    public CosmicConfigStore Store { get; }
    public CosmicLog Log { get; }
    public CosmicMainWindow Main { get; }

    /// <summary>Shared UI context (the host sets its window style here).</summary>
    public CosmicUiContext Ui { get; }
    public CosmicOverlay Overlay { get; }
    public MissionDetailWindow Detail { get; }
    public CosmicInfoWindow Info { get; }

    private static string Resource(string name)
    {
        using var stream = typeof(CosmicModule).Assembly.GetManifestResourceStream("Ruri.Cosmic.Data." + name)
            ?? throw new FileNotFoundException(name);
        return new StreamReader(stream).ReadToEnd();
    }

    /// <summary>Base scores: recorded table, then ruri's own JSON table, then the user's file (later wins).</summary>
    private static MissionScoreTable LoadScores(string configDir)
    {
        var table = new MissionScoreTable();
        try
        {
            table = IceData.ParseScoresCsv(Resource("ice.mission-base-scores.csv"));
            table.Overlay(MissionScoreTable.Parse(Resource("mission_scores.json")));
            var user = Path.Combine(configDir, "cosmic-mission-scores.json");
            if (File.Exists(user))
                table.Overlay(MissionScoreTable.Parse(File.ReadAllText(user)));
        }
        catch
        {
            // a bad score file only loses base scores; learning still works
        }

        return table;
    }

    private void OnUpdate(IFramework framework)
    {
        if (_disposed)
            return;
        try
        {
            Engine.Tick();
            CheckRedAlert();
        }
        catch (Exception ex)
        {
            Log.Error($"宇宙探索帧处理异常：{ex.Message}");
            Engine.Stop("内部错误，已停止（详见日志）。");
        }
    }

    /// <summary>Red alert hint (once per announcement) from the emergency sheets.</summary>
    private void CheckRedAlert()
    {
        var now = DateTime.UtcNow;
        if (now - _alertCheckedAt < TimeSpan.FromSeconds(1))
            return;
        _alertCheckedAt = now;
        if (!MoonRegistry.IsCosmicTerritory(Game.TerritoryId) || Game.AnnounceState is not (1 or 2))
        {
            _redAlertText = null;
            _lastAlert = default;
            return;
        }

        var info = Game.AnnounceInfo;
        if (info == _lastAlert)
            return;
        _lastAlert = info;
        if (_redAlerts.Get(info.Row, info.SubRow) is not { } e)
            return;
        _redAlertText = (Game.AnnounceState == 1 ? "红警即将开始 · " : "红警进行中 · ") + RedAlertCatalog.Hint(e, Engine.Catalog);
        Game.Print(_redAlertText);
    }

    public IReadOnlyList<(string Name, string Purpose, bool Required, bool Available, string? Status)> Dependencies()
    {
        var plugin = _s.PluginInterface.InstalledPlugins.FirstOrDefault(p =>
            string.Equals(p.InternalName, "MissFisher", StringComparison.OrdinalIgnoreCase));
        var mf = ((MissFisherRouter)Engine.Fisher).DependencyStatus(plugin != null, plugin?.IsLoaded == true);
        return
        [
            (Game.IsPluginLoaded("Navex") ? "Navex" : Game.IsPluginLoaded("vnavmesh") ? "vnavmesh" : "Navex / vnavmesh", "寻路（采集、钓鱼、Hub 活动）", true,
                Game.IsPluginLoaded("Navex") || Game.IsPluginLoaded("vnavmesh"), null),
            ("MissFisher (MF)", "捕鱼人宇宙探索任务预设", Store.Config.FishingEngine == CosmicFishingEngine.MissFisherOnly, mf.Available, mf.Label),
            ("Stylist", "练级/研究交付后重新装备工具", false, _effects.StylistAvailable, null),
            ("NotificationMaster", "停止时通知", false, _effects.NotificationMasterAvailable, null),
            ("TextAdvance", "接/放弃任务时自动暂停", false, Game.IsPluginLoaded("TextAdvance"), null),
            ("YesAlready", "接/放弃任务时自动暂停", false, Game.IsPluginLoaded("YesAlready"), null),
            ("PandorasBox", "运行期间临时关闭冲突特性", false, Game.IsPluginLoaded("PandorasBox"), null),
        ];
    }

    // ---------------------------------------------------------------- commands

    private void OnCommand(string command, string args)
    {
        var parts = args.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : string.Empty;
        var rest = parts.Length > 1 ? parts[1] : string.Empty;
        var cfg = Store.Config;
        switch (verb)
        {
            case "":
                Main.Toggle();
                break;
            case "s" or "settings":
                Main.OpenPage("misc");
                break;
            case "i" or "info":
                Info.IsOpen = true;
                break;
            case "start":
                Engine.Start();
                break;
            case "stop":
                Engine.Stop("命令停止。");
                break;
            case "overlay":
                Overlay.IsOpen = true;
                break;
            case "clear":
                MissionToggles.ClearAll(cfg);
                Store.SaveNow();
                break;
            case "add" or "remove" or "toggle" or "only":
            {
                var ids = MissionToggles.ParseIds(rest, Engine.Catalog);
                if (ids.Count == 0)
                {
                    Game.PrintError("没有可识别的任务 ID。");
                    return;
                }

                if (verb == "only")
                    MissionToggles.Only(cfg, Engine.Catalog, ids);
                else
                    foreach (var id in ids)
                    {
                        if (verb == "add") MissionToggles.SetEnabled(cfg, Engine.Catalog, id, true);
                        else if (verb == "remove") MissionToggles.SetEnabled(cfg, Engine.Catalog, id, false);
                        else MissionToggles.Toggle(cfg, Engine.Catalog, id);
                    }

                Store.SaveNow();
                Game.Print($"已处理 {ids.Count} 个任务。");
                break;
            }

            case "flag":
            {
                var ids = MissionToggles.ParseIds(rest, Engine.Catalog);
                if (ids.Count == 0 || !MoonRegistry.IsCosmicTerritory(Game.TerritoryId) || Engine.Catalog.Get(ids[0]) is not { MarkerRadius: > 0 } m)
                {
                    Game.PrintError("只能在宇宙探索区域里标出有区域数据的任务。");
                    return;
                }

                Game.ShowMissionCircle(m, m.IsCritical);
                break;
            }

            case "exportscores":
            {
                // Developer helper: missions without a base score, Bronze threshold as a placeholder.
                var path = Path.Combine(_s.PluginInterface.GetPluginConfigDirectory(), "cosmic-mission-scores-missing.json");
                var missing = Engine.Scores.MissingPlaceholders(Engine.Catalog);
                File.WriteAllText(path, MissionScoreTable.Serialize(missing));
                Game.Print($"已导出 {missing.Count} 个缺少基础分的任务（以铜牌门槛占位）：{path}");
                break;
            }

            default:
                Game.Print($"{Command}：主窗口 | s 设置 | i 信息 | start | stop | overlay | clear | add/remove/toggle/only <ID…> | flag <ID> | exportscores | help");
                break;
        }
    }

    // ---------------------------------------------------------------- IPC (ruri's own names)

    private void RegisterIpc()
    {
        var pi = _s.PluginInterface;
        void Func<T>(string name, Func<T> f)
        {
            var p = pi.GetIpcProvider<T>(IpcPrefix + name);
            p.RegisterFunc(f);
            _unregister.Add(p.UnregisterFunc);
        }

        void Func1<T1, T>(string name, Func<T1, T> f)
        {
            var p = pi.GetIpcProvider<T1, T>(IpcPrefix + name);
            p.RegisterFunc(f);
            _unregister.Add(p.UnregisterFunc);
        }

        void Func2<T1, T2, T>(string name, Func<T1, T2, T> f)
        {
            var p = pi.GetIpcProvider<T1, T2, T>(IpcPrefix + name);
            p.RegisterFunc(f);
            _unregister.Add(p.UnregisterFunc);
        }

        Func("IsRunning", () => Engine.IsRunning);
        Func("Start", () => Engine.Start());
        Func("Stop", () =>
        {
            Engine.Stop("IPC 停止。");
            return true;
        });
        Func("State", () => CosmicEngine.StateName(Engine.State));
        Func("CurrentMission", () => (int)Game.CurrentMissionId);
        Func1<string, bool>("EnableMissions", text => ApplyIds(text, (c, id) => MissionToggles.SetEnabled(c, Engine.Catalog, id, true)));
        Func1<string, bool>("DisableMissions", text => ApplyIds(text, (c, id) => MissionToggles.SetEnabled(c, Engine.Catalog, id, false)));
        Func1<string, bool>("ToggleMissions", text => ApplyIds(text, (c, id) => MissionToggles.Toggle(c, Engine.Catalog, id)));
        Func1<string, bool>("OnlyMissions", text =>
        {
            var ids = MissionToggles.ParseIds(text, Engine.Catalog);
            MissionToggles.Only(Store.Config, Engine.Catalog, ids);
            Store.SaveNow();
            return ids.Count > 0;
        });
        Func("ClearMissions", () =>
        {
            MissionToggles.ClearAll(Store.Config);
            Store.SaveNow();
            return true;
        });
        Func1<int, bool>("ShowMission", id => Engine.Catalog.Get((uint)id) is { } m && Game.ShowMissionCircle(m, m.IsCritical));
        Func2<string, bool, bool>("SetFlag", (name, value) =>
        {
            var c = Store.Config;
            switch (name)
            {
                case "AcceptOnly": c.AcceptOnly = value; break;
                case "StopAfterCurrent": Engine.StopAfterCurrent = value; return true;
                case "StopOnCosmocredits": c.Stop.Cosmocredits = value; break;
                case "StopOnPlanetCredits": c.Stop.PlanetCredits = value; break;
                case "ResearchMode": c.Mode = value ? RunMode.Research : RunMode.Standard; break;
                default: return false;
            }

            Store.SaveNow();
            return true;
        });
        Func2<string, int, bool>("SetValue", (name, value) =>
        {
            var c = Store.Config;
            switch (name)
            {
                case "CosmocreditCap": c.Stop.CosmocreditCap = Math.Clamp(value, 0, 30000); break;
                case "PlanetCreditCap": c.Stop.PlanetCreditCap = Math.Clamp(value, 0, 10000); break;
                default: return false;
            }

            Store.SaveNow();
            return true;
        });
    }

    private bool ApplyIds(string text, Action<CosmicConfiguration, ushort> apply)
    {
        var ids = MissionToggles.ParseIds(text, Engine.Catalog);
        foreach (var id in ids)
            apply(Store.Config, id);
        Store.SaveNow();
        return ids.Count > 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _s.Framework.Update -= OnUpdate;
        _s.PluginInterface.UiBuilder.Draw -= _debug.Draw;
        _s.Commands.RemoveHandler(Command);
        foreach (var u in _unregister)
        {
            try
            {
                u();
            }
            catch
            {
                // best effort
            }
        }

        try
        {
            Engine.Stop("插件卸载。");
        }
        catch
        {
            // the client may already be tearing down
        }

        Store.SaveNow();
        _windows.RemoveWindow(Main);
        _windows.RemoveWindow(Overlay);
        _windows.RemoveWindow(Detail);
        _windows.RemoveWindow(Info);
        _effects.Dispose();
    }
}
