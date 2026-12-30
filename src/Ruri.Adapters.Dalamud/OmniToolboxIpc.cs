using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Thin client for Omni Toolbox's official IPC (protocol v1, documented at
/// https://github.com/YouShux/OmniToolbox.TreePublic/tree/main/IPC). Every endpoint returns a
/// <c>Task&lt;string&gt;</c> JSON document that Omni completes on a later framework tick, so
/// calls are awaited with a timeout and never waited on synchronously.
/// </summary>
internal sealed class OmniToolboxIpcClient
{
    internal const string PluginInternalName = "OmniToolbox";
    internal const string GetInfoName = "OmniToolbox.GetInfo";
    internal const string ModuleGetStatusName = "OmniToolbox.Module.GetStatus";
    internal const int KnownIpcVersion = 1;

    private static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InfoCacheLifetime = TimeSpan.FromSeconds(10);

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly TimeSpan _callTimeout;
    private readonly object _sync = new();
    private OmniHostInfo? _info;
    private long _infoReadAt;

    public OmniToolboxIpcClient(IDalamudPluginInterface pluginInterface, TimeSpan? callTimeout = null)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _callTimeout = callTimeout is { } timeout && timeout > TimeSpan.Zero ? timeout : DefaultCallTimeout;
    }

    public bool TryGate(string name, out ICallGateSubscriber<Task<string>>? gate, out string? problem)
        => TryResolve(() => _pluginInterface.GetIpcSubscriber<Task<string>>(name),
            candidate => candidate.HasFunction, out gate, out problem);

    public bool TryGate<T1>(string name, out ICallGateSubscriber<T1, Task<string>>? gate, out string? problem)
        => TryResolve(() => _pluginInterface.GetIpcSubscriber<T1, Task<string>>(name),
            candidate => candidate.HasFunction, out gate, out problem);

    public bool TryGate<T1, T2>(string name, out ICallGateSubscriber<T1, T2, Task<string>>? gate, out string? problem)
        => TryResolve(() => _pluginInterface.GetIpcSubscriber<T1, T2, Task<string>>(name),
            candidate => candidate.HasFunction, out gate, out problem);

    public bool TryGate<T1, T2, T3>(
        string name, out ICallGateSubscriber<T1, T2, T3, Task<string>>? gate, out string? problem)
        => TryResolve(() => _pluginInterface.GetIpcSubscriber<T1, T2, T3, Task<string>>(name),
            candidate => candidate.HasFunction, out gate, out problem);

    public bool TryGate<T1, T2, T3, T4>(
        string name, out ICallGateSubscriber<T1, T2, T3, T4, Task<string>>? gate, out string? problem)
        => TryResolve(() => _pluginInterface.GetIpcSubscriber<T1, T2, T3, T4, Task<string>>(name),
            candidate => candidate.HasFunction, out gate, out problem);

    /// <summary>
    /// Awaits one IPC call. <paramref name="cancellationToken"/> only abandons the wait; Omni
    /// may still process the request, so Start* callers pass <c>default</c> to always learn
    /// the operation ID of a request they sent.
    /// </summary>
    public async Task<JsonElement> InvokeAsync(
        Func<Task<string>> invoke,
        CancellationToken cancellationToken = default)
    {
        var pending = invoke() ?? throw new InvalidOperationException("Omni 接口没有返回任务。");
        var json = await pending.WaitAsync(_callTimeout, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("Omni 接口返回了空结果。");
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Reads <c>OmniToolbox.GetInfo</c>, cached briefly; null when it is unavailable.</summary>
    public async Task<OmniHostInfo?> GetInfoAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_info is not null
                && System.Diagnostics.Stopwatch.GetElapsedTime(_infoReadAt) < InfoCacheLifetime)
                return _info;
        }

        if (!TryGate(GetInfoName, out var gate, out _))
            return null;
        try
        {
            var root = await InvokeAsync(() => gate!.InvokeFunc(), cancellationToken).ConfigureAwait(false);
            var endpoints = root.TryGetProperty("supportedEndpoints", out var list)
                            && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!)
                    .ToHashSet(StringComparer.Ordinal)
                : null;
            var info = new OmniHostInfo(
                OmniJson.Int(root, "ipcVersion"),
                OmniJson.Text(root, "pluginVersion"),
                endpoints);
            lock (_sync)
            {
                _info = info;
                _infoReadAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            return info;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public void ForgetInfo()
    {
        lock (_sync)
            _info = null;
    }

    public string? InstalledVersion()
        => FindPlugin()?.Version;

    public bool IsPluginLoaded()
        => FindPlugin()?.IsLoaded == true;

    /// <summary>Explains, in the owner's language, why an endpoint cannot be called.</summary>
    public string DescribeMissingHost(string endpoint, string? problem)
    {
        var plugin = FindPlugin();
        var reason = plugin switch
        {
            null => "未检测到 Omni Toolbox（未安装或未启用）。",
            { IsLoaded: false } => $"Omni Toolbox {plugin.Value.Version} 已安装但未加载；"
                 + "通常是 Omni 自身加载失败（例如更新包缺少依赖），请在卫月插件管理器中查看 Omni 的报错，"
                 + "等待 Omni 修复版本或重新启用后再试。",
            _ => $"Omni Toolbox {plugin.Value.Version} 已加载，但没有提供官方 IPC 接口 {endpoint}；"
                 + "请更新 Omni Toolbox 到带官方 IPC 的版本，或在 Omni 中重载后再试。",
        };
        return string.IsNullOrWhiteSpace(problem) ? reason : $"{reason}（{problem}）";
    }

    /// <summary>Best-effort module status text such as “模块 VoidMarketBoard 未启用”.</summary>
    public async Task<string?> DescribeModuleAsync(string moduleName, CancellationToken cancellationToken)
        => (await ReadModuleAsync(moduleName, cancellationToken).ConfigureAwait(false)).Text;

    /// <summary>Whether a module is on (null = unknown), with the text of <see cref="DescribeModuleAsync"/>.</summary>
    public async Task<(bool? Enabled, string? Text)> ReadModuleAsync(string moduleName, CancellationToken cancellationToken)
    {
        if (!TryGate<string>(ModuleGetStatusName, out var gate, out _))
            return (null, null);
        try
        {
            var root = await InvokeAsync(() => gate!.InvokeFunc(moduleName), cancellationToken)
                .ConfigureAwait(false);
            var enabled = OmniJson.Bool(root, "enabled");
            var canEnable = OmniJson.Bool(root, "canEnable");
            var reason = OmniJson.Text(root, "reason");
            if (enabled == true)
                return (true, $"Omni 模块 {moduleName} 已启用");
            var text = $"Omni 模块 {moduleName} 未启用，请在 Omni Toolbox 中开启";
            if (canEnable == false)
                text += "（当前不可启用" + (string.IsNullOrWhiteSpace(reason) ? "）" : $"：{reason}）");
            else if (!string.IsNullOrWhiteSpace(reason))
                text += $"（{reason}）";
            return (enabled, text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null);
        }
    }

    public static OmniOperationRequest ParseRequest(JsonElement root)
    {
        var accepted = OmniJson.Bool(root, "accepted") == true;
        var error = OmniJson.Text(root, "error");
        if (!accepted)
            return OmniOperationRequest.Rejected(
                error ?? OmniJson.Text(root, "statusKey") ?? "Omni 未受理请求。");
        var operationId = OmniJson.Text(root, "operationID");
        return OmniOperationRequest.Started(string.IsNullOrWhiteSpace(operationId) ? null : operationId);
    }

    /// <summary>Parses a <c>GetOperation</c> response; null when Omni reports <c>found=false</c>.</summary>
    public static OmniOperationSnapshot? ParseOperationLookup(JsonElement root, string operationId)
    {
        if (OmniJson.Bool(root, "found") != true)
            return null;
        return ParseOperation(root, operationId) ?? new OmniOperationSnapshot(operationId, OmniOperationState.Unknown);
    }

    public static OmniOperationSnapshot? ParseOperation(JsonElement root, string? expectedOperationId = null)
    {
        if (!root.TryGetProperty("operation", out var operation) || operation.ValueKind != JsonValueKind.Object)
            return null;
        var id = OmniJson.Text(operation, "operationID") ?? expectedOperationId;
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return new OmniOperationSnapshot(
            id,
            OmniOperationSnapshot.ParseState(OmniJson.Text(operation, "state")),
            OmniJson.Text(operation, "error"),
            OmniJson.Bool(operation, "resultKnown") == true);
    }

    public static string Describe(Exception exception)
    {
        while (exception is AggregateException { InnerException: not null } or
               System.Reflection.TargetInvocationException { InnerException: not null })
            exception = exception.InnerException!;
        return exception is TimeoutException
            ? "Omni IPC 响应超时"
            : $"{exception.GetType().Name}: {exception.Message}";
    }

    private (string Version, bool IsLoaded)? FindPlugin()
    {
        try
        {
            var plugin = _pluginInterface.InstalledPlugins.FirstOrDefault(candidate =>
                string.Equals(candidate.InternalName, PluginInternalName, StringComparison.Ordinal));
            return plugin is null ? null : (plugin.Version.ToString(), plugin.IsLoaded);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryResolve<T>(
        Func<T> resolve,
        Func<T, bool> hasFunction,
        out T? gate,
        out string? problem)
        where T : class
    {
        try
        {
            var candidate = resolve();
            if (hasFunction(candidate))
            {
                gate = candidate;
                problem = null;
                return true;
            }

            gate = null;
            problem = null;
            return false;
        }
        catch (Exception ex)
        {
            // Not registered yet, or a signature mismatch (IpcTypeMismatchError).
            gate = null;
            problem = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }
}

internal sealed record OmniHostInfo(int? IpcVersion, string? PluginVersion, IReadOnlySet<string>? SupportedEndpoints);

internal static class OmniJson
{
    public static bool? Bool(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    public static int? Int(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    /// <summary>String value, or the raw JSON for a non-string non-null value (e.g. an error object).</summary>
    public static string? Text(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.GetRawText(),
        };
    }
}

/// <summary>Market-board purchase through <c>OmniToolbox.Market.*</c> (module VoidMarketBoard).</summary>
public sealed class OmniToolboxIpcMarketBridge : IOmniMarketPurchaseBridge
{
    internal const string ModuleName = "VoidMarketBoard";
    internal const string GetStatusName = "OmniToolbox.Market.GetStatus";
    internal const string StartPurchaseName = "OmniToolbox.Market.StartPurchase";
    internal const string GetOperationName = "OmniToolbox.Market.GetOperation";
    internal const string CancelName = "OmniToolbox.Market.Cancel";

    private readonly OmniToolboxIpcClient _ipc;
    private readonly IPluginLog _log;
    private volatile bool _disposed;

    public OmniToolboxIpcMarketBridge(
        IDalamudPluginInterface pluginInterface,
        IPluginLog log,
        TimeSpan? callTimeout = null)
    {
        _ipc = new OmniToolboxIpcClient(pluginInterface, callTimeout);
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public async Task<OmniMarketPurchaseSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!_ipc.TryGate(GetStatusName, out var getStatus, out var problem))
        {
            _ipc.ForgetInfo();
            return OmniMarketPurchaseSnapshot.Unavailable(
                _ipc.DescribeMissingHost(GetStatusName, problem),
                _ipc.InstalledVersion(),
                _ipc.IsPluginLoaded());
        }

        var info = await _ipc.GetInfoAsync(cancellationToken).ConfigureAwait(false);
        var version = info?.PluginVersion ?? _ipc.InstalledVersion();
        var missing = MissingEndpoints(info);
        if (missing.Count > 0)
            return OmniMarketPurchaseSnapshot.Unavailable(
                $"Omni Toolbox {version} 的官方 IPC 缺少接口 {string.Join("、", missing)}；请更新 Omni Toolbox。",
                version,
                pluginLoaded: true);

        JsonElement status;
        try
        {
            status = await _ipc.InvokeAsync(() => getStatus!.InvokeFunc(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[OmniIPC] Market.GetStatus failed.");
            return OmniMarketPurchaseSnapshot.Unavailable(
                $"Omni 市场购买状态查询失败：{OmniToolboxIpcClient.Describe(ex)}",
                version,
                pluginLoaded: true,
                isCompatible: true);
        }

        var available = OmniJson.Bool(status, "available") ?? false;
        var canExecute = OmniJson.Bool(status, "canExecute") ?? false;
        var busy = OmniJson.Bool(status, "busy") ?? false;
        var statusKey = OmniJson.Text(status, "statusKey");
        // A running purchase may report canExecute=false; it is still Omni's live request.
        if (!available || !(canExecute || busy))
        {
            var module = await _ipc.DescribeModuleAsync(ModuleName, cancellationToken).ConfigureAwait(false);
            return OmniMarketPurchaseSnapshot.Unavailable(
                OmniIpcText.Unavailable("市场购买", available, OmniJson.Text(status, "error"), statusKey, module),
                version,
                pluginLoaded: true,
                isCompatible: true,
                statusKey);
        }

        return new OmniMarketPurchaseSnapshot(
            PluginLoaded: true,
            IsCompatible: true,
            IsAvailable: true,
            CanPurchaseInCurrentArea: OmniJson.Bool(status, "canPurchaseInCurrentArea") ?? false,
            IsBusy: busy,
            StatusKey: statusKey,
            Version: version,
            Detail: OmniIpcText.Ready(version, info));
    }

    public async Task<OmniOperationRequest> RequestPurchaseAsync(
        uint itemId,
        bool? isHq,
        uint quantity,
        int maxUnitPrice,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (!_ipc.TryGate<uint, bool?, uint, int>(StartPurchaseName, out var gate, out var problem))
            return OmniOperationRequest.Rejected(_ipc.DescribeMissingHost(StartPurchaseName, problem));
        var response = await _ipc.InvokeAsync(() => gate!.InvokeFunc(itemId, isHq, quantity, maxUnitPrice))
            .ConfigureAwait(false);
        return OmniToolboxIpcClient.ParseRequest(response);
    }

    public async Task<OmniOperationSnapshot?> GetOperationAsync(
        string operationId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!_ipc.TryGate<string>(GetOperationName, out var gate, out var problem))
            throw new InvalidOperationException(_ipc.DescribeMissingHost(GetOperationName, problem));
        var response = await _ipc.InvokeAsync(() => gate!.InvokeFunc(operationId), cancellationToken)
            .ConfigureAwait(false);
        return OmniToolboxIpcClient.ParseOperationLookup(response, operationId);
    }

    public async Task<bool> CancelAsync(string operationId, CancellationToken cancellationToken = default)
    {
        // Cancellation stays callable during disposal so unload can stop the request it owns.
        if (!_ipc.TryGate<string>(CancelName, out var gate, out _))
            return false;
        var response = await _ipc.InvokeAsync(() => gate!.InvokeFunc(operationId), cancellationToken)
            .ConfigureAwait(false);
        return OmniJson.Bool(response, "accepted") == true;
    }

    public void Dispose() => _disposed = true;

    private IReadOnlyList<string> MissingEndpoints(OmniHostInfo? info)
        => OmniIpcText.Missing(info,
            (StartPurchaseName, () => _ipc.TryGate<uint, bool?, uint, int>(StartPurchaseName, out _, out _)),
            (GetOperationName, () => _ipc.TryGate<string>(GetOperationName, out _, out _)),
            (CancelName, () => _ipc.TryGate<string>(CancelName, out _, out _)));

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(OmniToolboxIpcMarketBridge));
    }
}

/// <summary>NPC shop purchase through <c>OmniToolbox.NPCShop.*</c> (module VoidNPCShop).</summary>
public sealed class OmniToolboxIpcNpcBridge : IOmniNpcPurchaseBridge
{
    internal const string ModuleName = "VoidNPCShop";
    internal const string GetStatusName = "OmniToolbox.NPCShop.GetStatus";
    internal const string StartPurchaseName = "OmniToolbox.NPCShop.StartPurchase";
    internal const string GetOperationName = "OmniToolbox.NPCShop.GetOperation";
    internal const string CancelName = "OmniToolbox.NPCShop.Cancel";

    private readonly OmniToolboxIpcClient _ipc;
    private readonly IPluginLog _log;
    private volatile bool _disposed;

    public OmniToolboxIpcNpcBridge(
        IDalamudPluginInterface pluginInterface,
        IPluginLog log,
        TimeSpan? callTimeout = null)
    {
        _ipc = new OmniToolboxIpcClient(pluginInterface, callTimeout);
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public async Task<OmniNpcPurchaseSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!_ipc.TryGate(GetStatusName, out var getStatus, out var problem))
        {
            _ipc.ForgetInfo();
            return OmniNpcPurchaseSnapshot.Unavailable(
                _ipc.DescribeMissingHost(GetStatusName, problem),
                _ipc.InstalledVersion(),
                _ipc.IsPluginLoaded());
        }

        var info = await _ipc.GetInfoAsync(cancellationToken).ConfigureAwait(false);
        var version = info?.PluginVersion ?? _ipc.InstalledVersion();
        var missing = OmniIpcText.Missing(info,
            (StartPurchaseName, () => _ipc.TryGate<uint, uint, uint>(StartPurchaseName, out _, out _)),
            (GetOperationName, () => _ipc.TryGate<string>(GetOperationName, out _, out _)),
            (CancelName, () => _ipc.TryGate<string>(CancelName, out _, out _)));
        if (missing.Count > 0)
            return OmniNpcPurchaseSnapshot.Unavailable(
                $"Omni Toolbox {version} 的官方 IPC 缺少接口 {string.Join("、", missing)}；请更新 Omni Toolbox。",
                version,
                pluginLoaded: true);

        JsonElement status;
        try
        {
            status = await _ipc.InvokeAsync(() => getStatus!.InvokeFunc(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[OmniIPC] NPCShop.GetStatus failed.");
            return OmniNpcPurchaseSnapshot.Unavailable(
                $"Omni NPC 商店状态查询失败：{OmniToolboxIpcClient.Describe(ex)}",
                version,
                pluginLoaded: true,
                isCompatible: true);
        }

        var available = OmniJson.Bool(status, "available") ?? false;
        var canExecute = OmniJson.Bool(status, "canExecute") ?? false;
        var busy = OmniJson.Bool(status, "busy") ?? false;
        var statusKey = OmniJson.Text(status, "statusKey");
        if (!available || !(canExecute || busy))
        {
            var module = await _ipc.DescribeModuleAsync(ModuleName, cancellationToken).ConfigureAwait(false);
            return OmniNpcPurchaseSnapshot.Unavailable(
                OmniIpcText.Unavailable("NPC 商店购买", available, OmniJson.Text(status, "error"), statusKey, module),
                version,
                pluginLoaded: true,
                isCompatible: true,
                statusKey);
        }

        return new OmniNpcPurchaseSnapshot(
            PluginLoaded: true,
            IsCompatible: true,
            IsAvailable: true,
            IsBusy: busy,
            StatusKey: statusKey,
            Version: version,
            Detail: OmniIpcText.Ready(version, info));
    }

    public async Task<OmniOperationRequest> RequestPurchaseAsync(
        uint itemId,
        uint quantity,
        uint vendorId = 0,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (!_ipc.TryGate<uint, uint, uint>(StartPurchaseName, out var gate, out var problem))
            return OmniOperationRequest.Rejected(_ipc.DescribeMissingHost(StartPurchaseName, problem));
        var response = await _ipc.InvokeAsync(() => gate!.InvokeFunc(itemId, quantity, vendorId))
            .ConfigureAwait(false);
        return OmniToolboxIpcClient.ParseRequest(response);
    }

    public async Task<OmniOperationSnapshot?> GetOperationAsync(
        string operationId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!_ipc.TryGate<string>(GetOperationName, out var gate, out var problem))
            throw new InvalidOperationException(_ipc.DescribeMissingHost(GetOperationName, problem));
        var response = await _ipc.InvokeAsync(() => gate!.InvokeFunc(operationId), cancellationToken)
            .ConfigureAwait(false);
        return OmniToolboxIpcClient.ParseOperationLookup(response, operationId);
    }

    public async Task<bool> CancelAsync(string operationId, CancellationToken cancellationToken = default)
    {
        if (!_ipc.TryGate<string>(CancelName, out var gate, out _))
            return false;
        var response = await _ipc.InvokeAsync(() => gate!.InvokeFunc(operationId), cancellationToken)
            .ConfigureAwait(false);
        return OmniJson.Bool(response, "accepted") == true;
    }

    public void Dispose() => _disposed = true;

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(OmniToolboxIpcNpcBridge));
    }
}

