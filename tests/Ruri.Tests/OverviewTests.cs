using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Ruri.Core.Integrations;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Xunit;

namespace Ruri.Tests;

public sealed class ChangelogTests
{
    private static readonly Version Current = new(0, 1, 9, 1);

    private const string Sample = """
        [
          { "version": "0.1.9.0", "date": "2026-11-22", "added": ["a"] },
          { "version": "0.1.10", "fixed": [" b ", "", null] },
          { "version": "next", "improved": ["c"] },
          { "version": "v0.1.9.1", "date": "2026-11-22", "added": ["d"], "fixed": ["e"] }
        ]
        """;

    [Fact]
    public void NextComesFirstThenTheVersionsByNumber()
    {
        var entries = Changelog.Parse(Sample);
        Assert.Equal([null, new(0, 1, 10, 0), new(0, 1, 9, 1), new(0, 1, 9, 0)], entries.Select(static entry => entry.Version));
        Assert.Equal(["b"], entries[1].Fixed);
        Assert.Equal(string.Empty, entries[1].Date);
        Assert.Equal(["新增", "修复"], entries[2].Groups.Select(static group => group.Label));
    }

    [Theory]
    [InlineData("""[{ "version": "abc" }]""")]
    [InlineData("""[{ "date": "2026-11-22" }]""")]
    [InlineData("[null]")]
    [InlineData("""[{ "version": "0.1.9" }, { "version": "v0.1.9.0" }]""")]
    [InlineData("""[{ "version": "next" }, { "version": "next" }]""")]
    public void WrongFilesAreRefused(string json) => Assert.Throws<FormatException>(() => Changelog.Parse(json));

    [Fact]
    public void VersionsCompareByNumberAndIgnoreMissingParts()
    {
        Assert.True(Changelog.ParseVersion("0.1.10") > Changelog.ParseVersion("v0.1.9.1"));
        Assert.Equal(Changelog.ParseVersion("0.1.9"), Changelog.ParseVersion("0.1.9.0"));
        Assert.Null(Changelog.ParseVersion("next"));
        Assert.Null(Changelog.ParseVersion(null));
        Assert.Equal("v0.1.9.0", Changelog.Label(new Version(0, 1, 9)));
    }

    [Fact]
    public void NextIsUnreleasedUntilThePluginIsNewerThanEveryListedVersion()
    {
        var entries = Changelog.Parse("""[{ "version": "next", "added": ["x"] }, { "version": "0.1.9.1", "added": ["y"] }]""");
        Assert.Equal("下个版本", Changelog.Title(entries[0], entries, Current));
        Assert.False(Changelog.IsCurrent(entries[0], entries, Current));
        Assert.True(Changelog.IsCurrent(entries[1], entries, Current));

        var newer = new Version(0, 1, 9, 2);
        Assert.Equal("v0.1.9.2", Changelog.Title(entries[0], entries, newer));
        Assert.True(Changelog.IsCurrent(entries[0], entries, newer));
        Assert.False(Changelog.IsCurrent(entries[1], entries, newer));
    }

    [Fact]
    public void DotStaysUntilTheNotesOfThisVersionWereOpened()
    {
        var entries = Changelog.Parse("""[{ "version": "next", "added": ["x"] }, { "version": "0.1.9.1", "added": ["y"] }]""");
        var released = entries.Skip(1).ToArray();

        Assert.True(Changelog.HasUnseen(null, released, Current));
        Assert.True(Changelog.HasUnseen("", released, Current));
        Assert.True(Changelog.HasUnseen("0.1.9.0", released, Current));
        Assert.True(Changelog.HasUnseen("nonsense", released, Current));
        Assert.False(Changelog.HasUnseen(Changelog.Stamp(released, Current), released, Current));
        Assert.False(Changelog.HasUnseen("0.1.10.0", released, Current));

        // Notes for the next version are new even when those of this one were read.
        Assert.Equal("0.1.9.1+", Changelog.Stamp(entries, Current));
        Assert.True(Changelog.HasUnseen("0.1.9.1", entries, Current));
        Assert.False(Changelog.HasUnseen("0.1.9.1+", entries, Current));
        Assert.True(Changelog.HasUnseen("0.1.9.1+", entries, new Version(0, 1, 9, 2)));
        Assert.False(Changelog.HasUnseen("0.1.9.2", entries, new Version(0, 1, 9, 2)));

        Assert.False(Changelog.HasUnseen(null, [], Current));
    }

