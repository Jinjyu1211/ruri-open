using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

/// <summary>Price lookups, world travel and the retainer guard over Omni Toolbox's IPC (docs of 2026-12-29, Omni 1.2.3.4).</summary>
public sealed class OmniRetainerSupportTests
{
    private const string Operation = """{"operationID":"s-1","state":"Succeeded","error":null,"resultKnown":true}""";
    private const string TwoOffers = """
        [{"listingID":"11","itemID":100,"unitPrice":450,"quantity":3,"totalTax":67,"isHQ":false,"townID":1,"retainerName":"别人"},
         {"listingID":"12","itemID":100,"unitPrice":400,"quantity":1,"totalTax":20,"isHQ":true,"townID":1,"retainerName":"我的雇员"}]
        """;

    private static string Result(string listings, bool ready = true, bool matches = true, string operation = Operation, uint item = 100)
        => $$"""{"schemaVersion":1,"available":true,"error":null,"canExecute":true,"itemID":{{item}},"matchesSearch":{{(matches ? "true" : "false")}},"busy":false,"statusKey":"","dataReady":{{(ready ? "true" : "false")}},"operation":{{operation}},"listings":{{listings}},"history":[{"unitPrice":300,"quantity":1,"isHQ":false,"purchaseTime":"2026-12-28T10:00:00Z","buyerName":"x"}]}""";

    [Fact]
    public async Task Query_ReadsOffersAndSalesAndRecognisesOwnRetainersByName()
    {
        var host = new Host { Results = _ => Result(TwoOffers) };
        var (quote, problem) = await host.Lookup().QueryAsync(100, CancellationToken.None);

        Assert.Null(problem);
        Assert.Equal([100u], host.Searches);
        Assert.Empty(host.Cancels);
        var snapshot = quote!.ToSnapshot(new Dictionary<string, ulong> { ["我的雇员"] = 7 });
        Assert.True(snapshot.Complete);
        Assert.Equal([(false, 450u, 0ul), (true, 400u, 7ul)], snapshot.Offers.Select(o => (o.Hq, o.UnitPrice, o.RetainerId)));
        Assert.Equal((false, 300u), (snapshot.History[0].Hq, snapshot.History[0].UnitPrice));
    }

    [Fact]
    public async Task Query_WaitsUntilTheAnswerIsReadyAndForThisSearch()
    {
        var host = new Host { Results = n => n < 3 ? Result("[]", ready: false) : n < 5 ? Result("[]", matches: false) : Result(TwoOffers) };
        var (quote, _) = await host.Lookup().QueryAsync(100, CancellationToken.None);

        Assert.Equal(2, quote!.Listings.Count);
        Assert.Single(host.Searches);
    }

