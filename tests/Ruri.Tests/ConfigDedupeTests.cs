using System;
using System.Linq;
using Newtonsoft.Json;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class ConfigDedupeTests
{
    private static readonly uint[] Crafters = [8, 9, 10, 11, 12, 13, 14, 15];
    private static readonly uint[] RelicOrder = [16, 17, 18, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>Same shape as PluginConfigStorage: the data object already exists when the file is read.</summary>
    private sealed class Storage
    {
        public int Version { get; set; } = 1;

        public PluginConfiguration Data { get; set; } = new();
    }

    /// <summary>Dalamud's plugin configuration serializer settings.</summary>
    private static readonly JsonSerializerSettings Settings = new()
    {
        TypeNameAssemblyFormatHandling = TypeNameAssemblyFormatHandling.Simple,
        TypeNameHandling = TypeNameHandling.Objects,
    };

    private static PluginConfiguration Load(string json)
    {
        var configuration = JsonConvert.DeserializeObject<Storage>(json, Settings)!.Data;
        PluginConfigurationMigration.Apply(configuration);
        return configuration;
    }

    private static PluginConfiguration Reload(PluginConfiguration configuration)
        => Load(JsonConvert.SerializeObject(new Storage { Data = configuration }, Settings));

    [Fact]
    public void UntickedJobsAndOwnOrdersComeBackAsSaved()
    {
        var configuration = new PluginConfiguration();
        configuration.FirmamentJobs.Remove(8);
        configuration.GcSupplyJobs.Remove(18);
        configuration.LeveJobs.Clear();
        configuration.CosmicRelicSelected.RemoveAll(static job => job != 9);
        configuration.CosmicRelicOrder.Reverse();

        for (var restart = 0; restart < 3; restart++)
        {
            configuration = Reload(configuration);
            Assert.Equal(Crafters.Skip(1), configuration.FirmamentJobs);
            Assert.DoesNotContain(18u, configuration.GcSupplyJobs);
            Assert.Equal(10, configuration.GcSupplyJobs.Count);
            Assert.Empty(configuration.LeveJobs);
            Assert.Equal([9u], configuration.CosmicRelicSelected);
            Assert.Equal(RelicOrder.Reverse(), configuration.CosmicRelicOrder);
        }
    }

    [Fact]
    public void EveryListSettingSurvivesAReload()
    {
        // Also covers lists with defaults that are added later.
        var lists = typeof(PluginConfiguration).GetProperties().Where(static p => p.PropertyType == typeof(System.Collections.Generic.List<uint>)).ToArray();
        Assert.NotEmpty(lists);
        var configuration = new PluginConfiguration();
        foreach (var list in lists)
            list.SetValue(configuration, new System.Collections.Generic.List<uint> { 77, 5 });
        var loaded = Reload(configuration);
        foreach (var list in lists)
            Assert.Equal(new uint[] { 77, 5 }, (System.Collections.Generic.List<uint>)list.GetValue(loaded)!);
    }

    [Theory]
    [InlineData("{\"Data\":{\"Version\":4}}")]
    [InlineData("{\"Data\":{\"Version\":4,\"FirmamentJobs\":null,\"CosmicRelicOrder\":null}}")]
    [InlineData("{}")]
    public void ConfigsFromBeforeTheSettingGetTheDefaults(string json)
    {
        var configuration = Load(json);
        Assert.Equal(Crafters, configuration.FirmamentJobs);
        Assert.Equal(RelicOrder, configuration.CosmicRelicOrder);
        Assert.Equal(RelicOrder, configuration.CosmicRelicSelected);
        Assert.Equal(11, configuration.GcSupplyJobs.Count);
        Assert.Equal(9, configuration.LeveJobs.Count);
    }

    [Fact]
    public void DeduplicateJobLists_DropsTheCopiesTheLoaderAppended()
    {
        var config = new PluginConfiguration();
        config.FirmamentJobs.AddRange(Crafters);
        config.CosmicRelicOrder.AddRange(RelicOrder);
        Assert.True(PluginConfigurationMigration.DeduplicateJobLists(config));
        Assert.Equal(Crafters, config.FirmamentJobs);
        Assert.Equal(RelicOrder, config.CosmicRelicOrder);
        Assert.False(PluginConfigurationMigration.DeduplicateJobLists(config));
    }

    [Fact]
    public void ADoubledSavedListBecomesWhatThePlayerSaved()
    {
        // defaults + defaults + the player's own order, as older builds wrote it.
        uint[] own = [9, 8, 18, 17, 16, 10, 11, 12, 13, 14, 15];
        var saved = new PluginConfiguration
        {
            CosmicRelicOrder = [.. RelicOrder, .. RelicOrder, .. own],
            FirmamentJobs = [.. Crafters, 8, 9],
            // Edited in front after the loader doubled it: the front is the latest order.
            CosmicRelicSelected = [.. own, .. RelicOrder],
            // No copies: a job the player added himself.
            LeveJobs = [8, 9, 10, 11, 12, 13, 14, 15, 18, 16],
            // The player's entries twice, no defaults.
            AlliedSocietyPriority = [3, 1, 3, 1],
        };
        var loaded = Reload(saved);
        Assert.Equal(own, loaded.CosmicRelicOrder);
        Assert.Equal(new uint[] { 8, 9 }, loaded.FirmamentJobs);
        Assert.Equal(own, loaded.CosmicRelicSelected);
        Assert.Equal(new uint[] { 8, 9, 10, 11, 12, 13, 14, 15, 18, 16 }, loaded.LeveJobs);
        Assert.Equal(new uint[] { 3, 1 }, loaded.AlliedSocietyPriority);
        Assert.False(PluginConfigurationMigration.DeduplicateJobLists(loaded));
    }

    [Fact]
    public void DebugCommandsAreOffByDefault()
        => Assert.False(Load("{}").DebugCommands);
}