    [Fact]
    public void SeenVersionIsKeptInTheConfiguration()
    {
        Assert.Equal(string.Empty, new PluginConfiguration().ChangelogSeen);
        var saved = JsonConvert.SerializeObject(new PluginConfiguration { ChangelogSeen = "0.1.9.1+" });
        Assert.Equal("0.1.9.1+", JsonConvert.DeserializeObject<PluginConfiguration>(saved)!.ChangelogSeen);
    }

    [Fact]
    public void EmbeddedNotesAreCompleteAndShort()
    {
        var entries = Changelog.Entries;
        Assert.NotEmpty(entries);
        var project = File.ReadAllText(Path.Combine(RepositoryFiles.Root, "src", "Ruri.Plugin", "Ruri.Plugin.csproj"));
        var version = Changelog.ParseVersion(Regex.Match(project, "<Version>([^<]+)</Version>").Groups[1].Value)!;
        Assert.True(entries.Any(entry => Changelog.IsCurrent(entry, entries, version)), "No notes for the version of the project file.");

        foreach (var entry in entries)
        {
            Assert.NotEmpty(entry.Groups);
            if (entry.Version is not null)
                Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", entry.Date);
            foreach (var line in entry.Groups.SelectMany(static group => group.Lines))
            {
                Assert.InRange(line.Length, 2, 40);
                Assert.DoesNotContain("�", line);
            }
        }
    }
}

public sealed class FeatureCatalogTests
{
    [Fact]
    public void IdsNamesAndOperationsAreUnique()
    {
        Assert.Equal(FeatureCatalog.All.Count, FeatureCatalog.All.Select(static feature => feature.Id).Distinct().Count());
        Assert.Equal(FeatureCatalog.All.Count, FeatureCatalog.All.Select(static feature => feature.Name).Distinct().Count());
        var operations = FeatureCatalog.All.SelectMany(static feature => feature.OperationNames).ToArray();
        Assert.Equal(operations.Length, operations.Distinct().Count());
    }

    [Fact]
    public void EveryPageAndGroupIsReachable()
    {
        var pages = FeatureCatalog.All.Select(static feature => feature.Target.Page).ToHashSet();
        Assert.Equal(Enum.GetValues<NavPage>().ToHashSet(), pages);
        Assert.Equal(Enum.GetValues<FeatureGroup>().ToHashSet(), FeatureCatalog.All.Select(static feature => feature.Group).ToHashSet());
        Assert.Equal(
            Enum.GetValues<SettingsSection>().Except([SettingsSection.Cosmic]).ToHashSet(),
            FeatureCatalog.All.Select(static feature => feature.Target.Section).OfType<SettingsSection>().ToHashSet());
        Assert.All(
            FeatureCatalog.All.Where(static feature => feature.Target.Page == NavPage.Settings),
            static feature => Assert.NotNull(feature.Target.Section));
    }

    [Fact]
    public void EveryCardATileLeadsToExists()
    {
        var sources = RepositoryFiles.WindowSources();
        foreach (var card in FeatureCatalog.All.Select(static feature => feature.Target.Card).OfType<string>().Distinct())
            Assert.Contains($"LuminLayout.Card(\"{card}\"", sources);
    }

    [Fact]
    public void EveryTaskThePagesStartBelongsToAFeature()
    {
        var sources = RepositoryFiles.WindowSources();
        var names = Regex.Matches(sources, """(?:TryStartProgression|StartIsland|TryStartOperation)\(\s*(?:dryRun \? "([^"]+)" : )?"([^"]+)"[,)]""")
            .SelectMany(static match => new[] { match.Groups[1].Value, match.Groups[2].Value })
            .Where(static name => name.Length > 0)
            .ToHashSet();
        Assert.True(names.Count >= 25, $"Only {names.Count} operation names found: the pattern no longer fits the pages.");
        Assert.All(names, static name => Assert.True(FeatureCatalog.ForOperation(name) is not null, name));
    }

