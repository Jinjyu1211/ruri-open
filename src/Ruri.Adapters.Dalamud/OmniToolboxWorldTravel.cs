using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// World travel through Omni Toolbox's official IPC (<c>OmniToolbox.Teleport.StartWorldTravel</c>, module
/// FastWorldTravel or BetterTeleportManagement). The caller observes arrival itself (world name + ready flags).
/// </summary>
public sealed class OmniToolboxWorldTravel
{
    internal const string ModuleName = "FastWorldTravel";
    internal const string StartName = "OmniToolbox.Teleport.StartWorldTravel";
    internal const string GetOperationName = "OmniToolbox.Teleport.GetOperation";
    internal const string CancelName = "OmniToolbox.Teleport.Cancel";
    internal const string SetEnabledName = "OmniToolbox.Module.SetEnabled";

    private readonly OmniToolboxIpcClient _ipc;
    private readonly IPluginLog _log;
    private readonly TimeSpan _moduleSettle;

    public OmniToolboxWorldTravel(IDalamudPluginInterface pluginInterface, IPluginLog log, TimeSpan? moduleSettle = null)
    {
        _ipc = new OmniToolboxIpcClient(pluginInterface);
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _moduleSettle = moduleSettle ?? TimeSpan.FromSeconds(1.5);
    }

    public bool IsInstalled() => _ipc.TryGate<string>(StartName, out _, out _);

    /// <summary>
    /// Hands the travel to Omni; its operation id, or null when Omni did not take it. A switched-off module is
    /// turned on for this session only (<c>affectConfig=false</c>: the saved setting stays).
    /// </summary>
    public async Task<string?> StartAsync(uint worldId, CancellationToken cancellationToken)
    {
        if (worldId == 0)
            return null;
        try
        {
            var request = await RequestAsync(worldId, cancellationToken).ConfigureAwait(false);
            if (!request.Accepted && request.Error?.Contains("module_unavailable", StringComparison.OrdinalIgnoreCase) == true
                && await EnableModuleAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(_moduleSettle, cancellationToken).ConfigureAwait(false);
                request = await RequestAsync(worldId, cancellationToken).ConfigureAwait(false);
            }

            if (request is { Accepted: true, OperationId: { } id })
            {
                _log.Information($"[WorldTravel] Dispatched through Omni Toolbox: world {worldId}, operation {id}.");
                return id;
            }

            _log.Warning($"[WorldTravel] Omni Toolbox did not take the travel: {OmniIpcText.Explain(request.Error)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log.Warning($"[WorldTravel] Omni Toolbox world travel failed: {OmniToolboxIpcClient.Describe(ex)}");
        }

        return null;
    }

    /// <summary>State of a travel; Unknown when it cannot be read (the caller keeps watching the character).</summary>
    public async Task<OmniOperationSnapshot> ReadAsync(string operationId, CancellationToken cancellationToken)
    {
        try
        {
            if (_ipc.TryGate<string>(GetOperationName, out var gate, out _))
            {
                var root = await _ipc.InvokeAsync(() => gate!.InvokeFunc(operationId), cancellationToken).ConfigureAwait(false);
                if (OmniToolboxIpcClient.ParseOperationLookup(root, operationId) is { } snapshot)
                    return snapshot;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log.Information($"[WorldTravel] Omni travel state unreadable: {OmniToolboxIpcClient.Describe(ex)}");
        }

        return new OmniOperationSnapshot(operationId, OmniOperationState.Unknown);
    }

    /// <summary>Stops what Omni has not done yet, so it does not act beside the fallback or after a stop.</summary>
    public async Task CancelAsync(string operationId)
    {
        try
        {
            if (_ipc.TryGate<string>(CancelName, out var gate, out _))
                await _ipc.InvokeAsync(() => gate!.InvokeFunc(operationId)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"[WorldTravel] Could not cancel the Omni travel: {OmniToolboxIpcClient.Describe(ex)}");
        }
    }

    private async Task<OmniOperationRequest> RequestAsync(uint worldId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_ipc.TryGate<string>(StartName, out var gate, out var problem))
            return OmniOperationRequest.Rejected(_ipc.DescribeMissingHost(StartName, problem));
        // Not abandoned on a stop: the id is needed to cancel what Omni accepted.
        return OmniToolboxIpcClient.ParseRequest(await _ipc.InvokeAsync(
            () => gate!.InvokeFunc(worldId.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false));
    }

    private async Task<bool> EnableModuleAsync(CancellationToken cancellationToken)
    {
        if (!_ipc.TryGate<string, bool, bool>(SetEnabledName, out var gate, out _))
            return false;
        var root = await _ipc.InvokeAsync(() => gate!.InvokeFunc(ModuleName, true, false), cancellationToken).ConfigureAwait(false);
        var accepted = OmniJson.Bool(root, "accepted") == true;
        _log.Information($"[WorldTravel] 临时启用 Omni 模块 {ModuleName}：{(accepted ? "成功" : OmniJson.Text(root, "reason") ?? OmniJson.Text(root, "error"))}");
        return accepted;
    }
}
