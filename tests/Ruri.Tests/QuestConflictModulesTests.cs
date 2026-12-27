using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Ruri.Adapters.Dalamud;
using Ruri.Adapters.Dalamud.Quests;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestConflictModulesTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"ruri-conflicts-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_file);

    [Fact]
    public async Task EverythingIsOffWhileHeldAndOnAfterwards()
    {
        var world = new World();
        await using var modules = world.Build(_file);
        modules.Suspend();
        await Until(() => world.Modules["AutoTalkSkip"] == false && world.Features["Auto-select Turn-ins"] == false);
        await Until(() => File.Exists(_file));
        Assert.True(world.Stopped);
        Assert.True(world.Modules["MarketHelper"]);
        Assert.False(world.Modules["AutoCutsceneSkip"]);

        await modules.ResumeAsync();
        Assert.True(world.Modules["AutoTalkSkip"]);
        Assert.True(world.Features["Auto-select Turn-ins"]);
        // Was off before, so it stays off.
        Assert.False(world.Modules["AutoCutsceneSkip"]);
        Assert.False(world.Features["Auto-Summon Chocobo"]);
        Assert.False(world.Stopped);
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public async Task AModuleThatComesBackIsTurnedOffAgain()
    {
        var world = new World();
        await using var modules = world.Build(_file);
        modules.Suspend();
        await Until(() => !world.Modules["AutoTalkSkip"]);
        world.Modules["AutoTalkSkip"] = true;
        await Until(() => !world.Modules["AutoTalkSkip"]);
    }

    [Fact]
    public async Task AFeatureThePlayerTurnsOnMeanwhileIsTheirs()
    {
        var world = new World();
        await using var modules = world.Build(_file);
        modules.Suspend();
        await Until(() => !world.Features["Auto-select Turn-ins"]);
        world.Features["Auto-Summon Chocobo"] = true;
        await Task.Delay(700);
        Assert.True(world.Features["Auto-Summon Chocobo"]);
    }

    [Fact]
    public async Task LoadingIsTriedAgain()
    {
        var world = new World { RefusedLoads = 2 };
        await using var modules = world.Build(_file);
        modules.Suspend();
        await Until(() => !world.Modules["AutoTalkSkip"]);
        await modules.ResumeAsync();
        Assert.True(world.Modules["AutoTalkSkip"]);
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public async Task UnloadInTheMiddleOfAQuestTurnsOnWithoutTheFrameworkQueue()
    {
        var world = new World();
        var modules = world.Build(_file);
        modules.Suspend();
        await Until(() => !world.Modules["AutoTalkSkip"] && File.Exists(_file));
        FrameworkThreadGateLifetime.BeginShutdown(world.Framework);

        // The run that was cut off must not wait for the thread that waits for it.
        var runs = modules.ResumeAsync();
        await runs.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(world.Modules["AutoTalkSkip"]);
        modules.ResumeNow();
        Assert.True(world.Modules["AutoTalkSkip"]);
        Assert.True(world.Features["Auto-select Turn-ins"]);
        Assert.False(File.Exists(_file));
        modules.Suspend();
        await Task.Delay(50);
        Assert.True(world.Modules["AutoTalkSkip"]);
    }

    [Fact]
    public async Task WhatAnEarlierInstanceLeftOffIsTurnedOn()
    {
        new QuestConflictRecord("game", ["AutoTalkSkip", "NotOurs"], ["Auto-select Turn-ins"]).Write(_file);
        var world = new World { Modules = { ["AutoTalkSkip"] = false, ["NotOurs"] = false }, Features = { ["Auto-select Turn-ins"] = false } };
        await world.Build(_file).RestoreLeftoversAsync();
        Assert.True(world.Modules["AutoTalkSkip"]);
        Assert.False(world.Modules["NotOurs"]);
        Assert.True(world.Features["Auto-select Turn-ins"]);
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public async Task AfterARestartOfTheGameOnlySavedSettingsAreTurnedOn()
    {
        new QuestConflictRecord("another game", ["AutoTalkSkip"], ["Auto-select Turn-ins"]).Write(_file);
        var world = new World { Modules = { ["AutoTalkSkip"] = false }, Features = { ["Auto-select Turn-ins"] = false } };
        await world.Build(_file).RestoreLeftoversAsync();
        // The player turned it off; DailyRoutines started with that.
        Assert.False(world.Modules["AutoTalkSkip"]);
        Assert.True(world.Features["Auto-select Turn-ins"]);
    }

    [Fact]
    public void UnloadBeforeTheLeftoversWereReadKeepsThem()
    {
        new QuestConflictRecord("game", ["AutoTalkSkip"], []).Write(_file);
        new World().Build(_file).ResumeNow();
        Assert.True(File.Exists(_file));
    }

    [Fact]
    public async Task FeaturesStayNotedWhilePandoraIsNotThere()
    {
        new QuestConflictRecord("another game", [], ["Auto-select Turn-ins"]).Write(_file);
        var world = new World { Features = { ["Auto-select Turn-ins"] = false } };
        world.Interface.Plugins.Clear();
        await world.Build(_file).RestoreLeftoversAsync();
        Assert.Equal(["Auto-select Turn-ins"], QuestConflictRecord.Read(_file)!.Features);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("nonsense")]
    [InlineData("null")]
    public void ABrokenNoteIsIgnored(string json) => Assert.Null(QuestConflictRecord.Parse(json));

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class World
    {
        public World()
        {
            Interface.Plugins.Add(new InstalledPluginState { InternalName = "PandorasBox", Version = new Version(1, 6), IsLoaded = true });
            Interface.Register("DailyRoutines.IsModuleEnabled", new UnaryCallGate<string, bool?>(name => Modules.TryGetValue(name, out var on) ? on : null));
            Interface.Register("DailyRoutines.UnloadModule", new TernaryCallGate<string, bool, bool, bool>((name, _, saved) =>
            {
                Assert.False(saved);
                Modules[name] = false;
                return true;
            }));
            Interface.Register("DailyRoutines.LoadModule", new BinaryCallGate<string, bool, bool>((name, saved) =>
            {
                Assert.False(saved);
                if (RefusedLoads-- > 0)
                    return false;
                Modules[name] = true;
                return true;
            }));
            Interface.Register("PandorasBox.GetFeatureEnabled", new UnaryCallGate<string, bool?>(name => Features.TryGetValue(name, out var on) ? on : null));
            Interface.Register("PandorasBox.SetFeatureEnabled", new BinaryCallGate<string, bool, object>(null, (name, on) => Features[name] = on));
        }

        public FakePluginInterface Interface { get; } = new();

        public FakeFramework Framework { get; } = new();

        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Modules { get; } = new(
            new Dictionary<string, bool> { ["AutoTalkSkip"] = true, ["AutoCutsceneSkip"] = false, ["MarketHelper"] = true });

        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Features { get; } = new(
            new Dictionary<string, bool> { ["Auto-select Turn-ins"] = true, ["Auto-Summon Chocobo"] = false });

        public int RefusedLoads { get; set; }

        public bool Stopped { get; private set; }

        public QuestConflictModules Build(string file)
            => new(Interface, Framework, new NullPluginLog(), file, stop => Stopped = stop, "game", TimeSpan.FromMilliseconds(5));
    }
}