    [Fact]
    public void ExecuteButtonCountsForTheModeItRunsIn()
    {
        Assert.Equal("orders", FeatureCatalog.ForOperation("order execution", OperationMode.Orders)?.Id);
        Assert.Equal("combat-leveling", FeatureCatalog.ForOperation("order execution", OperationMode.Leveling)?.Id);
        Assert.Equal("island", FeatureCatalog.ForOperation("无人岛", OperationMode.Leveling)?.Id);
        Assert.Null(FeatureCatalog.ForOperation("不认识的操作", OperationMode.Orders));
        Assert.Null(FeatureCatalog.ForOperation(null));
    }

    [Theory]
    [InlineData("理符", "leves")]
    [InlineData("蛮族", "allied")]
    [InlineData("hq", "orders")]
    [InlineData("masterplayer", "quest-settings")]
    [InlineData("水晶都 交纳", "trade-quests")]
    [InlineData("空岛", "diadem")]
    public void SearchFindsByNameAndKeyword(string query, string id)
        => Assert.Contains(FeatureCatalog.Search(query), feature => feature.Id == id);

    [Fact]
    public void SearchNeedsEveryWordAndAnEmptyOneShowsAll()
    {
        Assert.Same(FeatureCatalog.All, FeatureCatalog.Search("  "));
        Assert.Same(FeatureCatalog.All, FeatureCatalog.Search(null));
        Assert.Empty(FeatureCatalog.Search("理符 无人岛"));
        Assert.Empty(FeatureCatalog.Search("没有这个功能"));
        Assert.Equal(["gc-supply", "leves", "custom-delivery"], FeatureCatalog.Search("票据　部族").Select(static feature => feature.Id));
    }

    private static FeatureContext Context(
        string? running = null,
        bool cosmic = false,
        Dictionary<FeatureNeed, string>? missing = null,
        IReadOnlySet<uint>? quests = null,
        Dictionary<string, string>? details = null)
        => new(FeatureCatalog.ForOperation(running), cosmic, missing ?? [], quests, details ?? []);

    private static FeatureStatus Status(string id, FeatureContext context) => FeatureStatusPolicy.Describe(FeatureCatalog.Find(id)!, context);

    [Fact]
    public void RunningComesBeforeAnythingMissing()
    {
        var missing = new Dictionary<FeatureNeed, string> { [FeatureNeed.Vnavmesh] = "缺 vnavmesh", [FeatureNeed.Cosmic] = "Live 未开启" };
        Assert.Equal(new FeatureStatus("运行中", LuminTone.Info, true), Status("leves", Context("理符", missing: missing)));
        Assert.Equal(new FeatureStatus("缺 vnavmesh", LuminTone.Warn), Status("gc-supply", Context("理符", missing: missing)));
        Assert.True(Status("cosmic", Context(cosmic: true, missing: missing)).Running);
        Assert.Equal("Live 未开启", Status("cosmic", Context(missing: missing)).Text);
    }

    [Fact]
    public void MissingQuestShowsOnlyWhenItIsKnown()
    {
        Assert.Equal("可用", Status("collectables", Context()).Text);
        var missing = Status("collectables", Context(quests: new HashSet<uint>()));
        Assert.Equal("缺任务「一流工匠的新工作」", missing.Text);
        Assert.Equal(LuminTone.Warn, missing.Tone);
        Assert.Equal("可用", Status("collectables", Context(quests: new HashSet<uint> { FeatureCatalog.CollectablesQuest })).Text);
        Assert.All(FeatureCatalog.Quests, static quest => Assert.NotEqual(quest.ToString(), FeatureCatalog.QuestName(quest)));
    }