public static class OmniIpcText
{
    /// <summary>
    /// Adds a plain-Chinese hint to Omni's raw error / status keys that mean the player has to
    /// act in Omni itself (activation, login, module switch). Unknown text passes through.
    /// </summary>
    public static string Explain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "-";
        var hint = Hint(raw);
        return hint is null ? raw : $"{hint}（{raw}）";
    }

    internal static string? Hint(string raw)
    {
        if (Has(raw, "NotAuthorized") || Has(raw, "Unauthorized") || Has(raw, "NotVerified")
            || Has(raw, "NotActivated") || Has(raw, "License"))
            return "Omni Toolbox 还没有激活或授权：请打开 Omni Toolbox 完成激活/验证后再试";
        if (Has(raw, "ModuleDisabled") || Has(raw, "NotEnabled"))
            return "Omni Toolbox 对应模块没有启用：请在 Omni Toolbox 里启用后再试";
        if (Has(raw, "NotLoggedIn"))
            return "角色还没有登录游戏";
        if (Has(raw, "Busy"))
            return "Omni Toolbox 正在执行其他任务";
        return null;
    }

    private static bool Has(string raw, string key) => raw.Contains(key, StringComparison.OrdinalIgnoreCase);

    internal static string Ready(string? version, OmniHostInfo? info)
        => $"Omni Toolbox {version ?? "?"} 官方 IPC 已就绪（ipcVersion={info?.IpcVersion?.ToString() ?? "?"}）。";

    public static string Unavailable(
        string feature, bool hostAvailable, string? error, string? statusKey, string? module)
    {
        var text = hostAvailable
            ? $"Omni Toolbox {feature}当前不可执行"
            : $"Omni Toolbox IPC 宿主当前不可用";
        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(module))
            details.Add(module);
        var hint = Hint(error ?? string.Empty) ?? Hint(statusKey ?? string.Empty);
        if (hint is not null)
            details.Insert(0, hint);
        if (!string.IsNullOrWhiteSpace(error))
            details.Add($"error={error}");
        if (!string.IsNullOrWhiteSpace(statusKey))
            details.Add($"StatusKey={statusKey}");
        return details.Count == 0
            ? text + "：请确认对应模块已启用且 Omni 验证已通过。"
            : $"{text}：{string.Join("；", details)}。";
    }

    /// <summary>
    /// Endpoints that Omni does not register (HasFunction) or that GetInfo does not advertise.
    /// A GetInfo without <c>supportedEndpoints</c> defers to registration alone.
    /// </summary>
    internal static IReadOnlyList<string> Missing(
        OmniHostInfo? info,
        params (string Name, Func<bool> IsRegistered)[] endpoints)
        => endpoints
            .Where(endpoint =>
                (info?.SupportedEndpoints is { } advertised && !advertised.Contains(endpoint.Name))
                || !endpoint.IsRegistered())
            .Select(endpoint => endpoint.Name)
            .ToArray();
}
