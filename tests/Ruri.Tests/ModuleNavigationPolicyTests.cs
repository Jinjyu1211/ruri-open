using System;
using System.Linq;
using Ruri.Core.Integrations;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Xunit;

namespace Ruri.Tests;

public sealed class ModuleNavigationPolicyTests
{
    [Fact]
    public void EverySettingsSectionHasALabelAndDescription()
    {
        foreach (var section in SettingsSections.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(SettingsSections.Label(section)));
            Assert.NotEqual(section.ToString(), SettingsSections.Label(section));
            Assert.False(string.IsNullOrWhiteSpace(SettingsSections.Description(section)));
        }

        Assert.Equal(SettingsSections.All.Length, SettingsSections.All.Select(SettingsSections.Label).Distinct().Count());
    }

    [Theory]
    [InlineData(OperationMode.Orders, SettingsSection.General)]
    [InlineData(OperationMode.PerpetualOrders, SettingsSection.General)]
    [InlineData(OperationMode.Developer, SettingsSection.General)]
    [InlineData(OperationMode.Assist, SettingsSection.Crafting)]
    [InlineData(OperationMode.Leveling, SettingsSection.Leveling)]
    public void ModesRouteToTheSectionHoldingTheirOptions(OperationMode mode, SettingsSection expected)
        => Assert.Equal(expected, SettingsSections.ForMode(mode));

    [Theory]
    [InlineData(-5, SettingsSection.General)]
    [InlineData(2, SettingsSection.Gathering)]
    [InlineData(99, SettingsSection.Interface)]
    public void SectionIndexIsClamped(int index, SettingsSection expected)
        => Assert.Equal(expected, SettingsSections.FromIndex(index));

    [Fact]
    public void OrdersModeHasNoNoticeAndEveryOtherModeHasOne()
    {
        Assert.Null(ModeNoticePolicy.Describe(OperationMode.Orders, true, 0, null));
        foreach (var mode in Enum.GetValues<OperationMode>().Where(m => m != OperationMode.Orders))
        {
            var notice = ModeNoticePolicy.Describe(mode, true, 0, null);
            Assert.NotNull(notice);
            Assert.False(string.IsNullOrWhiteSpace(notice.Value.Text));
            Assert.Equal(SettingsSections.ForMode(mode), notice.Value.Section);
        }
    }

    [Fact]
    public void LevelingNoticeNamesJobAndTargetAndWarnsWhenItCannotRun()
    {
        var ready = ModeNoticePolicy.Describe(OperationMode.Leveling, true, 90, "战士")!.Value;
        Assert.Equal(LuminTone.Info, ready.Tone);
        Assert.Contains("战士", ready.Text);
        Assert.Contains("90", ready.Text);

        var anyJob = ModeNoticePolicy.Describe(OperationMode.Leveling, true, 0, null)!.Value;
        Assert.Contains("当前职业", anyJob.Text);
        Assert.Contains("不限等级", anyJob.Text);

        var missing = ModeNoticePolicy.Describe(OperationMode.Leveling, false, 90, "战士")!.Value;
        Assert.Equal(LuminTone.Warn, missing.Tone);
        Assert.Contains("Questionable", missing.Text);
    }

    [Fact]
    public void MissingOptionalPluginIsNeutralAndMissingRequiredIsBad()
    {
        var optional = new IntegrationEntry(IntegrationStatus.Unavailable("AutoRetainer", "未安装"), "雇员", false);
        var required = new IntegrationEntry(IntegrationStatus.Unavailable("vnavmesh", "未安装"), "寻路", true);
        var busy = new IntegrationEntry(IntegrationStatus.Available("Omni Toolbox", true), "购买", false);
        var ready = new IntegrationEntry(IntegrationStatus.Available("Lifestream", false, "2.5"), "返回", false);

        Assert.Equal(LuminTone.Neutral, IntegrationOverviewPolicy.Tone(optional));
        Assert.Equal(LuminTone.Bad, IntegrationOverviewPolicy.Tone(required));
        Assert.Equal(LuminTone.Warn, IntegrationOverviewPolicy.Tone(busy));
        Assert.Equal(LuminTone.Good, IntegrationOverviewPolicy.Tone(ready));
        Assert.Equal("不可用", IntegrationOverviewPolicy.StateLabel(required.Status));
        Assert.Equal("忙碌", IntegrationOverviewPolicy.StateLabel(busy.Status));
        Assert.Equal("可用", IntegrationOverviewPolicy.StateLabel(ready.Status));

        IntegrationEntry[] all = [optional, required, busy, ready];
        Assert.Equal((2, 4), IntegrationOverviewPolicy.Count(all));
        Assert.Equal(["vnavmesh"], IntegrationOverviewPolicy.MissingRequired(all));
    }

    [Fact]
    public void TooltipCarriesNeedVersionUseAndDetail()
    {
        var entry = new IntegrationEntry(IntegrationStatus.Available("Lifestream", false, "2.5.1", "IPC 已连接"), "返回住宅", false);
        var tooltip = IntegrationOverviewPolicy.Tooltip(entry);
        Assert.Contains("可选", tooltip);
        Assert.Contains("2.5.1", tooltip);
        Assert.Contains("返回住宅", tooltip);
        Assert.Contains("IPC 已连接", tooltip);
    }

    [Fact]
    public void QuestAndCombatStatusesMapToIntegrationRows()
    {
        var questIdle = IntegrationOverviewPolicy.FromQuest(new QuestAutomationStatus(true, false, null));
        Assert.True(questIdle.IsAvailable);
        Assert.False(questIdle.IsBusy);
        Assert.Equal("Questionable", questIdle.IntegrationName);

        var questRunning = IntegrationOverviewPolicy.FromQuest(new QuestAutomationStatus(true, true, "1234"));
        Assert.True(questRunning.IsBusy);
        Assert.Contains("1234", questRunning.Detail);

        var questMissing = IntegrationOverviewPolicy.FromQuest(QuestAutomationStatus.Unavailable("IPC 不可用"));
        Assert.False(questMissing.IsAvailable);
        Assert.Equal("IPC 不可用", questMissing.Detail);

        var combat = IntegrationOverviewPolicy.FromCombat(new CombatAutomationStatus(true, true, "Prome-DRK"));
        Assert.Equal("PromeRotation", combat.IntegrationName);
        Assert.True(combat.IsBusy);
        Assert.Contains("Prome-DRK", combat.Detail);
        Assert.False(IntegrationOverviewPolicy.FromCombat(CombatAutomationStatus.Unavailable("x")).IsAvailable);
    }

    [Fact]
    public void CosmicSummaryReflectsLoadLiveRunningAndDependencies()
    {
        Assert.Equal(LuminTone.Bad, CosmicPagePolicy.Describe(null).Tone);

        CosmicDependency[] ok = [new("vnavmesh", "寻路", true, true), new("Stylist", "换装", false, false)];
        var idleSafe = CosmicPagePolicy.Describe(new CosmicUiStatus(false, false, "空闲", null, ok));
        Assert.Equal("空闲", idleSafe.Chip);
        Assert.Contains("Live", idleSafe.Warning);

        var idleLive = CosmicPagePolicy.Describe(new CosmicUiStatus(false, true, "空闲", "完成全部任务", ok));
        Assert.Null(idleLive.Warning);
        Assert.Contains("完成全部任务", idleLive.Headline);

        var running = CosmicPagePolicy.Describe(new CosmicUiStatus(true, true, "制作中", null, ok));
        Assert.Equal("运行中", running.Chip);
        Assert.Equal("制作中", running.Headline);

        var demo = CosmicPagePolicy.Describe(new CosmicUiStatus(true, false, "制作中", null, ok));
        Assert.Equal("演示中", demo.Chip);

        CosmicDependency[] missing = [new("vnavmesh", "寻路", true, false)];
        var blocked = CosmicPagePolicy.Describe(new CosmicUiStatus(false, true, "空闲", null, missing));
        Assert.Contains("vnavmesh", blocked.Warning);
    }
}
