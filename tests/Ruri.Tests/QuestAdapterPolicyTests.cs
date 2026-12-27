using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud.Quests;
using Ruri.Core.Quests;
using Ruri.Quests.Dialogue;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Ruri.Quests.Work;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestAdapterPolicyTests
{
    // ---------------- reward window ----------------

    private static QuestRewardOption Option(uint id, uint price = 0, int? upgrade = null, bool hq = false) => new(id, 1, hq, price, upgrade);

    [Fact]
    public void TheBestShownRewardIsTakenByItsPlaceInTheWindow()
    {
        // Seen 2026-11-24 (quest 2614): three materia.
        Assert.Equal(2, QuestRewardChoice.ChooseOffered([5703, 5708, 5713], [Option(5713, 9), Option(5703, 1), Option(5708, 5)]));
        Assert.Equal(1, QuestRewardChoice.ChooseOffered([1, 2], [Option(1, 900), Option(2, 5, upgrade: 10)]));
    }

    [Fact]
    public void ARewardThatIsNotShownIsNotTaken()
        => Assert.Equal(0, QuestRewardChoice.ChooseOffered([7, 0, 0], [Option(9, 1000), Option(7, 1)]));

    [Fact]
    public void AWindowThatShowsNothingTheQuestListsIsNotAnswered()
    {
        Assert.Equal(-1, QuestRewardChoice.ChooseOffered([7, 8], [Option(9)]));
        Assert.Equal(-1, QuestRewardChoice.ChooseOffered([], [Option(9)]));
        Assert.Equal(-1, QuestRewardChoice.ChooseOffered([0, 0], [Option(9)]));
        Assert.Equal(-1, QuestRewardChoice.ChooseOffered([7], []));
    }

    [Fact]
    public void HighQualityIsShownWithAMillionOnTop()
    {
        Assert.Equal(1, QuestRewardChoice.ChooseOffered([7, 1_000_007], [Option(7, 10), Option(7, 100, hq: true)]));
        // The quality of the sheet and of the window need not agree when there is only one.
        Assert.Equal(0, QuestRewardChoice.ChooseOffered([1_000_007], [Option(7)]));
        Assert.Equal(0, QuestRewardChoice.ChooseOffered([7], [Option(7, hq: true)]));
    }

    // ---------------- names ----------------

    [Theory]
    [InlineData("极限讨伐战", "突破阻隔", "某地", "极限讨伐战")]
    [InlineData("", "突破阻隔", "某地", "突破阻隔")]
    [InlineData(null, " ", "某地", "某地")]
    [InlineData(null, null, null, "单人任务")]
    public void ADutyAlwaysHasAName(string? own, string? quest, string? place, string expected)
        => Assert.Equal(expected, QuestDutyNames.Of(own, quest, place));

    // ---------------- yes / no ----------------

    [Theory]
    [InlineData("要前往A4调查平台吗？", true)]
    [InlineData("确定要交出这些道具吗？", true)]
    [InlineData("要交出的道具镶嵌有魔晶石，确定要交出吗？", false)]
    [InlineData("要加入某某的小队吗？", false)]
    [InlineData("要放弃任务“雷雨将至”吗？", false)]
    [InlineData("要接受决斗吗？", false)]
    [InlineData("陷入无法战斗状态。\n要传送到返回点吗？", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyQuestQuestionsAreConfirmed(string? question, bool expected) => Assert.Equal(expected, QuestYesNo.MayConfirm(question));

    // ---------------- gathering ----------------

    private static RuriQuestWork Work(int owned, Func<QuestGatherItem, string?>? engine, List<uint> jobs, int collectables = 0)
    {
        var game = QuestRunnerTests.DefaultProxy<IQuestGame>.Create((name, args) =>
        {
            switch (name)
            {
                case nameof(IQuestGame.ItemStockAsync):
                    return Task.FromResult(new QuestItemStock(owned));
                case nameof(IQuestGame.CollectableStockAsync):
                    return Task.FromResult(collectables);
                case nameof(IQuestGame.SwitchJobAsync):
                    jobs.Add((uint)args[0]!);
                    return Task.FromResult(true);
                default:
                    return null;
            }
        });
        return new RuriQuestWork(
            game, QuestRunnerTests.DefaultProxy<IQuestTravel>.Create(static (_, _) => null),
            QuestRunnerTests.DefaultProxy<IQuestNodeWindow>.Create(static (_, _) => null),
            new QuestWorkEngines { GatherItem = engine is null ? null : (item, _, _) => Task.FromResult(engine(item)) }, static _ => { }, static id => id.ToString());
    }

    [Fact]
    public async Task OnlyWhatIsMissingIsGathered()
    {
        var asked = 0;
        var work = Work(3, item => { asked = item.ItemCount; return null; }, []);
        Assert.Null(await work.GatherAsync(new QuestGatherItem { ItemId = 5106, ItemCount = 5 }, null, 16, CancellationToken.None));
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task CollectablesCountByTheirRating()
    {
        var asked = 0;
        // Three in the bag, one of them good enough.
        var work = Work(3, item => { asked = item.ItemCount; return null; }, [], collectables: 1);
        Assert.Null(await work.GatherAsync(new QuestGatherItem { ItemId = 5106, ItemCount = 3, Collectability = 600 }, null, 16, CancellationToken.None));
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task NothingIsDoneWhenEnoughIsOwned()
    {
        var jobs = new List<uint>();
        var work = Work(5, _ => throw new InvalidOperationException(), jobs);
        Assert.Null(await work.GatherAsync(new QuestGatherItem { ItemId = 5106, ItemCount = 5 }, null, 16, CancellationToken.None));
        Assert.Empty(jobs);
    }

    [Fact]
    public async Task TheEnginesReasonIsKeptWhenThereAreNoNodes()
    {
        var work = Work(0, _ => "背包满了", []);
        Assert.Equal("背包满了", await work.GatherAsync(new QuestGatherItem { ItemId = 5106, ItemCount = 5 }, null, 16, CancellationToken.None));
        Assert.Equal("没有这件物品的采集点数据", await Work(0, null, []).GatherAsync(new QuestGatherItem { ItemId = 2_000_001, ItemCount = 1 }, null, 16, CancellationToken.None));
    }

    // ---------------- shops ----------------

    private static async Task<(string? Why, double Seconds)> BuyAsync(Func<double, int> owned, Func<double, string?> refusal, string? noShop = null)
    {
        var seconds = 0.0;
        var game = QuestRunnerTests.DefaultProxy<IQuestGame>.Create((name, _) =>
            name == nameof(IQuestGame.ItemStockAsync) ? Task.FromResult(new QuestItemStock(owned(seconds))) : null);
        var work = new RuriQuestWork(
            game, QuestRunnerTests.DefaultProxy<IQuestTravel>.Create(static (_, _) => null),
            QuestRunnerTests.DefaultProxy<IQuestNodeWindow>.Create(static (_, _) => null),
            new QuestWorkEngines { OpenShop = (_, _) => Task.FromResult(noShop) }, static _ => { }, static id => $"物品{id}",
            () => refusal(seconds), (time, _) => { seconds += time.TotalSeconds; return Task.CompletedTask; });
        return (await work.BuyAsync(1, 5106, 2, null, CancellationToken.None), seconds);
    }

    [Fact]
    public async Task APurchaseEndsWhenTheGoodsAreThere()
    {
        var (why, seconds) = await BuyAsync(static at => at < 3 ? 1 : 3, static _ => null);
        Assert.Null(why);
        Assert.Equal(3, seconds);
    }

    [Fact]
    public async Task APurchaseTheWindowsRefuseEndsWithTheirReason()
    {
        var (why, seconds) = await BuyAsync(static _ => 0, static _ => "金币不够");
        Assert.Equal("金币不够", why);
        Assert.InRange(seconds, 3, 6);
    }

    [Fact]
    public async Task ARefusalThatPassesIsNotAReason()
    {
        // The npc's menu is refused until its entries are read, for one moment.
        var (why, _) = await BuyAsync(static at => at < 20 ? 0 : 2, static at => at is > 1 and < 3 or > 8 and < 10 ? "选项还没有读到" : null);
        Assert.Null(why);
    }

    [Fact]
    public async Task APurchaseThatDoesNotComeEnds()
    {
        Assert.Contains("物品5106", (await BuyAsync(static _ => 0, static _ => null)).Why);
        Assert.Equal("没能交谈", (await BuyAsync(static _ => 0, static _ => null, "没能交谈")).Why);
    }

    // ---------------- log ----------------

    [Fact]
    public void LogLinesAreWrittenInOrderAndOlderOnesKeptOnce()
    {
        var directory = Directory.CreateTempSubdirectory("ruri-log").FullName;
        try
        {
            var path = Path.Combine(directory, "ruri.log");
            using (var log = new LogFileWriter(path, 200))
            {
                for (var i = 0; i < 30; i++)
                    log.Write($"行 {i:00} 的内容");
            }

            var lines = File.ReadAllLines(path + ".old").Concat(File.Exists(path) ? File.ReadAllLines(path) : []).ToArray();
            Assert.Equal("行 29 的内容", lines[^1]);
            Assert.Equal(lines.Order(StringComparer.Ordinal), lines);
            Assert.InRange(new FileInfo(path + ".old").Length, 200, 260);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AFileThatCannotBeWrittenIsReportedOnceAndNeverThrows()
    {
        var directory = Directory.CreateTempSubdirectory("ruri-log").FullName;
        try
        {
            var reports = 0;
            using (var log = new LogFileWriter(directory, 200, _ => reports++))
            {
                log.Write("a");
                log.Write("b");
            }

            Assert.Equal(1, reports);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AReaderOfTheOldFileDoesNotLoseLines()
    {
        var directory = Directory.CreateTempSubdirectory("ruri-log").FullName;
        try
        {
            var path = Path.Combine(directory, "ruri.log");
            File.WriteAllText(path + ".old", "old");
            using (new FileStream(path + ".old", FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var log = new LogFileWriter(path, 50))
            {
                for (var i = 0; i < 20; i++)
                    log.Write($"line {i:00}");
            }

            Assert.Equal(20, File.ReadAllLines(path).Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
