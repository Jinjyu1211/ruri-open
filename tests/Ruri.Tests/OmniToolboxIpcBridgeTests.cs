using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Contract tests for Omni Toolbox's official IPC (protocol v1): endpoint names, argument
/// order, JSON field names and the operation lifecycle, all from the published IPC docs.
/// </summary>
public sealed class OmniToolboxIpcBridgeTests
{
    [Fact]
    public async Task Probe_WithoutOmni_ExplainsThatOmniIsMissing()
    {
        using var bridge = new OmniToolboxIpcMarketBridge(new FakePluginInterface(), new NullPluginLog());

        var snapshot = await bridge.ProbeAsync();

        Assert.False(snapshot.IsAvailable);
        Assert.False(snapshot.PluginLoaded);
        Assert.Contains("未检测到 Omni Toolbox", snapshot.Detail);
    }

    [Fact]
    public async Task Probe_LoadedOmniWithoutIpc_AsksForAnUpdate()
    {
        var plugin = new FakePluginInterface();
        plugin.Plugins.Add(new InstalledPluginState
        {
            InternalName = "OmniToolbox", Version = new Version(1, 1, 6, 0), IsLoaded = true,
        });
        using var bridge = new OmniToolboxIpcMarketBridge(plugin, new NullPluginLog());

        var snapshot = await bridge.ProbeAsync();

        Assert.False(snapshot.IsAvailable);
        Assert.Equal("1.1.6.0", snapshot.Version);
        Assert.Contains("没有提供官方 IPC", snapshot.Detail);
        Assert.Contains("OmniToolbox.Market.GetStatus", snapshot.Detail);
    }

    [Fact]
    public async Task Probe_ReadsMarketStatusAndInfo()
    {
        var host = new OmniHost();
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        var snapshot = await bridge.ProbeAsync();

        Assert.True(snapshot.IsAvailable);
        Assert.True(snapshot.CanPurchaseInCurrentArea);
        Assert.False(snapshot.IsBusy);
        Assert.Equal("Feature.MarketPurchase.Status.Ready", snapshot.StatusKey);
        Assert.Equal("1.1.7.4", snapshot.Version);
    }

    [Fact]
    public async Task Probe_ModuleDisabled_ReportsTheModuleReason()
    {
        var host = new OmniHost
        {
            MarketStatus = """{"schemaVersion":1,"available":true,"error":null,"canExecute":false,"canPurchaseInCurrentArea":false,"busy":false,"statusKey":"","operation":null}""",
            ModuleStatus = """{"schemaVersion":1,"available":true,"module":"VoidMarketBoard","enabled":false,"configuredEnabled":false,"temporary":false,"canEnable":true,"reason":null}""",
        };
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        var snapshot = await bridge.ProbeAsync();

        Assert.False(snapshot.IsAvailable);
        Assert.True(snapshot.PluginLoaded);
        Assert.Contains("VoidMarketBoard 未启用", snapshot.Detail);
        Assert.Equal("VoidMarketBoard", host.ModuleQueries[0]);
    }

    [Fact]
    public async Task Probe_RunningPurchaseStaysAvailableEvenIfCanExecuteIsFalse()
    {
        var host = new OmniHost
        {
            MarketStatus = """{"available":true,"canExecute":false,"canPurchaseInCurrentArea":true,"busy":true,"statusKey":"Feature.MarketPurchase.Status.Loading"}""",
        };
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        var snapshot = await bridge.ProbeAsync();

        Assert.True(snapshot.IsAvailable);
        Assert.True(snapshot.IsBusy);
    }

    [Fact]
    public async Task Probe_AdvertisedEndpointsMissingStartPurchase_IsIncompatible()
    {
        var host = new OmniHost
        {
            Info = """{"ipcVersion":1,"pluginVersion":"1.1.7.4","supportedEndpoints":["OmniToolbox.Market.GetStatus","OmniToolbox.Market.GetOperation","OmniToolbox.Market.Cancel"]}""",
        };
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        var snapshot = await bridge.ProbeAsync();

        Assert.False(snapshot.IsAvailable);
        Assert.Contains("OmniToolbox.Market.StartPurchase", snapshot.Detail);
    }

    [Fact]
    public async Task Probe_IpcCallThatNeverCompletes_TimesOutAsUnavailable()
    {
        var host = new OmniHost { MarketStatusTask = new TaskCompletionSource<string>().Task };
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog(), TimeSpan.FromMilliseconds(30));

