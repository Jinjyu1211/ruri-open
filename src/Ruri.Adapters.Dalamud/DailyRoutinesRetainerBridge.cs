using System;
using System.Linq;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud;

public readonly record struct DailyRoutinesRetainerBridgeStatus(
    bool Available,
    bool Busy,
    string? Version,
    string Detail);

/// <summary>Locates the already loaded DailyRoutines AutoRetainerWork module.</summary>
public sealed class DailyRoutinesRetainerBridge
{
    private const string PluginInternalName = "DailyRoutines";
    private const string ModuleName = "AutoRetainerWork";
    private const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static;
    private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance;

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;

    public DailyRoutinesRetainerBridge(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IPluginLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Loads back DailyRoutines market modules Ruri turned off during a purchase: AutoRetainerWork
    /// looks prices up through BetterMarketBoard, so listing without it never gets a price.
    /// Framework thread.
    /// </summary>
    public void RestoreMarketModules()
        => DailyRoutinesMarketBoardSilencer.RestoreAll(_pluginInterface, _log);

    // AutoRetainerWork (DailyRoutines.ModulesPublic, AGPL-3.0, read for interop at commit
    // 6c85c4f6; no code copied) asks for a market price only through this IPC, which the
    // BetterMarketBoard module provides. Without that module loaded the request is never sent,
    // its 30 s task timeout fires, and the listing keeps its 999,999,999 placeholder.
    private const string PriceLookupModule = "BetterMarketBoard";
    private const string PriceLookupIpc = "DailyRoutines.Modules.BetterMarketBoard.SearchItem";
    private bool _priceLookupLoadedByRuri;

    /// <summary>
    /// Makes sure the module AutoRetainerWork uses to look prices up is loaded, loading it for
    /// this run (without touching the saved setting) when it is off. Framework thread.
    /// </summary>
    public bool TryEnsurePriceLookup(out string detail)
    {
        try
        {
            var isEnabled = _pluginInterface.GetIpcSubscriber<string, bool?>(DailyRoutinesMarketBoardSilencer.IsModuleEnabledName);
            var load = _pluginInterface.GetIpcSubscriber<string, bool, bool>(DailyRoutinesMarketBoardSilencer.LoadModuleName);
            if (!isEnabled.HasFunction)
            {
                detail = "DailyRoutines 的模块 IPC 不可用，无法确认查价模块。";
                return false;
            }

            if (isEnabled.InvokeFunc(PriceLookupModule) != true)
            {
                if (!load.HasFunction || !load.InvokeFunc(PriceLookupModule, false))
                {
                    detail = "自动雇员作业查价要用 DailyRoutines 的“优化市场板”（BetterMarketBoard）模块，未能启用它。请在 DailyRoutines 里手动启用后重试。";
                    return false;
                }

                _priceLookupLoadedByRuri = true;
                _log.Information("[RetainerListing] Loaded DailyRoutines BetterMarketBoard for AutoRetainerWork price lookups (setting untouched).");
            }

            detail = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            detail = $"检查 DailyRoutines 查价模块失败：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>True once the price lookup IPC is registered (the module finishes loading a moment later). Framework thread.</summary>
    public bool PriceLookupReady
    {
        get
        {
            try { return _pluginInterface.GetIpcSubscriber<uint, bool>(PriceLookupIpc).HasFunction; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Asks the market board for an item through the price lookup module. AutoRetainerWork takes the answer
    /// into its own price cache, so this also gives it a price it could not get itself. Framework thread.
    /// </summary>
    public bool TrySearchItem(uint itemId)
    {
        try
        {
            var search = _pluginInterface.GetIpcSubscriber<uint, bool>(PriceLookupIpc);
            if (itemId == 0 || !search.HasFunction)
                return false;
            search.InvokeFunc(itemId);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerListing] Price lookup for {itemId} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// AutoRetainerWork is driving the retainer windows (collecting ventures, pricing). False when the
    /// module is off or unreadable: the callers also watch whether the windows stay put. Framework thread.
    /// </summary>
    public bool IsDrivingRetainers
    {
        get
        {
            // Finding the module again is slow, and callers poll ten times a second.
            var now = Environment.TickCount64;
            if (now - _drivingReadAt >= 300 || _drivingReadAt == 0)
            {
                _drivingReadAt = now;
                _driving = TryGetContract(out _, out var status) && status.Busy;
            }

            return _driving;
        }
    }

    private long _drivingReadAt;
    private bool _driving;

    /// <summary>Unloads the price lookup module again if this run loaded it. Framework thread.</summary>
    public void ReleasePriceLookup()
    {
        if (!_priceLookupLoadedByRuri)
            return;
        _priceLookupLoadedByRuri = false;
        try
        {
            var unload = _pluginInterface.GetIpcSubscriber<string, bool, bool, bool>(DailyRoutinesMarketBoardSilencer.UnloadModuleName);
            if (unload.HasFunction)
                unload.InvokeFunc(PriceLookupModule, false, false);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[RetainerListing] Could not unload BetterMarketBoard again.");
        }
    }

    public DailyRoutinesRetainerBridgeStatus Probe()
        => FrameworkThreadGate.Read(
            _framework,
            ProbeOnFrameworkThread,
            reason => new DailyRoutinesRetainerBridgeStatus(
                false,
                false,
                null,
                $"无法在游戏线程检查 DailyRoutines：{reason}"));

    internal bool TryGetContract(
        out DailyRoutinesRetainerContract? contract,
        out DailyRoutinesRetainerBridgeStatus status)
    {
        contract = null;
        try
        {
            var plugin = _pluginInterface.InstalledPlugins.FirstOrDefault(candidate =>
                string.Equals(candidate.InternalName, PluginInternalName, StringComparison.Ordinal));
            if (plugin is null)
            {
                status = Unavailable("未安装 DailyRoutines。");
                return false;
            }

            var version = plugin.Version.ToString();
            if (!plugin.IsLoaded)
            {
                status = Unavailable("DailyRoutines 已安装但未加载。", version);
                return false;
            }
            if (plugin.IsOutdated)
            {
                status = Unavailable("DailyRoutines 已被 Dalamud 标记为过期。", version);
                return false;
            }

            var dailyAssembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly =>
                string.Equals(assembly.GetName().Name, "DailyRoutines", StringComparison.Ordinal));
            if (dailyAssembly is null)
            {
                status = Unavailable("找不到已加载的 DailyRoutines 程序集。", version);
                return false;
            }

            var managerType = dailyAssembly.GetType("DailyRoutines.Manager.ModuleManager", throwOnError: false);
            var managerBase = managerType?.BaseType;
            var instanceMethod = managerBase?.GetMethod("Instance", PublicStatic);
            var manager = instanceMethod?.Invoke(null, null);
            if (manager is null || managerType is null)
            {
                status = Unavailable("DailyRoutines 模块管理器尚未初始化。", version);
                return false;
            }

            var getModule = managerType.GetMethod(
                "GetModuleByName",
                PublicInstance,
                binder: null,
                [typeof(string)],
                modifiers: null);
            var module = getModule?.Invoke(manager, [ModuleName]);
            if (module is null)
            {
                status = Unavailable("DailyRoutines 的自动雇员作业模块未加载。", version);
                return false;
            }

            var enabled = module.GetType().GetProperty("IsEnabled", PublicInstance)?.GetValue(module) as bool?;
            if (enabled != true)
            {
                status = Unavailable("请先启用 DailyRoutines 的“自动雇员作业”。", version);
                return false;
            }

            if (!DailyRoutinesRetainerContract.TryCreate(module, out contract, out var error, version))
            {
                status = Unavailable(error, version);
                return false;
            }

            var busy = contract!.IsBusy;
            status = new DailyRoutinesRetainerBridgeStatus(
                true,
                busy,
                version,
                busy
                    ? "DailyRoutines 自动雇员作业正在执行其他任务。"
                    : "DailyRoutines 自动雇员作业与实时最低价 Hook 已就绪。");
            return true;
        }
        catch (TargetInvocationException ex)
        {
            var cause = ex.InnerException ?? ex;
            _log.Warning($"[RetainerListing] DailyRoutines probe failed: {cause.Message}");
            status = Unavailable($"DailyRoutines 运行时检查失败：{cause.Message}");
            return false;
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerListing] DailyRoutines probe failed: {ex.Message}");
            status = Unavailable($"DailyRoutines 运行时检查失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private DailyRoutinesRetainerBridgeStatus ProbeOnFrameworkThread()
    {
        _ = TryGetContract(out _, out var status);
        return status;
    }

    private static DailyRoutinesRetainerBridgeStatus Unavailable(string detail, string? version = null)
        => new(false, false, version, detail);
}