    [Fact]
    public void FormerCommandsLeadToTheirCards()
    {
        Assert.Equal(new FeatureTarget(NavPage.Scrips, Card: "custom-delivery"), FeatureCatalog.Find("custom-delivery")!.Target);
        Assert.Equal(new FeatureTarget(NavPage.Inventory, Card: "inv-reprice"), FeatureCatalog.Find("reprice")!.Target);
        Assert.Equal(new FeatureTarget(NavPage.Inventory, Card: "inv-gains"), FeatureCatalog.Find("clean-gains")!.Target);
        Assert.Equal("custom-delivery", FeatureCatalog.ForOperation("读取老主顾")?.Id);
        Assert.Equal("reprice", FeatureCatalog.ForOperation("改价预览")?.Id);
        Assert.Equal("clean-gains", FeatureCatalog.ForOperation("清理新物品预览")?.Id);
    }

    [Fact]
    public void AvailableTilesShowTheirFactOrPlace()
    {
        Assert.Equal("4 个方案", Status("presets", Context(details: new() { ["presets"] = "4 个方案" })).Text);
        Assert.Equal("可用", Status("custom-delivery", Context()).Text);
        Assert.Equal("收益", Status("profit", Context()).Text);
        Assert.Equal(new FeatureStatus("可用", LuminTone.Good), Status("leves", Context()));
        Assert.Equal("缺 vnavmesh", FeatureStatusPolicy.MissingPlugin(IntegrationStatus.Unavailable("vnavmesh", "未安装")));
        Assert.Null(FeatureStatusPolicy.MissingPlugin(IntegrationStatus.Available("vnavmesh", false)));
    }
}

public sealed class NavRailTests
{
    private static readonly int[] Sizes = NavCatalog.Groups.Select(static group => group.Pages.Count).ToArray();

    [Fact]
    public void EveryPageIsInExactlyOneGroupAndOverviewIsFirst()
    {
        var pages = NavCatalog.Groups.SelectMany(static group => group.Pages).ToArray();
        Assert.Equal(Enum.GetValues<NavPage>().OrderBy(static page => page), pages.OrderBy(static page => page));
        Assert.Equal(NavPage.Overview, pages[0]);
        Assert.Equal(NavCatalog.PageCount, pages.Length);
        Assert.All(pages, static page => Assert.NotEqual(page.ToString(), NavCatalog.Label(page)));
    }

    [Fact]
    public void PageNumbersAreStable()
    {
        Assert.Equal(0, (int)NavPage.Workspace);
        Assert.Equal(11, (int)NavPage.Island);
        Assert.Equal(12, (int)NavPage.Settings);
        Assert.Equal(13, (int)NavPage.Diagnostics);
        Assert.Equal(Enumerable.Range(0, NavCatalog.PageCount), Enum.GetValues<NavPage>().Select(static page => (int)page));
    }

    [Theory]
    [InlineData(700f, "Rows")]
    [InlineData(505f, "Rows")]
    [InlineData(430f, "RowsCompact")]
    [InlineData(300f, "Grid")]
    public void ShortWindowsGetADenserRailThatStillShowsEverything(float height, string mode)
    {
        var layout = NavRailPolicy.Compute(height, Sizes);
        Assert.Equal(mode, layout.Mode.ToString());
        Assert.True(layout.ContentHeight + NavRailPolicy.PaddingY * 2f <= height, $"{layout.ContentHeight} in {height}");
    }

    [Fact]
    public void EveryHeightFromTheSmallestWindowUpFits()
    {
        for (var height = 270f; height < 1200f; height++)
        {
            var layout = NavRailPolicy.Compute(height, Sizes);
            Assert.True(layout.ContentHeight + NavRailPolicy.PaddingY * 2f <= height, $"{layout} in {height}");
        }

        Assert.Equal(NavRailPolicy.MinCell, NavRailPolicy.Compute(50f, Sizes).ItemHeight);
    }
}

internal static class RepositoryFiles
{
    public static string Root
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ruri.sln")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new DirectoryNotFoundException("Ruri.sln");
        }
    }

    public static string WindowSources()
        => string.Join("\n", Directory.GetFiles(Path.Combine(Root, "src", "Ruri.Plugin", "Windows"), "MainWindow*.cs").Select(File.ReadAllText));
}