        var snapshot = await bridge.ProbeAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(snapshot.IsAvailable);
        Assert.Contains("超时", snapshot.Detail);
    }

    [Fact]
    public async Task StartPurchase_PassesArgumentsInDocumentedOrderAndReturnsOperationId()
    {
        var host = new OmniHost();
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        var request = await bridge.RequestPurchaseAsync(44051, true, 3, 700);

        Assert.True(request.Accepted);
        Assert.Equal("m-1", request.OperationId);
        Assert.Equal((44051u, (bool?)true, 3u, 700), Assert.Single(host.MarketStarts));
    }

    [Fact]
    public async Task StartPurchase_RejectionCarriesOmniError()
    {
        var host = new OmniHost
        {
            MarketStart = """{"schemaVersion":1,"available":true,"error":"Feature.MarketPurchase.Status.MarketBoardUnavailable","accepted":false,"operationID":null}""",
        };
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        var request = await bridge.RequestPurchaseAsync(1, null, 1, 0);

        Assert.False(request.Accepted);
        Assert.Null(request.OperationId);
        Assert.Equal("Feature.MarketPurchase.Status.MarketBoardUnavailable", request.Error);
    }

    [Theory]
    [InlineData("Running", OmniOperationState.Running, false)]
    [InlineData("Succeeded", OmniOperationState.Succeeded, true)]
    [InlineData("Failed", OmniOperationState.Failed, true)]
    [InlineData("Cancelled", OmniOperationState.Cancelled, true)]
    [InlineData("Unconfirmed", OmniOperationState.Unconfirmed, true)]
    [InlineData("SomethingNew", OmniOperationState.Unknown, false)]
    public async Task GetOperation_ParsesDocumentedStates(string state, OmniOperationState expected, bool terminal)
    {
        var host = new OmniHost
        {
            MarketOperation = id => $$$"""{"found":true,"operation":{"operationID":"{{{id}}}","service":"Market","kind":"Purchase","characterContentID":"18014398509481984","state":"{{{state}}}","error":null,"startedAt":"2026-10-19T00:00:00Z","completedAt":null,"resultKnown":false}}""",
        };
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        var operation = await bridge.GetOperationAsync("m-9");

        Assert.NotNull(operation);
        Assert.Equal("m-9", operation!.OperationId);
        Assert.Equal(expected, operation.State);
        Assert.Equal(terminal, operation.IsTerminal);
    }

    [Fact]
    public async Task GetOperation_NotFound_ReturnsNull()
    {
        var host = new OmniHost { MarketOperation = _ => """{"found":false,"operation":null}""" };
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        Assert.Null(await bridge.GetOperationAsync("gone"));
    }

    [Fact]
    public async Task Cancel_TargetsTheGivenOperationId()
    {
        var host = new OmniHost();
        using var bridge = new OmniToolboxIpcMarketBridge(host.Plugin, new NullPluginLog());

        Assert.True(await bridge.CancelAsync("m-3"));
        Assert.Equal(["m-3"], host.MarketCancels);
    }

    [Fact]
    public async Task NpcStartPurchase_PassesItemQuantityAndVendor()
    {
        var host = new OmniHost();
        using var bridge = new OmniToolboxIpcNpcBridge(host.Plugin, new NullPluginLog());

        var snapshot = await bridge.ProbeAsync();
        var request = await bridge.RequestPurchaseAsync(43858, 7, 1048386);

        Assert.True(snapshot.IsAvailable);
        Assert.True(request.Accepted);
        Assert.Equal("n-1", request.OperationId);
        Assert.Equal((43858u, 7u, 1048386u), Assert.Single(host.NpcStarts));
    }

    [Fact]
    public async Task Adapter_OverOfficialIpc_BuysAndConfirmsInventory()
    {
        var inventory = new CountingInventory();
        var host = new OmniHost();
        host.OnMarketStart = () => inventory.Add(44051, 2);
        host.MarketOperation = id => $$$"""{"found":true,"operation":{"operationID":"{{{id}}}","state":"Succeeded","resultKnown":true}}""";
        using var adapter = new OmniToolboxPurchaseAdapter(
            host.Plugin, new FakeFramework(), inventory, new NullPluginLog(),
            pollInterval: TimeSpan.FromMilliseconds(1), marketRequestInterval: TimeSpan.FromMilliseconds(1));

        var status = await adapter.ProbeAsync();
        var result = await adapter.ExecutePurchaseAsync(44051, 2, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(status.IsAvailable);
        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal((44051u, (bool?)false, 2u, 500), Assert.Single(host.MarketStarts));
        Assert.Empty(host.MarketCancels);
    }

    [Fact]
    public void DailyRoutinesSilencer_TemporarilyUnloadsOnlyEnabledMarketModulesAndRestoresThem()
    {
        var plugin = new FakePluginInterface();
        var unloaded = new List<(string Module, bool AffectConfig, bool Force)>();
        var loaded = new List<(string Module, bool AffectConfig)>();
        plugin.Register("DailyRoutines.IsModuleEnabled", new UnaryCallGate<string, bool?>(module =>
            module == "AutoRefreshMarketSearchResult" ? true : false));
        plugin.Register("DailyRoutines.UnloadModule", new TernaryCallGate<string, bool, bool, bool>((module, affect, force) =>
        {
            unloaded.Add((module, affect, force));
            return true;
        }));
        plugin.Register("DailyRoutines.LoadModule", new BinaryCallGate<string, bool, bool>((module, affect) =>
        {
            loaded.Add((module, affect));
            return true;
        }));
        var silencer = new DailyRoutinesMarketBoardSilencer(plugin, new NullPluginLog());

        var detail = silencer.TrySilence();
        silencer.Restore();
        silencer.Restore();

        Assert.Contains("AutoRefreshMarketSearchResult", detail);
        Assert.Equal([("AutoRefreshMarketSearchResult", false, false)], unloaded);
        Assert.Equal([("AutoRefreshMarketSearchResult", false)], loaded);
    }

    [Fact]
    public void DailyRoutinesSilencer_TurnsBetterMarketBoardOffOnlyAsASecondStep()
    {
        var plugin = new FakePluginInterface();
        var enabled = new HashSet<string> { "AutoRefreshMarketSearchResult", "BetterMarketBoard" };
        var unloaded = new List<string>();
        plugin.Register("DailyRoutines.IsModuleEnabled", new UnaryCallGate<string, bool?>(module => enabled.Contains(module)));
        plugin.Register("DailyRoutines.UnloadModule", new TernaryCallGate<string, bool, bool, bool>((module, _, _) =>
        {
            unloaded.Add(module);
            enabled.Remove(module);
            return true;
        }));
        plugin.Register("DailyRoutines.LoadModule", new BinaryCallGate<string, bool, bool>((module, _) => enabled.Add(module)));
        var silencer = new DailyRoutinesMarketBoardSilencer(plugin, new NullPluginLog());

        var first = silencer.TrySilence();
        Assert.Equal(["AutoRefreshMarketSearchResult"], unloaded);
        var second = silencer.TrySilence();
        Assert.Equal(["AutoRefreshMarketSearchResult", "BetterMarketBoard"], unloaded);
        Assert.Null(silencer.TrySilence());
        silencer.Restore();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Contains("BetterMarketBoard", enabled);
        Assert.Contains("AutoRefreshMarketSearchResult", enabled);
    }

    [Fact]
    public void DailyRoutinesSilencer_WithoutDailyRoutinesDoesNothing()
    {
        var silencer = new DailyRoutinesMarketBoardSilencer(new FakePluginInterface(), new NullPluginLog());

        Assert.Null(silencer.TrySilence());
        silencer.Restore();
    }

    /// <summary>Scripted Omni IPC host registering every endpoint Ruri uses.</summary>
    private sealed class OmniHost
    {
        public OmniHost()
        {
            Plugin.Plugins.Add(new InstalledPluginState
            {
                InternalName = "OmniToolbox", Version = new Version(1, 1, 7, 4), IsLoaded = true,
            });
            Plugin.Register("OmniToolbox.GetInfo", new FuncCallGate<Task<string>>(() => Task.FromResult(Info)));
            Plugin.Register("OmniToolbox.Module.GetStatus", new UnaryCallGate<string, Task<string>>(module =>
            {
                ModuleQueries.Add(module);
                return Task.FromResult(ModuleStatus);
            }));
            Plugin.Register("OmniToolbox.Market.GetStatus",
                new FuncCallGate<Task<string>>(() => MarketStatusTask ?? Task.FromResult(MarketStatus)));
            Plugin.Register("OmniToolbox.Market.StartPurchase",
                new QuaternaryCallGate<uint, bool?, uint, int, Task<string>>((item, hq, quantity, price) =>
                {
                    MarketStarts.Add((item, hq, quantity, price));
                    OnMarketStart?.Invoke();
                    return Task.FromResult(MarketStart ?? $$"""{"schemaVersion":1,"available":true,"error":null,"accepted":true,"operationID":"m-{{MarketStarts.Count}}"}""");
                }));
            Plugin.Register("OmniToolbox.Market.GetOperation",
                new UnaryCallGate<string, Task<string>>(id => Task.FromResult(MarketOperation(id))));
            Plugin.Register("OmniToolbox.Market.Cancel", new UnaryCallGate<string, Task<string>>(id =>
            {
                MarketCancels.Add(id);
                return Task.FromResult($$"""{"accepted":true,"operationID":"{{id}}"}""");
            }));
            Plugin.Register("OmniToolbox.NPCShop.GetStatus", new FuncCallGate<Task<string>>(() =>
                Task.FromResult("""{"available":true,"canExecute":true,"busy":false,"statusKey":"","operation":null}""")));
            Plugin.Register("OmniToolbox.NPCShop.StartPurchase",
                new TernaryCallGate<uint, uint, uint, Task<string>>((item, quantity, vendor) =>
                {
                    NpcStarts.Add((item, quantity, vendor));
                    return Task.FromResult($$"""{"accepted":true,"operationID":"n-{{NpcStarts.Count}}"}""");
                }));
            Plugin.Register("OmniToolbox.NPCShop.GetOperation", new UnaryCallGate<string, Task<string>>(id =>
                Task.FromResult($$$"""{"found":true,"operation":{"operationID":"{{{id}}}","state":"Running"}}""")));
            Plugin.Register("OmniToolbox.NPCShop.Cancel", new UnaryCallGate<string, Task<string>>(id =>
                Task.FromResult("""{"accepted":true}""")));
        }

        public FakePluginInterface Plugin { get; } = new();
        public string Info { get; init; } = """{"ipcVersion":1,"pluginVersion":"1.1.7.4","featuresAvailable":true,"events":[]}""";
        public string ModuleStatus { get; init; } = """{"module":"VoidMarketBoard","enabled":true,"canEnable":true}""";
        public string MarketStatus { get; init; } = """{"schemaVersion":1,"available":true,"error":null,"canExecute":true,"canPurchaseInCurrentArea":true,"busy":false,"searchItemID":0,"statusKey":"Feature.MarketPurchase.Status.Ready","operation":null}""";
        public Task<string>? MarketStatusTask { get; init; }
        public string? MarketStart { get; init; }
        public Func<string, string> MarketOperation { get; set; } =
            id => $$$"""{"found":true,"operation":{"operationID":"{{{id}}}","state":"Running"}}""";
        public Action? OnMarketStart { get; set; }
        public List<string> ModuleQueries { get; } = [];
        public List<(uint, bool?, uint, int)> MarketStarts { get; } = [];
        public List<string> MarketCancels { get; } = [];
        public List<(uint, uint, uint)> NpcStarts { get; } = [];
    }

    private sealed class TernaryCallGate<T1, T2, T3, TResult>(Func<T1, T2, T3, TResult> function)
        : ICallGateSubscriber<T1, T2, T3, TResult>
    {
        public bool HasFunction => true;

        public TResult InvokeFunc(T1 argument1, T2 argument2, T3 argument3)
            => function(argument1, argument2, argument3);
    }

    private sealed class QuaternaryCallGate<T1, T2, T3, T4, TResult>(Func<T1, T2, T3, T4, TResult> function)
        : ICallGateSubscriber<T1, T2, T3, T4, TResult>
    {
        public bool HasFunction => true;

        public TResult InvokeFunc(T1 argument1, T2 argument2, T3 argument3, T4 argument4)
            => function(argument1, argument2, argument3, argument4);
    }

    private sealed class CountingInventory : IInventoryProvider
    {
        private readonly Dictionary<uint, (int Total, int Hq)> _items = [];

        public void Add(uint itemId, int total)
        {
            lock (_items)
            {
                var current = _items.GetValueOrDefault(itemId);
                _items[itemId] = (current.Total + total, current.Hq);
            }
        }

        public InventorySnapshot GetSnapshot()
        {
            lock (_items)
                return new() { Items = new Dictionary<uint, (int Total, int Hq)>(_items), EmptySlots = 100 };
        }
    }
}