    [Fact]
    public async Task Query_MarksMannequinOffers()
    {
        var host = new Host { Results = _ => Result(TwoOffers) };
        var lookup = host.Lookup(readMannequins: _ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "11" }));
        var (quote, _) = await lookup.QueryAsync(100, CancellationToken.None);

        Assert.Equal([true, false], quote!.ToSnapshot(new Dictionary<string, ulong>()).Offers.Select(o => o.Mannequin));
    }

    [Theory]
    [InlineData("""[{"listingID":"1","itemID":100,"quantity":3,"isHQ":false,"retainerName":"a"}]""")]
    [InlineData("""[{"listingID":"1","itemID":100,"unitPrice":5,"quantity":3,"retainerName":"a"}]""")]
    [InlineData("""[{"listingID":"1","itemID":101,"unitPrice":5,"quantity":3,"isHQ":false,"retainerName":"a"}]""")]
    public async Task Query_RefusesOffersItCannotRead(string listings)
    {
        var host = new Host { Results = _ => Result(listings) };
        var (quote, problem) = await host.Lookup().QueryAsync(100, CancellationToken.None);

        Assert.Null(quote);
        Assert.NotNull(problem);
        Assert.Equal(["s-1", "s-1"], host.Cancels);
    }

    [Fact]
    public async Task Query_FailedSearchIsAskedOnceMoreAfterQuietingOthers()
    {
        var quieted = 0;
        var host = new Host();
        host.Results = _ => host.Searches.Count == 1
            ? Result("[]", ready: false, operation: """{"operationID":"s-1","state":"Failed","error":"rejected"}""")
            : Result(TwoOffers);
        var lookup = host.Lookup(onFailure: () => { quieted++; return Task.CompletedTask; });
        var (quote, _) = await lookup.QueryAsync(100, CancellationToken.None);

        Assert.NotNull(quote);
        Assert.Equal((2, 1), (host.Searches.Count, quieted));
    }

    [Fact]
    public async Task Query_StoppedByTheUserCancelsTheSearch()
    {
        var host = new Host { Results = _ => Result("[]", ready: false) };
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Lookup().QueryAsync(100, stop.Token));
        Assert.Equal(["s-1"], host.Cancels);
    }

    [Theory]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, false, true, true, false)]
    [InlineData(false, false, false, false, false)]
    public async Task Probe_TellsAPlaceWithoutMarketFromAModuleThatIsOff(bool canExecute, bool here, bool enabled, bool ready, bool canSearch)
    {
        static string J(bool b) => b ? "true" : "false";
        var host = new Host
        {
            Status = $$"""{"available":true,"canExecute":{{J(canExecute)}},"canPurchaseInCurrentArea":{{J(here)}},"busy":false,"statusKey":""}""",
            Module = $$"""{"available":true,"module":"VoidMarketBoard","enabled":{{J(enabled)}},"canEnable":true}""",
        };
        var status = await host.Lookup().ProbeAsync(CancellationToken.None);
        Assert.Equal((ready, canSearch), (status.Ready, status.CanSearchHere));
    }

    [Fact]
    public async Task Probe_WithoutOmniSaysSo()
    {
        var status = await new OmniMarketPriceLookup(new FakePluginInterface(), new NullPluginLog(), null, null).ProbeAsync(CancellationToken.None);
        Assert.False(status.Ready);
        Assert.Contains("未检测到 Omni Toolbox", status.Detail);
    }

    [Fact]
    public async Task WorldTravel_PassesTheWorldIdAndTurnsTheModuleOnForTheSessionOnly()
    {
        var plugin = new FakePluginInterface();
        var starts = new List<string>();
        var enabled = new List<(string, bool, bool)>();
        plugin.Register("OmniToolbox.Teleport.StartWorldTravel", new UnaryCallGate<string, Task<string>>(world =>
        {
            starts.Add(world);
            return Task.FromResult(enabled.Count == 0
                ? """{"accepted":false,"error":"module_unavailable","operationID":null}"""
                : """{"accepted":true,"error":null,"operationID":"t-1"}""");
        }));
        plugin.Register("OmniToolbox.Module.SetEnabled", new Three<string, bool, bool, Task<string>>((module, on, save) =>
        {
            enabled.Add((module, on, save));
            return Task.FromResult("""{"accepted":true}""");
        }));
        var travel = new OmniToolboxWorldTravel(plugin, new NullPluginLog(), TimeSpan.Zero);

        Assert.True(travel.IsInstalled());
        Assert.Equal("t-1", await travel.StartAsync(1043, CancellationToken.None));
        Assert.Equal(["1043", "1043"], starts);
        Assert.Equal([("FastWorldTravel", true, false)], enabled);
    }

    [Fact]
    public async Task WorldTravel_RefusedOrMissingLeavesItToTheNativeWay()
    {
        var plugin = new FakePluginInterface();
        plugin.Register("OmniToolbox.Teleport.StartWorldTravel", new UnaryCallGate<string, Task<string>>(_ =>
            Task.FromResult("""{"accepted":false,"error":"world_unavailable","operationID":null}""")));
        Assert.Null(await new OmniToolboxWorldTravel(plugin, new NullPluginLog()).StartAsync(1043, CancellationToken.None));
        var missing = new OmniToolboxWorldTravel(new FakePluginInterface(), new NullPluginLog());
        Assert.False(missing.IsInstalled());
        Assert.Null(await missing.StartAsync(1043, CancellationToken.None));
    }

    [Fact]
    public void Guard_UnloadsTheDailyRoutinesModuleForTheRunOnly()
    {
        var plugin = new FakePluginInterface();
        var calls = new List<string>();
        plugin.Register("DailyRoutines.IsModuleEnabled", new UnaryCallGate<string, bool?>(module => module == "AutoRetainerWork"));
        plugin.Register("DailyRoutines.UnloadModule", new Three<string, bool, bool, bool>((module, save, _) => { calls.Add($"off {module} {save}"); return true; }));
        plugin.Register("DailyRoutines.LoadModule", new BinaryCallGate<string, bool, bool>((module, save) => { calls.Add($"on {module} {save}"); return true; }));
        var guard = new RetainerAutomationGuard(plugin, new NullPluginLog());

        guard.Hold();
        guard.Hold();
        guard.Release();
        Assert.Equal(["off AutoRetainerWork False"], calls);
        guard.Release();
        guard.Release();
        guard.Restore();
        Assert.Equal(["off AutoRetainerWork False", "on AutoRetainerWork False"], calls);
    }

    [Fact]
    public void Guard_WithoutOtherPluginsIsFree()
    {
        var guard = new RetainerAutomationGuard(new FakePluginInterface(), new NullPluginLog());
        guard.Hold();
        Assert.False(guard.IsBusy);
        guard.Release();
    }

    [Fact]
    public void Guard_SeesOmniAtWork()
    {
        var plugin = new FakePluginInterface();
        plugin.Register("OmniToolbox.AutoRetainer.GetStatus", new FuncCallGate<Task<string>>(() => Task.FromResult("""{"busy":true}""")));
        var guard = new RetainerAutomationGuard(plugin, new NullPluginLog());
        Assert.True(SpinWait.SpinUntil(() => guard.IsBusy, TimeSpan.FromSeconds(5)));
    }

    private sealed class Host
    {
        private int _reads;

        public Host()
        {
            Plugin.Plugins.Add(new InstalledPluginState { InternalName = "OmniToolbox", Version = new Version(1, 2, 3, 4), IsLoaded = true });
            Plugin.Register("OmniToolbox.Module.GetStatus", new UnaryCallGate<string, Task<string>>(_ => Task.FromResult(Module)));
            Plugin.Register("OmniToolbox.Market.GetStatus", new FuncCallGate<Task<string>>(() => Task.FromResult(Status)));
            Plugin.Register("OmniToolbox.Market.StartSearch", new UnaryCallGate<uint, Task<string>>(item =>
            {
                Searches.Add(item);
                return Task.FromResult("""{"accepted":true,"error":null,"operationID":"s-1"}""");
            }));
            Plugin.Register("OmniToolbox.Market.GetResult", new UnaryCallGate<string, Task<string>>(_ => Task.FromResult(Results(++_reads))));
            Plugin.Register("OmniToolbox.Market.Cancel", new UnaryCallGate<string, Task<string>>(id =>
            {
                Cancels.Add(id);
                return Task.FromResult("""{"accepted":true}""");
            }));
        }

        public FakePluginInterface Plugin { get; } = new();
        public string Status { get; init; } = """{"available":true,"canExecute":true,"canPurchaseInCurrentArea":true,"busy":false}""";
        public string Module { get; init; } = """{"module":"VoidMarketBoard","enabled":true}""";
        public Func<int, string> Results { get; set; } = _ => "{}";
        public List<uint> Searches { get; } = [];
        public List<string> Cancels { get; } = [];

        public OmniMarketPriceLookup Lookup(
            Func<uint, Task<IReadOnlySet<string>>>? readMannequins = null, Func<Task>? onFailure = null)
            => new(Plugin, new NullPluginLog(), new OmniMarketPriceLookup.LookupTiming(
                TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.Zero, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5),
                TimeSpan.FromMilliseconds(5)), readMannequins, onFailure);
    }

    private sealed class Three<T1, T2, T3, TResult>(Func<T1, T2, T3, TResult> function) : ICallGateSubscriber<T1, T2, T3, TResult>
    {
        public bool HasFunction => true;

        public TResult InvokeFunc(T1 argument1, T2 argument2, T3 argument3) => function(argument1, argument2, argument3);
    }
}
