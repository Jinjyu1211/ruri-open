using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Ruri.Quests;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestPathLibraryTests
{
    private static readonly Lazy<QuestPathLibrary> Shared = new(QuestPathLibrary.Load);

    private static QuestPathLibrary Library => Shared.Value;

    // ---- whole library ----

    [Fact]
    public void EveryEntryLoadsExceptTwoNpcMacros()
    {
        // Two "Macro" entries are keyed by an npc id and have no quest sequences.
        Assert.Equal(["1000656", "1032643"], Library.UnloadableQuests.Keys.Order(StringComparer.Ordinal));
        Assert.All(Library.UnloadableQuests.Values, reason => Assert.Contains("不是有效的任务编号", reason));
        Assert.Empty(Library.UnloadableGatheringPoints);
        Assert.Equal(4385, Library.Quests.Count + Library.UnloadableQuests.Count);
        Assert.Equal(593, Library.GatheringPoints.Count);
    }

    [Fact]
    public void CountsMatchTheSource()
    {
        Assert.Equal(20429, Library.Quests.Sum(quest => quest.Sequences.Count));
        Assert.Equal(243, Library.Quests.Sum(quest => quest.Sequences.Count(sequence => !sequence.HasSteps)));
        Assert.Equal(30011, Library.AllSteps().Count());
        Assert.Equal(12, Library.Quests.Count(quest => quest.Disabled));
        Assert.Equal(171, Library.Quests.Count(quest => quest.Interruptible == false));
        Assert.Equal(2, Library.Quests.Count(quest => quest.Id.Kind == QuestElementKind.AlliedSociety));
        Assert.Equal(12, Library.Quests.Count(quest => quest.Id.Kind == QuestElementKind.CustomDelivery));
        Assert.Equal(2, Library.Quests.Count(quest => quest.Id.Kind == QuestElementKind.UnlockLink));
        Assert.Equal(2189, Library.GatheringPoints.Sum(point => point.Groups.Sum(group => group.Nodes.Count)));
        Assert.Equal(
            4122,
            Library.GatheringPoints.SelectMany(point => point.Groups).SelectMany(group => group.Nodes).Sum(node => node.Locations.Count));
    }

    [Fact]
    public void EveryEnumMemberOccurs()
    {
        var steps = Library.AllSteps().Select(entry => entry.Step).ToArray();
        var choices = steps.SelectMany(step => step.DialogueChoices).ToArray();
        var conditions = steps.Select(step => step.SkipConditions).OfType<QuestSkipConditions>()
            .SelectMany(all => new[] { all.StepIf, all.AetheryteShortcutIf, all.AethernetShortcutIf })
            .OfType<QuestSkipCondition>().ToArray();
        AssertAll(steps.Select(step => (QuestStepType?)step.Type));
        AssertAll(steps.Select(step => step.EnemySpawnType));
        AssertAll(steps.Select(step => step.JumpDestination?.Type));
        AssertAll(steps.Select(step => step.ItemQuality));
        AssertAll(steps.Select(step => step.CombatItemUse?.Condition));
        AssertAll(choices.Select(choice => (QuestDialogueChoiceType?)choice.Type));
        AssertAll(choices.Select(choice => choice.SpecialCondition));
        // Documented, but not used by this data set.
        Assert.Equal(
            [QuestExtraCondition.NotNewGamePlus, QuestExtraCondition.RisingStonesSolar],
            Enum.GetValues<QuestExtraCondition>().Except(conditions.Select(condition => condition.ExtraCondition).OfType<QuestExtraCondition>()));
        AssertAll(conditions.Select(condition => condition.Flying));
        AssertAll(steps.SelectMany(step => step.CompletionFlags ?? []).Select(flag => flag?.Mode));
    }

    private static void AssertAll<T>(IEnumerable<T?> values) where T : struct, Enum =>
        Assert.Equal(Enum.GetValues<T>(), values.OfType<T>().Distinct().Order());

    [Fact]
    public void Quest4601IsReadExactly()
    {
        Assert.True(QuestElementId.TryParse("4601", out var id));
        Assert.Equal(70137u, id.QuestRowId);
        var quest = Library.Get(id)!;
        Assert.Equal("The Café at the End of the Universe", quest.NameEn);
        Assert.Equal("6.x - Endwalker/Allied Societies/Omicrons/Story", quest.Group);
        Assert.False(quest.Disabled);
        Assert.Null(quest.Interruptible);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 255], quest.Sequences.Select(sequence => sequence.Sequence));

        var accept = Assert.Single(quest.StepsOf(0));
        Assert.Equal(QuestStepType.AcceptQuest, accept.Type);
        Assert.Equal(1042192u, accept.Target);
        Assert.Equal(new Vector3(200.48828f, 567.50006f, 242.78625f), accept.Position);
        Assert.Equal(960u, accept.Territory);
        Assert.Equal("Ultima Thule - Base Omicron", accept.AetheryteShortcut);
        Assert.True(accept.Fly);

        var door = quest.StepsOf(2)[0];
        Assert.True(door.DisableNavmesh);
        var choice = Assert.Single(door.DialogueChoices);
        Assert.Equal(QuestDialogueChoiceType.YesNo, choice.Type);
        Assert.Equal(new QuestTextRef("TEXT_BANOMI001_04601_Q5_000_000", null), choice.Prompt);
        Assert.True(choice.Answer.IsEmpty);
        Assert.True(choice.Yes);

        var steps = Library.StepsOf(id, 4);
        Assert.Equal(
            [QuestStepType.Gather, QuestStepType.Gather, QuestStepType.Interact, QuestStepType.Interact, QuestStepType.Interact],
            steps.Select(step => step.Type));
        AssertGather(steps[0], "Miner", 38276);
        AssertGather(steps[1], "Botanist", 38300);
        Assert.Equal(960u, steps[3].TargetTerritory);
        Assert.Equal(1073u, quest.StepsOf(6)[0].Territory);
        Assert.Equal(QuestStepType.CompleteQuest, quest.StepsOf(255)[1].Type);
        Assert.Empty(quest.StepsOf(7));
        Assert.Contains(new QuestStepRef(id, 4, 1), Library.StepsGathering(38300));
        Assert.Same(steps[1], Library.Get(new QuestStepRef(id, 4, 1)));
    }

    private static void AssertGather(QuestStep step, string job, uint item)
    {
        Assert.Equal([job], step.RequiredQuestAcceptedJob);
        Assert.Equal(960u, step.Territory);
        Assert.Null(step.Position);
        var wanted = Assert.Single(step.ItemsToGather);
        Assert.Equal((item, 3), (wanted.ItemId, wanted.ItemCount));
    }

    [Fact]
    public void NestedShapesKeepTheirValues()
    {
        var exact = Step("3408", 1, 0).CompletionFlags!;
        Assert.Equal([null, new QuestVariableFlag(0, null, QuestFlagMode.Exact), null, null, null, null], exact);

        var duty = Step("4394", 1, 2);
        Assert.Empty(duty.SinglePlayerDutyOptions!.Notes); // author prose is not shipped
        Assert.Equal(new QuestTextRef(null, 254), duty.DialogueChoices[1].Prompt);
        Assert.Equal("ContentTalk", duty.DialogueChoices[1].ExcelSheet);
        Assert.Equal(QuestDialogueSpecialCondition.NoDutyActions, duty.DialogueChoices[1].SpecialCondition);

        // "prompt": null together with an answer row.
        var ferry = Assert.Single(Step("676", 255, 0).DialogueChoices);
        Assert.True(ferry.Prompt.IsEmpty);
        Assert.Equal(131092u, ferry.Answer.RowId);

        var purchase = Step("3728", 2, 0);
        Assert.Equal(new QuestPurchaseMenu("GilShop", 262151), purchase.PurchaseMenu);
        Assert.Equal(new QuestAethernetShortcut("[Firmament] The New Nest", "[Firmament] The Mendicant's Court"), purchase.AethernetShortcut);

        var jump = Step("1719", 0, 0);
        Assert.Equal(0.75f, jump.JumpDestination!.DelaySeconds);
        Assert.Equal(QuestLockState.Unlocked, jump.SkipConditions!.StepIf!.Flying);
        Assert.Equal(3f, jump.SkipConditions.StepIf.NearPosition!.MaximumDistance);

        var combat = Step("453", 2, 1);
        var enemy = Assert.Single(combat.ComplexCombatData);
        Assert.Equal((324u, 3), (enemy.Target, enemy.MinimumKillCount!.Value));
        Assert.Equal(new QuestVariableFlag(3, null), enemy.CompletionFlags![1]);

        var emptyList = Step("2993", 1, 1).RequiredQuestVariables!;
        Assert.Null(emptyList[0]);
        Assert.Empty(emptyList[4]!);
        Assert.Equal([new QuestVariableValue(null, 1)], emptyList[3]!);
    }

    [Fact]
    public void GatheringPointsCanBeLookedUp()
    {
        Assert.True(Library.TryGetGatheringPoint(297, out var point));
        Assert.Equal(398u, point.Steps[0].Territory);
        Assert.Null(point.Steps[0].Position);
        Assert.Equal(point.Groups[0].Nodes[0].Locations[0].Position, point.TravelSteps[0].Position);
        Assert.True(point.TravelSteps[0].Fly);
        Assert.NotEmpty(point.Groups.SelectMany(group => group.Nodes).SelectMany(node => node.Locations));
        Assert.False(Library.TryGetGatheringPoint(999999, out _));
        Assert.All(
            Library.AllSteps().Where(entry => entry.Step.GatheringPoint is not null),
            entry => Assert.True(Library.TryGetGatheringPoint(entry.Step.GatheringPoint!.Value, out _)));
        Assert.Single(Library.GatheringPointsWithQuestItem(2001415));
    }

    [Fact]
    public void NamesAreCollectedForTheResolver()
    {
        var names = Library.CollectNames();
        Assert.Contains("Ultima Thule - Base Omicron", names.Aetherytes);
        Assert.Contains("[Ul'dah] Weavers' Guild", names.AethernetShards);
        Assert.Contains("DoH", names.ClassJobs);
        Assert.Contains("soothe", names.Emotes);
        Assert.Contains("Heavy Shot", names.Actions);
        Assert.Equal(["Hidden", "Transfiguration", "Transparent"], names.Statuses);
    }

    [Fact]
    public async Task LoaderNeverBlocksAndReportsFailure()
    {
        using var gate = new System.Threading.ManualResetEventSlim();
        var loader = new QuestPathLibraryLoader(() =>
        {
            gate.Wait(TimeSpan.FromSeconds(30));
            throw new InvalidDataException("坏数据");
        });
        Assert.Null(loader.Error);
        Assert.Null(loader.Current);
        gate.Set();
        await Assert.ThrowsAsync<InvalidDataException>(loader.GetAsync);
        Assert.Null(loader.Current);
        Assert.Contains("坏数据", loader.Error);

        var working = new QuestPathLibraryLoader(() => Library);
        Assert.Same(Library, await working.GetAsync());
        Assert.Same(Library, working.Current);
        Assert.Null(working.Error);
    }

    // ---- fault isolation ----

    [Theory]
    [InlineData("""{"sequence":0,"steps":[{"type":"Interact","territory":1,"newField":1}]}""", "questSequence[0].steps[0]：未知字段 newField")]
    [InlineData("""{"sequence":0,"steps":[{"type":"Teleport","territory":1}]}""", "questSequence[0].steps[0].type：未知取值 Teleport")]
    [InlineData("""{"sequence":0,"steps":[{"type":"0","territory":1}]}""", "未知取值 0")]
    [InlineData("""{"sequence":0,"steps":[{"type":"Interact"}]}""", "缺少字段 territory")]
    [InlineData("""{"sequence":0,"steps":[{"type":"Interact","territory":1,"position":[1,2]}]}""", "坐标应有 3 个数")]
    [InlineData("""{"sequence":0,"steps":[{"type":"Interact","territory":1,"completionQuestVariablesFlags":[null]}]}""", "应有 6 项")]
    [InlineData("""{"sequence":0,"steps":[{"type":"Interact","territory":1,"completionQuestVariablesFlags":[null,null,null,null,null,{"high":16}]}]}""", "16 超出范围")]
    [InlineData("""{"sequence":0,"steps":[{"type":"Interact","territory":1,"skipConditions":{"stepIf":{"weather":1}}}]}""", "stepIf：未知字段 weather")]
    [InlineData("""{"sequence":0,"steps":[{"type":"Interact","territory":1,"fly":"yes"}]}""", "应为布尔值")]
    [InlineData("""{"sequence":300}""", "300 超出范围")]
    public void BadQuestOnlyDisablesItself(string sequence, string reason)
    {
        var json = $$$$$$$$"""
            {"quests":{
              "1":{"nameEn":"bad","group":"g","questSequence":[{{{{{{{{sequence}}}}}}}}]},
              "2":{"nameEn":"good","group":"g","questSequence":[{"sequence":0}]}
            }}
            """;
        var library = LoadJson(json);
        Assert.Contains(reason, library.UnloadableQuests["1"]);
        Assert.Equal(QuestElementId.Quest(2), Assert.Single(library.Quests).Id);
        Assert.Contains(reason, library.CheckAvailability(QuestElementId.Quest(1), _ => true).Reason);
    }

    private static QuestPathLibrary LoadJson(string quests) => QuestPathLibrary.Load(
        new MemoryStream(Encoding.UTF8.GetBytes(quests)),
        new MemoryStream("""{"gatheringPoints":{}}"""u8.ToArray()));

    // ---- ids and availability ----

    [Theory]
    [InlineData("4601", QuestElementKind.Quest, 4601)]
    [InlineData("A7", QuestElementKind.AlliedSociety, 7)]
    [InlineData("S12", QuestElementKind.CustomDelivery, 12)]
    [InlineData("U506", QuestElementKind.UnlockLink, 506)]
    public void ElementIdsRoundTrip(string key, QuestElementKind kind, int value)
    {
        Assert.True(QuestElementId.TryParse(key, out var id));
        Assert.Equal(new QuestElementId(kind, (ushort)value), id);
        Assert.Equal(key, id.ToString());
        Assert.NotNull(Library.Get(id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("A")]
    [InlineData("X1")]
    [InlineData("-5")]
    [InlineData("65536")]
    public void BadElementIdsAreRejected(string? key) => Assert.False(QuestElementId.TryParse(key, out _));

    [Fact]
    public void QuestRowsMapToShortIds()
    {
        Assert.Equal(QuestElementId.Quest(4601), QuestElementId.FromQuestRow(70137));
        Assert.Equal(QuestElementId.Quest(4601), QuestElementId.FromQuestRow(4601));
        Assert.Null(QuestElementId.FromQuestRow(0));
        Assert.Null(QuestElementId.FromQuestRow(65536));
        Assert.Null(QuestElementId.FromQuestRow(131072));
    }

    [Fact]
    public void AvailabilityGivesReasons()
    {
        var asked = new List<uint>();
        Assert.True(Library.CheckAvailability(QuestElementId.Quest(4601), row =>
        {
            asked.Add(row);
            return true;
        }).Available);
        Assert.Equal([70137u], asked);
        Assert.Equal("当前客户端没有这个任务", Library.CheckAvailability(QuestElementId.Quest(4601), _ => false).Reason);
        Assert.Equal("路径数据标记为停用", Library.CheckAvailability(QuestElementId.Quest(4245), _ => true).Reason);
        Assert.Equal("没有这个任务的路径数据", Library.CheckAvailability(QuestElementId.Quest(65000), _ => true).Reason);
        Assert.False(Library.CheckAvailability(new QuestElementId(QuestElementKind.CustomDelivery, 1), _ => true).Available);
    }

    // ---- variables ----

    [Theory]
    [InlineData("64", 64, true)]
    [InlineData("64", 192, true)]
    [InlineData("64", 128, false)]
    [InlineData("64", 4, false)]
    [InlineData("{\"high\":3}", 0x30, true)]
    [InlineData("{\"high\":3}", 0x7F, true)]
    [InlineData("{\"high\":3}", 0x20, false)]
    [InlineData("{\"high\":3}", 0x03, false)]
    [InlineData("{\"low\":8}", 0x08, true)]
    [InlineData("{\"low\":8}", 0x80, false)]
    [InlineData("{\"high\":1,\"low\":2}", 0x12, true)]
    [InlineData("{\"high\":1,\"low\":2}", 0x10, false)]
    [InlineData("{\"high\":0}", 0x00, false)]
    [InlineData("{\"high\":0,\"mode\":\"Exact\"}", 0x0F, true)]
    [InlineData("{\"high\":0,\"mode\":\"Exact\"}", 0x1F, false)]
    [InlineData("{\"high\":3,\"mode\":\"Exact\"}", 0x70, false)]
    public void CompletionFlagMatching(string flag, int variable, bool matches)
    {
        var step = ParseStep($$$$$$$$"""{"type":"Interact","territory":1,"completionQuestVariablesFlags":[null,null,null,null,null,{{{{{{{{flag}}}}}}}}]}""");
        Assert.Equal(matches, QuestStepRules.IsCompletedByFlags(step, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, (byte)variable]));
    }

    [Fact]
    public void CompletionNeedsAllEntriesAndAtLeastOne()
    {
        var pattern = new QuestVariableFlag?[] { QuestVariableFlag.FromByte(1), null, null, null, null, QuestVariableFlag.FromByte(128) };
        Assert.True(QuestVariableFlags.Matches([1, 0, 0, 0, 0, 128], pattern));
        Assert.False(QuestVariableFlags.Matches([1, 0, 0, 0, 0, 64], pattern));
        Assert.False(QuestVariableFlags.Matches([1, 0, 0], pattern));
        Assert.False(QuestVariableFlags.Matches([255, 255, 255, 255, 255, 255], new QuestVariableFlag?[6]));
        Assert.False(QuestVariableFlags.Matches([255, 255, 255, 255, 255, 255], null));
        Assert.False(QuestVariableFlags.IsValid(new QuestVariableFlag?[6]));
        Assert.True(QuestVariableFlags.IsValid(pattern));
        // Quest 1278 has a pattern of six nulls.
        Assert.False(QuestStepRules.IsCompletedByFlags(Step("1278", 2, 3), [255, 255, 255, 255, 255, 255]));
    }

    [Theory]
    [InlineData("[{\"low\":1},{\"low\":5}]", 0x05, true)]
    [InlineData("[{\"low\":1},{\"low\":5}]", 0xF1, true)]
    [InlineData("[{\"low\":1},{\"low\":5}]", 0x07, false)]
    [InlineData("[{\"high\":2}]", 0x2F, true)]
    [InlineData("[{\"high\":2}]", 0x30, false)]
    [InlineData("[16,32]", 0x20, true)]
    [InlineData("[16,32]", 0x21, false)]
    [InlineData("[0]", 0x00, true)]
    [InlineData("[0]", 0x01, false)]
    [InlineData("[]", 0x55, true)]
    [InlineData("null", 0x55, true)]
    public void RequiredVariableMatching(string accepted, int variable, bool matches)
    {
        var step = ParseStep($$$$$$$$"""{"type":"Interact","territory":1,"requiredQuestVariables":[null,null,null,null,{{{{{{{{accepted}}}}}}}},null]}""");
        Assert.Equal(matches, QuestStepRules.MeetsRequiredVariables(step, [9, 9, 9, 9, (byte)variable, 9]));
    }

    [Fact]
    public void RequiredVariablesAreAlternativesAcrossVariables()
    {
        var step = ParseStep("""{"type":"Interact","territory":1,"requiredQuestVariables":[[1],null,[{"low":2}],[],null,null]}""");
        Assert.True(QuestStepRules.MeetsRequiredVariables(step, [1, 0, 0, 0, 0, 0]));
        Assert.True(QuestStepRules.MeetsRequiredVariables(step, [0, 0, 0xF2, 0, 0, 0]));
        Assert.False(QuestStepRules.MeetsRequiredVariables(step, [0, 0, 1, 0, 0, 0]));
        // 2993 tells its steps apart by two variables, the other one being empty.
        Assert.True(QuestStepRules.MeetsRequiredVariables(Step("2993", 1, 1), [0, 0, 0, 1, 0, 0]));
        Assert.False(QuestStepRules.MeetsRequiredVariables(Step("2993", 1, 2), [0, 0, 0, 1, 0, 0]));
    }

    [Fact]
    public void CombatTargetsDropOutByTheirOwnFlagsOrReward()
    {
        var step = Step("453", 2, 1);
        Assert.Single(QuestStepRules.RemainingCombatTargets(step, [0, 0x20, 0, 0, 0, 0]));
        Assert.Empty(QuestStepRules.RemainingCombatTargets(step, [0, 0x30, 0, 0, 0, 0]));

        var reward = ParseStep("""{"type":"Combat","territory":1,"complexCombatData":[{"target":7,"rewardItemId":100,"rewardItemCount":2}]}""");
        byte[] none = [0, 0, 0, 0, 0, 0];
        Assert.Single(QuestStepRules.RemainingCombatTargets(reward, none));
        Assert.Single(QuestStepRules.RemainingCombatTargets(reward, none, new Dictionary<uint, QuestItemStock> { [100] = new(1) }));
        Assert.Empty(QuestStepRules.RemainingCombatTargets(reward, none, new Dictionary<uint, QuestItemStock> { [100] = new(2) }));
    }

    // ---- skip conditions ----

    [Theory]
    [InlineData("\"inTerritory\":[128,129]", true)]
    [InlineData("\"inTerritory\":[130]", false)]
    [InlineData("\"notInTerritory\":[130]", true)]
    [InlineData("\"notInTerritory\":[129]", false)]
    [InlineData("\"nearPosition\":{\"position\":[0,0,0],\"territory\":129,\"maximumDistance\":10}", true)]
    [InlineData("\"nearPosition\":{\"position\":[0,0,0],\"territory\":129,\"maximumDistance\":2}", false)]
    [InlineData("\"nearPosition\":{\"position\":[0,0,0],\"territory\":130,\"maximumDistance\":10}", false)]
    [InlineData("\"notNearPosition\":{\"position\":[0,0,0],\"territory\":129,\"maximumDistance\":2}", true)]
    [InlineData("\"notNearPosition\":{\"position\":[0,0,0],\"territory\":129,\"maximumDistance\":5}", true)]
    [InlineData("\"notNearPosition\":{\"position\":[0,0,0],\"territory\":129,\"maximumDistance\":10}", false)]
    [InlineData("\"notNearPosition\":{\"position\":[0,0,0],\"territory\":130,\"maximumDistance\":2}", false)]
    [InlineData("\"item\":{\"notInInventory\":false}", false)]
    [InlineData("\"item\":{\"notInInventory\":true}", false)]
    [InlineData("\"flying\":\"Unlocked\"", true)]
    [InlineData("\"flying\":\"Locked\"", false)]
    [InlineData("\"chocobo\":\"Unlocked\"", false)]
    [InlineData("\"chocobo\":\"Locked\"", true)]
    [InlineData("\"diving\":true", false)]
    [InlineData("\"diving\":false", true)]
    [InlineData("\"notTargetable\":true", true)]
    [InlineData("\"notNamePlateIconId\":[71226]", true)]
    [InlineData("\"notNamePlateIconId\":[60091]", false)]
    [InlineData("\"aetheryteUnlocked\":\"Gridania\"", true)]
    [InlineData("\"aetheryteUnlocked\":\"Mor Dhona\"", false)]
    [InlineData("\"aetheryteLocked\":\"Mor Dhona\"", true)]
    [InlineData("\"aetheryteLocked\":\"Gridania\"", false)]
    [InlineData("\"questsAccepted\":[10]", true)]
    [InlineData("\"questsAccepted\":[10,11]", false)]
    [InlineData("\"questsCompleted\":[20]", true)]
    [InlineData("\"questsCompleted\":[10]", false)]
    [InlineData("\"dutiesUnlocked\":[5]", true)]
    [InlineData("\"dutiesUnlocked\":[6]", false)]
    [InlineData("\"dutiesCompleted\":[6]", true)]
    [InlineData("\"dutiesCompleted\":[5]", false)]
    [InlineData("\"completionQuestVariablesFlags\":[null,null,null,null,null,64]", true)]
    [InlineData("\"completionQuestVariablesFlags\":[null,null,null,null,null,128]", false)]
    [InlineData("\"extraCondition\":\"NewGamePlus\"", true)]
    [InlineData("\"extraCondition\":\"DockStorehouse\"", false)]
    [InlineData("\"extraCondition\":\"NotRoguesGuild\"", true)]
    [InlineData("\"extraCondition\":\"RoguesGuild\"", false)]
    // Reasons are alternatives.
    [InlineData("\"inTerritory\":[130],\"questsCompleted\":[20]", true)]
    [InlineData("\"inTerritory\":[130],\"questsCompleted\":[10]", false)]
    public void StepSkipConditions(string condition, bool skips)
    {
        var result = Evaluate("stepIf", condition, KnownWorld);
        Assert.Equal(skips, result.Skip);
        Assert.Empty(result.Unknown);
        // Nothing is skipped on state that is not known.
        var blind = Evaluate("stepIf", condition, new QuestWorld());
        Assert.False(blind.Skip);
        Assert.NotEmpty(blind.Unknown);
        // "never" wins.
        Assert.False(Evaluate("stepIf", $"\"never\":true,{condition}", KnownWorld).Skip);
    }

    [Theory]
    [InlineData("\"inTerritory\":[129]", true)]
    [InlineData("\"questsCompleted\":[20]", true)]
    [InlineData("\"questsAccepted\":[11]", false)]
    [InlineData("\"aetheryteLocked\":\"Mor Dhona\"", true)]
    [InlineData("\"aetheryteUnlocked\":\"Gridania\"", true)]
    [InlineData("\"requiredQuestVariablesNotMet\":true", true)]
    [InlineData("\"extraCondition\":\"NewGamePlus\"", true)]
    [InlineData("\"nearPosition\":{\"position\":[0,0,0],\"territory\":129,\"maximumDistance\":5}", true)]
    // Teleports look at any owned amount (1 of 2 here) and quality.
    [InlineData("\"item\":{\"notInInventory\":false}", true)]
    [InlineData("\"item\":{\"notInInventory\":true}", false)]
    [InlineData("\"inSameTerritory\":true", false)]
    [InlineData("\"never\":true,\"inTerritory\":[129]", false)]
    public void AetheryteSkipConditions(string condition, bool skips)
    {
        Assert.Equal(skips, Evaluate("aetheryteShortcutIf", condition, KnownWorld).Skip);
        Assert.False(Evaluate("aetheryteShortcutIf", condition, new QuestWorld()).Skip);
    }

    [Theory]
    [InlineData("\"inTerritory\":[129]", true)]
    [InlineData("\"aetheryteUnlocked\":\"Gridania\"", true)]
    [InlineData("\"inSameTerritory\":true", true)]
    [InlineData("\"inSameTerritory\":false", false)]
    [InlineData("\"never\":true,\"inSameTerritory\":true", false)]
    public void AethernetSkipConditions(string condition, bool skips)
    {
        Assert.Equal(skips, Evaluate("aethernetShortcutIf", condition, KnownWorld).Skip);
        Assert.False(Evaluate("aethernetShortcutIf", condition, KnownWorld with { Territory = 999, UnlockedAetherytes = null }).Skip);
        Assert.False(Evaluate("aethernetShortcutIf", condition, new QuestWorld()).Skip);
    }

    [Fact]
    public void UnresolvedConditionsDoNotSkip()
    {
        Assert.Equal([QuestSkipReason.AetheryteUnlocked], Evaluate("stepIf", "\"aetheryteUnlocked\":\"Nowhere\"", KnownWorld).Unknown);
        Assert.Equal([QuestSkipReason.AetheryteLocked], Evaluate("stepIf", "\"aetheryteLocked\":\"Nowhere\"", KnownWorld).Unknown);
        Assert.Same(QuestSkipResult.None, QuestSkipEvaluator.Step(ParseStep("""{"type":"Interact","territory":1}"""), KnownWorld, Names));
    }

    [Fact]
    public void MissingObjectsCountAsNotTargetableOnlyNearTheirPlace()
    {
        var near = KnownWorld with { Objects = new Dictionary<uint, QuestObjectState>() };
        Assert.True(Evaluate("stepIf", "\"notTargetable\":true", near).Skip);
        Assert.False(Evaluate("stepIf", "\"notTargetable\":true", near with { Position = new Vector3(200, 0, 0) }).Skip);
        Assert.False(Evaluate("stepIf", "\"notNamePlateIconId\":[1]", near).Skip);
        Assert.False(Evaluate("stepIf", "\"notTargetable\":true", near with { Objects = new Dictionary<uint, QuestObjectState> { [500] = new(true, 0) } }).Skip);
    }

    [Theory]
    [InlineData(QuestExtraCondition.WakingSandsMainArea, 212, 23, 0, 0, true)]
    [InlineData(QuestExtraCondition.WakingSandsMainArea, 212, 24, 0, 0, false)]
    [InlineData(QuestExtraCondition.WakingSandsSolar, 212, 24, 0, 0, true)]
    [InlineData(QuestExtraCondition.WakingSandsSolar, 213, 24, 0, 0, false)]
    [InlineData(QuestExtraCondition.RisingStonesSolar, 351, 0, 0, -28, true)]
    [InlineData(QuestExtraCondition.RisingStonesSolar, 351, 0, 0, -27, false)]
    [InlineData(QuestExtraCondition.RoguesGuild, 129, 0, -115, 0, true)]
    [InlineData(QuestExtraCondition.NotRoguesGuild, 129, 0, -115, 0, false)]
    [InlineData(QuestExtraCondition.DockStorehouse, 137, 0, -20, 0, true)]
    [InlineData(QuestExtraCondition.CostaDelSol, 137, 166, 0, 56, true)]
    [InlineData(QuestExtraCondition.CostaDelSol, 137, 165, 0, 56, false)]
    public void ExtraConditionAreas(QuestExtraCondition condition, int territory, float x, float y, float z, bool holds)
    {
        var world = new QuestWorld { Territory = (uint)territory, Position = new Vector3(x, y, z) };
        Assert.Equal(holds ? QuestConditionState.Met : QuestConditionState.NotMet, QuestExtraConditions.Evaluate(condition, world));
        Assert.Equal(QuestConditionState.Unknown, QuestExtraConditions.Evaluate(condition, new QuestWorld()));
    }

    [Theory]
    [InlineData(3, 0, false, true)]
    [InlineData(2, 0, false, false)]
    [InlineData(0, 0, true, true)]
    [InlineData(1, 0, true, false)]
    public void ItemConditionsUseTheStepsCount(int total, int highQuality, bool notOwned, bool skips)
    {
        var step = ParseStep($$$$$$$$"""{"type":"PurchaseItem","territory":1,"itemId":100,"itemCount":3,"skipConditions":{"stepIf":{"item":{"notInInventory":{{{{{{{{(notOwned ? "true" : "false")}}}}}}}}}}}}""");
        var world = new QuestWorld { Items = new Dictionary<uint, QuestItemStock> { [100] = new(total, highQuality) } };
        Assert.Equal(skips, QuestSkipEvaluator.Step(step, world, Names).Skip);
    }

    [Fact]
    public void ItemConditionsRespectQualityAndNeedAnItemAndCount()
    {
        var hq = ParseStep("""{"type":"Craft","territory":1,"itemId":100,"itemCount":1,"itemQuality":"HQ","skipConditions":{"stepIf":{"item":{"notInInventory":false}}}}""");
        Assert.False(QuestSkipEvaluator.Step(hq, World(new QuestItemStock(5)), Names).Skip);
        Assert.True(QuestSkipEvaluator.Step(hq, World(new QuestItemStock(5, 1)), Names).Skip);

        var noCount = ParseStep("""{"type":"EquipItem","territory":1,"itemId":100,"skipConditions":{"stepIf":{"item":{"notInInventory":false}}}}""");
        Assert.False(QuestSkipEvaluator.Step(noCount, World(new QuestItemStock(5)), Names).Skip);

        var noItem = ParseStep("""{"type":"Gather","territory":1,"itemsToGather":[{"itemId":100,"itemCount":10}],"skipConditions":{"stepIf":{"item":{"notInInventory":false}}}}""");
        Assert.False(QuestSkipEvaluator.Step(noItem, World(new QuestItemStock(10)), Names).Skip);

        static QuestWorld World(QuestItemStock stock) =>
            new() { Items = new Dictionary<uint, QuestItemStock> { [100] = stock } };
    }

    // ---- step verdicts ----

    [Fact]
    public void AcceptedJobChoosesTheGatherStepOf4601()
    {
        var steps = Library.StepsOf(QuestElementId.Quest(4601), 4);
        var miner = new QuestWorld { AcceptedClassJob = 16 };
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(steps[0], miner, Names));
        Assert.Equal(QuestStepVerdict.AcceptedJobDoesNotApply, QuestStepRules.Evaluate(steps[1], miner, Names));
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(steps[2], miner, Names));
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(steps[1], new QuestWorld(), Names));
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(steps[1], new QuestWorld { AcceptedClassJob = 0 }, Names));
    }

    [Fact]
    public void CurrentJobHasToBeOneOfTheNamedOnes()
    {
        var step = ParseStep("""{"type":"Interact","territory":1,"requiredCurrentJob":["Miner","Botanist"]}""");
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(step, new QuestWorld { CurrentClassJob = 17 }, Names));
        Assert.Equal(QuestStepVerdict.CurrentJobDoesNotApply, QuestStepRules.Evaluate(step, new QuestWorld { CurrentClassJob = 8 }, Names));
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(step, new QuestWorld(), Names));
        var unresolved = ParseStep("""{"type":"Interact","territory":1,"requiredCurrentJob":["Miner","Nobody"]}""");
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(unresolved, new QuestWorld { CurrentClassJob = 8 }, Names));
    }

    [Theory]
    [InlineData("\"type\":\"AttuneAetheryte\",\"aetheryte\":\"Gridania\"", true)]
    [InlineData("\"type\":\"AttuneAetheryte\",\"aetheryte\":\"Mor Dhona\"", false)]
    [InlineData("\"type\":\"AttuneAethernetShard\",\"aethernetShard\":\"[Gridania] Archers' Guild\"", true)]
    [InlineData("\"type\":\"AttuneAetherCurrent\",\"aetherCurrentId\":2818053", true)]
    [InlineData("\"type\":\"AttuneAetherCurrent\",\"aetherCurrentId\":2818054", false)]
    [InlineData("\"type\":\"UnlockTaxiStand\",\"taxiStandId\":1179651", true)]
    [InlineData("\"type\":\"RegisterFreeOrFavoredAetheryte\",\"aetheryte\":\"Gridania\"", true)]
    [InlineData("\"type\":\"AcceptQuest\",\"pickUpQuestId\":10", true)]
    [InlineData("\"type\":\"AcceptQuest\",\"pickUpQuestId\":20", true)]
    [InlineData("\"type\":\"AcceptQuest\",\"pickUpQuestId\":30", false)]
    public void StepsThatUnlockSomethingAreSkippedWhenItIsUnlocked(string fields, bool skips)
    {
        var step = ParseStep("{" + fields + ",\"territory\":1}");
        Assert.Equal(skips ? QuestStepVerdict.AlreadyUnlocked : QuestStepVerdict.Run, QuestStepRules.Evaluate(step, KnownWorld, Names));
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(step, new QuestWorld(), Names));
    }

    [Fact]
    public void SettingsSkipAetherCurrentsAndPrimals()
    {
        var current = ParseStep("""{"type":"AttuneAetherCurrent","territory":1,"aetherCurrentId":1}""");
        Assert.Equal(QuestStepVerdict.Settings, QuestStepRules.Evaluate(current, new QuestWorld(), Names, new QuestSkipOptions { SkipAetherCurrents = true }));
        var pickUp = ParseStep("{\"type\":\"AcceptQuest\",\"territory\":397,\"pickUpQuestId\":1744}");
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(pickUp, new QuestWorld(), Names));
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(pickUp, new QuestWorld { FlyingTerritories = new HashSet<uint> { 398 } }, Names));
        Assert.Equal(QuestStepVerdict.AlreadyUnlocked, QuestStepRules.Evaluate(pickUp, new QuestWorld { FlyingTerritories = new HashSet<uint> { 397 } }, Names));
        Assert.Equal(QuestStepVerdict.Settings, QuestStepRules.Evaluate(pickUp, new QuestWorld(), Names, new QuestSkipOptions { SkipAetherCurrents = true }));
        // A main quest that gives a current is never left out.
        var main = ParseStep("{\"type\":\"AcceptQuest\",\"territory\":397,\"pickUpQuestId\":1608}");
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(
            main, new QuestWorld { FlyingTerritories = new HashSet<uint> { 397 } }, Names, new QuestSkipOptions { SkipAetherCurrents = true }));
        var primal = ParseStep("""{"type":"AcceptQuest","territory":1,"pickUpQuestId":1157}""");
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(primal, new QuestWorld(), Names));
        Assert.Equal(QuestStepVerdict.Settings, QuestStepRules.Evaluate(primal, new QuestWorld(), Names, new QuestSkipOptions { SkipHardModePrimals = true }));
    }

    [Fact]
    public void VerdictsFollowTheStepsFields()
    {
        Assert.Equal(QuestStepVerdict.Disabled, QuestStepRules.Evaluate(Step("4653", 255, 0), KnownWorld, Names));

        // 4610: the step is for high nibble 1 or 3 of variable 2, done at bit 64 of variable 5.
        var step = Step("4610", 1, 0);
        Assert.Equal(QuestStepVerdict.Run, Verdict(step, 0, 0, 0x10, 0, 0, 0));
        Assert.Equal(QuestStepVerdict.VariablesDoNotApply, Verdict(step, 0, 0, 0x20, 0, 0, 0));
        Assert.Equal(QuestStepVerdict.AlreadyCompleted, Verdict(step, 0, 0, 0x30, 0, 0, 64));
        Assert.Equal(QuestStepVerdict.Run, QuestStepRules.Evaluate(step, new QuestWorld(), Names));

        // 4317: "never" keeps the step even with its flags set.
        Assert.Equal(QuestStepVerdict.Run, Verdict(Step("4317", 2, 2), 0, 0, 0, 0, 0, 32));

        var skipped = ParseStep("""{"type":"Interact","territory":1,"skipConditions":{"stepIf":{"inTerritory":[129]}}}""");
        Assert.Equal(QuestStepVerdict.SkipCondition, QuestStepRules.Evaluate(skipped, KnownWorld, Names));
    }

    private static QuestStepVerdict Verdict(QuestStep step, params byte[] variables) =>
        QuestStepRules.Evaluate(step, new QuestWorld { QuestVariables = variables }, Names);

    private static QuestSkipResult Evaluate(string slot, string condition, QuestWorld world)
    {
        var step = ParseStep($$$$$$$$"""
            {"type":"Interact","territory":129,"target":500,"position":[0,0,0],
             "aethernetShortcut":["[Gridania] Aetheryte Plaza","[Gridania] Archers' Guild"],"itemId":100,"itemCount":2,
             "requiredQuestVariables":[[7],null,null,null,null,null],
             "skipConditions":{"{{{{{{{{slot}}}}}}}}":{ {{{{{{{{condition}}}}}}}} }}}
            """);
        return slot switch
        {
            "stepIf" => QuestSkipEvaluator.Step(step, world, Names),
            "aetheryteShortcutIf" => QuestSkipEvaluator.AetheryteShortcut(step, world, Names),
            _ => QuestSkipEvaluator.AethernetShortcut(step, world, Names),
        };
    }

    private static QuestStep Step(string key, int sequence, int index)
    {
        Assert.True(QuestElementId.TryParse(key, out var id));
        return Library.StepsOf(id, sequence)[index];
    }

    private static QuestStep ParseStep(string step)
    {
        using var _ = JsonDocument.Parse(step);
        var library = LoadJson($$$$$$$$"""{"quests":{"1":{"nameEn":"n","group":"g","questSequence":[{"sequence":0,"steps":[{{{{{{{{step}}}}}}}}]}]}}}""");
        Assert.Empty(library.UnloadableQuests);
        return library.StepsOf(QuestElementId.Quest(1), 0).Single();
    }

    private static readonly IQuestNameResolver Names = new FakeNames();

    private static readonly QuestWorld KnownWorld = new()
    {
        Territory = 129,
        Position = new Vector3(3, 0, 4),
        QuestVariables = [0, 0, 0, 0, 0, 64],
        Items = new Dictionary<uint, QuestItemStock> { [100] = new(1) },
        FlyingTerritories = new HashSet<uint> { 129 },
        UnlockedAetherytes = new HashSet<uint> { 2 },
        AcceptedQuests = new HashSet<uint> { 10 },
        CompletedQuests = new HashSet<uint> { 20 },
        UnlockedDuties = new HashSet<uint> { 5 },
        CompletedDuties = new HashSet<uint> { 6 },
        ChocoboUnlocked = false,
        IsDiving = false,
        AcceptedClassJob = 16,
        CurrentClassJob = 16,
        IsNewGamePlus = true,
        UnlockedAetherCurrents = new HashSet<uint> { 2818053 },
        UnlockedTaxiStands = new HashSet<uint> { 1179651 },
        CanRegisterAetheryte = false,
        Objects = new Dictionary<uint, QuestObjectState> { [500] = new(false, 60091) },
    };

    private sealed class FakeNames : IQuestNameResolver
    {
        public uint? Aetheryte(string name) => name switch
        {
            "Gridania" => 2,
            "Mor Dhona" => 24,
            _ => null,
        };

        public uint? AethernetShard(string name) => name == "[Gridania] Archers' Guild" ? 2 : null;

        public uint? AethernetTerritory(string name) => name == "[Gridania] Archers' Guild" ? 129 : null;

        public IReadOnlyList<uint> ClassJobs(string name) => name switch
        {
            "Miner" => [16],
            "Botanist" => [17],
            _ => [],
        };

        public uint? Emote(string name) => null;

        public uint? Action(string name) => null;

        public uint? Status(string name) => null;
    }
}
