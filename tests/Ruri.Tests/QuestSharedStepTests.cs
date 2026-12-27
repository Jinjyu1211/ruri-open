using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Travel;
using Ruri.Quests;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestSharedStepTests
{
    private const uint Home = 100;
    private const uint Field = 200;

    private static readonly QuestElementId Quest = QuestElementId.Quest(4601);

    private static QuestStep Step(QuestStepType type = QuestStepType.Interact, uint territory = Home) => new() { Type = type, Territory = territory };

    private static QuestStep WithStepIf(QuestStep step, QuestSkipCondition condition) =>
        step with { SkipConditions = new QuestSkipConditions { StepIf = condition } };

    private static void Is(QuestStepOutcome outcome, QuestStepResult result) =>
        Assert.True(outcome == result.Outcome, $"{result.Outcome}: {result.Detail}");

    // Skip check ---------------------------------------------------------------------------------

    [Fact]
    public async Task SkipCheck_DisabledAndOrdinarySteps()
    {
        var game = new Fake();
        Is(QuestStepOutcome.Skipped, await game.RunAsync(new QuestSkipCheckHandler(), Step() with { Disabled = true }));
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestSkipCheckHandler(), Step()));
    }

    [Fact]
    public async Task SkipCheck_UnlockStepsNeedNoOtherCondition()
    {
        var game = new Fake();
        game.AetheryteNames["Base"] = 10;
        game.ShardNames["[City] Guild"] = (11, Home);
        var aetheryte = Step(QuestStepType.AttuneAetheryte) with { Aetheryte = "Base" };
        var shard = Step(QuestStepType.AttuneAethernetShard) with { AethernetShard = "[City] Guild" };
        var current = Step(QuestStepType.AttuneAetherCurrent) with { AetherCurrentId = 77 };
        foreach (var step in new[] { aetheryte, shard, current })
            Is(QuestStepOutcome.Done, await game.RunAsync(new QuestSkipCheckHandler(), step));

        game.Attuned.UnionWith([10u, 11u]);
        game.Currents.Add(77);
        foreach (var step in new[] { aetheryte, shard, current })
            Is(QuestStepOutcome.Skipped, await game.RunAsync(new QuestSkipCheckHandler(), step));
        Is(QuestStepOutcome.Done, await game.RunAsync(
            new QuestSkipCheckHandler(), WithStepIf(aetheryte, new QuestSkipCondition { Never = true })));
    }

    [Fact]
    public async Task SkipCheck_UsesConditionsAndSettings()
    {
        var game = new Fake();
        var inTerritory = WithStepIf(Step(), new QuestSkipCondition { InTerritory = [Home] });
        Is(QuestStepOutcome.Skipped, await game.RunAsync(new QuestSkipCheckHandler(), inTerritory));

        // "Never fly" makes every territory count as locked.
        game.Flying.Add(Home);
        var locked = WithStepIf(Step(), new QuestSkipCondition { Flying = QuestLockState.Locked });
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestSkipCheckHandler(), locked));
        game.Options = game.Options with { NeverFly = true };
        Is(QuestStepOutcome.Skipped, await game.RunAsync(new QuestSkipCheckHandler(), locked));

        game.Options = game.Options with { SkipAetherCurrents = true };
        Is(QuestStepOutcome.Skipped, await game.RunAsync(
            new QuestSkipCheckHandler(), Step(QuestStepType.AttuneAetherCurrent) with { AetherCurrentId = 1 }));
    }

    [Fact]
    public async Task CleanUpStepsAreLeftOut() =>
        Is(QuestStepOutcome.Skipped, await new Fake().RunAsync(new QuestCleanUpHandler(), Step(QuestStepType.CleanUpOtherQuests)));

    // Jobs ---------------------------------------------------------------------------------------

    [Fact]
    public async Task SwitchClass_WaitsUntilTheClassChanged()
    {
        var game = new Fake { Job = 19 };
        var asked = 0;
        game.OnSwitchJob = job =>
        {
            // The first call is accepted and lost, the second takes a second to show.
            if (++asked == 2)
                game.After(TimeSpan.FromSeconds(1), () => game.Job = job);
            return true;
        };
        game.JobNames["Miner"] = [16];
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestSwitchClassHandler(), Step(QuestStepType.SwitchClass) with { TargetClass = "Miner" }));
        Assert.Equal(16u, game.Job);
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task SwitchClass_PlaceholdersAndUnknownNames()
    {
        var game = new Fake { Job = 19 };
        var step = Step(QuestStepType.SwitchClass);
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(new QuestSwitchClassHandler(), step with { TargetClass = "ConfiguredCombatJob" }));
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestSwitchClassHandler(), step with { TargetClass = "QuestStartJob" }));
        Is(QuestStepOutcome.Failed, await game.RunAsync(new QuestSwitchClassHandler(), step with { TargetClass = "Beastmaster" }));
        game.Options = game.Options with { CombatJob = 21 };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestSwitchClassHandler(), step with { TargetClass = "ConfiguredCombatJob" }));
        Assert.Equal(21u, game.Job);
        game.AcceptedJob = 16;
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestSwitchClassHandler(), step with { TargetClass = "QuestStartJob" }));
        Assert.Equal(16u, game.Job);
        game.OnSwitchJob = static _ => false;
        var failed = await game.RunAsync(new QuestSwitchClassHandler(), step with { TargetClass = "ConfiguredCombatJob" });
        Is(QuestStepOutcome.Failed, failed);
        Assert.Contains("战士", failed.Detail);
    }

    [Fact]
    public async Task ClassChange_AFightIsEndedFirst()
    {
        var game = new Fake { Job = 19, State = QuestPlayerState.InCombat };
        game.JobNames["Miner"] = [16];
        var started = game.Clock;
        var guarded = new QuestFightOffHandler(new QuestSwitchClassHandler(), (_, _) =>
        {
            game.State = QuestPlayerState.None;
            return Task.FromResult(QuestStepResult.Done);
        });
        var step = Step(QuestStepType.SwitchClass) with { TargetClass = "Miner" };
        Is(QuestStepOutcome.Retry, await game.RunAsync(guarded, step));
        Assert.True(game.Clock - started < TimeSpan.FromSeconds(15));
        Is(QuestStepOutcome.Done, await game.RunAsync(guarded, step));
        Assert.Equal(16u, game.Job);
    }

    [Fact]
    public async Task SwitchClass_BaseClassTakesTheCrystalOff()
    {
        var game = new Fake { Job = 16 };
        game.Stock[4542] = new QuestItemStock(1);
        game.OnRemoveCrystal = () => game.Job = 1;
        game.JobNames["Gladiator"] = [1];
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestSwitchClassHandler(), Step(QuestStepType.SwitchClass) with { TargetClass = "Gladiator" }));
        Assert.Equal(1u, game.Job);
        Assert.Contains("job 19", game.Log);
        Assert.Contains("crystal", game.Log);
    }

    [Theory]
    [InlineData(new uint[] { 19, 21, 24 }, 24u, null)]
    [InlineData(new uint[] { 19, 21, 24 }, 16u, 21u)]
    [InlineData(new uint[] { 19, 24 }, 16u, 19u)]
    [InlineData(new uint[] { 8, 9, 10 }, 19u, 9u)]
    [InlineData(new uint[] { 16, 17 }, 19u, 17u)]
    [InlineData(new uint[] { 8, 17 }, 19u, 17u)]
    [InlineData(new uint[0], 19u, null)]
    public void AcceptJob_TheSettingOnlyCountsWhenTheQuestTakesIt(uint[] allowed, uint current, uint? expected) =>
        Assert.Equal(expected, QuestJobs.ChooseForAccept(
            allowed, current, new QuestEngineOptions { CombatJob = 21, CraftingJob = 9, GatheringJob = 17 }));

    [Fact]
    public async Task AcceptJob_ChangesOnlyWhenTheQuestDemandsIt()
    {
        var game = new Fake { Job = 19 };
        var step = Step(QuestStepType.AcceptQuest);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAcceptJobHandler(), step));
        Assert.Empty(game.Log);
        game.AcceptJobs = [16, 17];
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAcceptJobHandler(), step));
        Assert.Equal(16u, game.Job);
        game.AcceptJobs = [];
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(new QuestAcceptJobHandler(), step));
    }

    [Fact]
    public async Task Gearset_SavesOutOfCombat()
    {
        var game = new Fake { State = QuestPlayerState.InCombat };
        game.After(TimeSpan.FromSeconds(3), () => game.State = QuestPlayerState.None);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestGearsetHandler(), Step(QuestStepType.CreateGearset)));
        Assert.Equal(["gearset new"], game.Log);
        game.State = QuestPlayerState.InCombat;
        Is(QuestStepOutcome.Retry, await game.RunAsync(new QuestGearsetHandler(), Step(QuestStepType.UpdateGearset)));
    }

    [Fact]
    public async Task Rewards_AreTriedOnce_AndOnlyWhenAllowed()
    {
        var game = new Fake();
        game.Stock[500] = new QuestItemStock(1);
        game.Rewards = [new(500, 1, TimeSpan.FromSeconds(1), false), new(501, 1, TimeSpan.Zero, true)];
        var handler = new QuestRewardHandler();
        var step = Step(QuestStepType.AcceptQuest);
        Assert.False(handler.Handles(game.Context(step)));
        game.Options = game.Options with { UseRewardItems = true };
        Is(QuestStepOutcome.Done, await game.RunAsync(handler, step));
        var uses = game.Log.Count(static entry => entry == "use 500");
        Assert.InRange(uses, 2, 10);
        Assert.DoesNotContain("use 501", game.Log);
        Is(QuestStepOutcome.Done, await game.RunAsync(handler, step));
        Assert.Equal(uses, game.Log.Count(static entry => entry == "use 500"));
    }

    // Teleport -----------------------------------------------------------------------------------

    private static Fake FieldGame()
    {
        var game = new Fake { Territory = Home };
        game.AetheryteNames["Field Base"] = 20;
        game.AddAetheryte(20, Field, new Vector3(0, 0, 0));
        game.Attuned.Add(20);
        return game;
    }

    private static QuestStep FieldStep(Vector3? position = null) =>
        Step(territory: Field) with { AetheryteShortcut = "Field Base", Position = position ?? new Vector3(50, 0, 0), Target = 7 };

    [Fact]
    public async Task Aetheryte_TeleportsAndWaitsForArrival()
    {
        var game = FieldGame();
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));
        Assert.Equal(Field, game.Territory);
        Assert.Equal(["teleport 20"], game.Log);
    }

    [Theory]
    [InlineData(100f, 0)]
    [InlineData(139f, 0)]
    [InlineData(600f, 1)]
    public async Task Aetheryte_InTheSameTerritoryOnlyWhenItSavesTime(float away, int teleports)
    {
        var game = FieldGame();
        game.Territory = Field;
        // The step is 50 from the aetheryte, so walking pays below 140.
        game.Position = new Vector3(50 + away, 0, 0);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));
        Assert.Equal(teleports, game.Log.Count);
        if (teleports > 0)
            Assert.Equal(Vector3.Zero, game.Position);
    }

    [Theory]
    [InlineData(200f, 0)]
    [InlineData(600f, 1)]
    public async Task Aetheryte_AFlightIsQuickerForLonger(float away, int teleports)
    {
        var game = FieldGame();
        game.Territory = Field;
        game.Flying.Add(Field);
        game.Position = new Vector3(50 + away, 0, 0);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep() with { Fly = true }));
        Assert.Equal(teleports, game.Log.Count);
    }

    [Fact]
    public async Task Aetheryte_OfAnotherTerritoryDoesNotLeadBack()
    {
        // The step lies beyond the aetheryte's territory, and the player is there already.
        var game = FieldGame();
        game.Territory = 300;
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep() with { Territory = 300 }));
        Assert.Empty(game.Log);
    }

    [Fact]
    public async Task Aetheryte_SkipConditionsAndStates()
    {
        var game = FieldGame();
        var step = FieldStep() with
        {
            SkipConditions = new QuestSkipConditions { AetheryteShortcutIf = new QuestSkipCondition { InTerritory = [Home] } },
        };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), step));
        Assert.Empty(game.Log);

        game.Statuses.Add(404);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));
        Assert.Empty(game.Log);

        game.Statuses.Clear();
        Is(QuestStepOutcome.Done, await game.RunAsync(
            new QuestAetheryteShortcutHandler(),
            step with { SkipConditions = new QuestSkipConditions { AetheryteShortcutIf = new QuestSkipCondition { InTerritory = [Home], Never = true } } }));
        Assert.Equal(["teleport 20"], game.Log);
    }

    [Fact]
    public async Task Aetheryte_WaitsForTheCooldown_ThenGivesUp()
    {
        var game = FieldGame();
        var refusals = 3;
        game.OnTeleport = _ => refusals-- <= 0;
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));

        game = FieldGame();
        game.OnTeleport = static _ => false;
        var failed = await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep());
        Is(QuestStepOutcome.Failed, failed);
        Assert.Contains("不让传送", failed.Detail);
    }

    [Fact]
    public async Task Aetheryte_LostCastsAreRepeatedALimitedNumberOfTimes()
    {
        var game = FieldGame();
        game.TeleportsWork = false;
        Is(QuestStepOutcome.Failed, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));
        Assert.Equal(3, game.Log.Count);
    }

    [Fact]
    public async Task Aetheryte_CombatCutsItOff()
    {
        var game = FieldGame();
        game.TeleportsWork = false;
        game.After(TimeSpan.FromSeconds(2), () => game.State = QuestPlayerState.InCombat);
        Is(QuestStepOutcome.Retry, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));
        Is(QuestStepOutcome.Retry, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));
        Assert.Single(game.Log);
    }

    [Fact]
    public async Task Aetheryte_UnattunedIsWalkedOrReplaced()
    {
        var game = FieldGame();
        game.Attuned.Clear();
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));
        Assert.Empty(game.Log);

        // In another territory the next attuned aetheryte is taken; without one the player has to go.
        var stuck = await game.RunAsync(new QuestMoveHandler(), FieldStep());
        Is(QuestStepOutcome.NeedsPlayer, stuck);
        Assert.Contains("没有已交感", stuck.Detail);
        game.AddAetheryte(21, Field, new Vector3(400, 0, 0));
        game.AddAetheryte(22, Field, new Vector3(51, 0, 0), shard: true);
        game.Attuned.UnionWith([21u, 22u]);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), FieldStep()));
        Assert.Equal(["teleport 21", "move <50, 0, 0> 3 walk"], game.Log);

        // In the territory itself it walks.
        game.Log.Clear();
        game.Attuned.Clear();
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), FieldStep()));
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), FieldStep()));
        Assert.Equal(["move <50, 0, 0> 3 walk"], game.Log);
    }

    [Fact]
    public async Task Aetheryte_NoAutomaticTeleportWhenTheMountMatters()
    {
        var game = FieldGame();
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(new QuestMoveHandler(), FieldStep() with { Mount = false }));
        game.ActionNames["Roar"] = 6293;
        game.State = QuestPlayerState.Mounted;
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(new QuestMoveHandler(), FieldStep() with { Action = "Roar" }));
        Assert.Empty(game.Log);
    }

    [Fact]
    public async Task Aetheryte_SolutionNineIsLeftOnFoot()
    {
        var game = new Fake { Territory = Home };
        game.AetheryteNames["Solution Nine"] = QuestTeleport.SolutionNine;
        game.AddAetheryte(QuestTeleport.SolutionNine, 1186, Vector3.Zero);
        game.Attuned.Add(QuestTeleport.SolutionNine);
        game.TeleportTarget = new Vector3(2, 0, 9);
        Is(QuestStepOutcome.Done, await game.RunAsync(
            new QuestAetheryteShortcutHandler(), Step(territory: 1186) with { AetheryteShortcut = "Solution Nine", Position = new Vector3(90, 0, 0) }));
        Assert.Equal(["teleport 217", "direct <0, 8.8, 15.5>"], game.Log);
    }

    [Fact]
    public async Task Aetheryte_RisingStonesAreEnteredAndTheSolarTold()
    {
        var game = new Fake { Territory = Home };
        game.AddAetheryte(QuestTeleport.MorDhona, 156, new Vector3(0, 0, -600));
        game.Attuned.Add(QuestTeleport.MorDhona);
        game.Objects.AddRange([Fake.Object(2002881), Fake.Object(2002878)]);
        game.OnInteract = target =>
        {
            if (target.BaseId == 2002881)
            {
                game.Territory = QuestTeleport.RisingStones;
                game.Position = new Vector3(0, 0, 10);
            }
            else
            {
                game.Position = new Vector3(0, 0, -40);
            }

            return true;
        };
        var step = Step(territory: QuestTeleport.RisingStones) with { Position = new Vector3(1, 0, -50) };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAetheryteShortcutHandler(), step));
        Assert.Equal(new Vector3(0, 0, -40), game.Position);
        Assert.Equal(
            ["teleport 24", "move <21.13, 22.32, -631.28> 0.25 walk", "interact 2002881", "move <-0.02, -1.02, -26.78> 0.25 walk", "interact 2002878"],
            game.Log);
    }

    [Fact]
    public async Task Aetheryte_WakingSandsWaitForTheTerritory()
    {
        var game = new Fake { Territory = 140 };
        game.Objects.Add(Fake.Object(2001711));
        Is(QuestStepOutcome.Retry, await game.RunAsync(
            new QuestAetheryteShortcutHandler(), Step(territory: 212) with { Position = new Vector3(0, 0, 0) }));
        Assert.DoesNotContain(game.Log, static entry => entry.StartsWith("teleport", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Aetheryte_UpperCityLevelsUseTheAethernet()
    {
        var game = new Fake { Territory = Home };
        game.AddAetheryte(9, 130, Vector3.Zero);
        game.AddAetheryte(50, 131, new Vector3(0, 0, 100), shard: true);
        game.Attuned.UnionWith([9u, 50u]);
        Is(QuestStepOutcome.Done, await game.RunAsync(
            new QuestAetheryteShortcutHandler(), Step(territory: 131) with { Position = new Vector3(10, 0, 100) }));
        Assert.Equal(["teleport 9", "aethernet 9 50"], game.Log);
        Assert.Equal(131u, game.Territory);
    }

    // Aethernet ----------------------------------------------------------------------------------

    private static Fake CityGame()
    {
        var game = new Fake { Territory = Home };
        game.AddAetheryte(30, Home, Vector3.Zero);
        game.AddAetheryte(31, Home, new Vector3(200, 0, 0), shard: true);
        game.ShardNames["[City] Plaza"] = (30, Home);
        game.ShardNames["[City] Guild"] = (31, Home);
        game.Attuned.UnionWith([30u, 31u]);
        return game;
    }

    private static QuestStep CityStep() =>
        Step() with { Position = new Vector3(210, 0, 0), AethernetShortcut = new QuestAethernetShortcut("[City] Plaza", "[City] Guild") };

    [Theory]
    [InlineData(20f, 1)]
    [InlineData(150f, 0)]
    public async Task Aethernet_OnlyWhenTheStartIsNearer(float x, int trips)
    {
        var game = CityGame();
        game.Position = new Vector3(x, 0, 0);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAethernetHandler(), CityStep()));
        Assert.Equal(trips, game.Log.Count(static entry => entry == "aethernet 30 31"));
        Assert.Equal(trips, game.Log.Count(static entry => entry == "move <0, 0, 0> 10.9 walk"));
    }

    [Fact]
    public async Task Aethernet_WrongCityTeleportsFirst()
    {
        var game = CityGame();
        game.Territory = Field;
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAethernetHandler(), CityStep() with { Territory = 999 }));
        Assert.Equal(["teleport 30", "aethernet 30 31"], game.Log);
    }

    [Fact]
    public async Task Aethernet_SkipConditionsAreTheStepsOwn()
    {
        var game = CityGame();
        var step = CityStep() with
        {
            SkipConditions = new QuestSkipConditions { AethernetShortcutIf = new QuestSkipCondition { InSameTerritory = true } },
        };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAethernetHandler(), step));
        Assert.Empty(game.Log);
    }

    [Fact]
    public async Task Aethernet_UnattunedAndUnknownShards()
    {
        var game = CityGame();
        game.Attuned.Remove(31);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAethernetHandler(), CityStep()));
        game.ShardNames["[City] Guild"] = (31, Field);
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(new QuestAethernetHandler(), CityStep() with { Territory = Field }));
        game.ShardNames.Clear();
        Is(QuestStepOutcome.Failed, await game.RunAsync(new QuestAethernetHandler(), CityStep() with { Territory = Field }));
        Assert.Empty(game.Log);
    }

    [Fact]
    public async Task Aethernet_RefusalEndsWithAReason()
    {
        var game = CityGame();
        game.AethernetWorks = false;
        // In the same territory the rest is walked (a locked city gate, 2026-11-24).
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAethernetHandler(), CityStep()));
        Assert.Equal(2, game.Log.Count(static entry => entry == "aethernet 30 31"));

        game = CityGame();
        game.AethernetWorks = false;
        game.AddAetheryte(31, Field, new Vector3(200, 0, 0), shard: true);
        game.ShardNames["[City] Guild"] = (31, Field);
        var result = await game.RunAsync(new QuestAethernetHandler(), CityStep() with { Territory = Field });
        Is(QuestStepOutcome.Failed, result);
    }

    [Fact]
    public async Task Aethernet_IsLeftOutForAFewSteps()
    {
        var game = CityGame();
        game.Position = new Vector3(60, 0, 0);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestAethernetHandler(), CityStep() with { Position = new Vector3(90, 0, 0) }));
        Assert.Empty(game.Log);
    }

    // City ways ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(400f, true)]
    [InlineData(120f, false)]
    public async Task City_ShortcutsThatPayAreTakenWithoutData(float x, bool rides)
    {
        var game = CityGame();
        game.IsCity = true;
        game.Aetherytes[31] = (Home, new Vector3(x - 10, 0, 0), true);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(x, 0, 0) }));
        Assert.Equal(rides, game.Log.Contains("aethernet 30 31"));
        Assert.Equal(new Vector3(x, 0, 0), game.Position);
    }

    [Fact]
    public async Task City_StepsThatAskForTheWayItselfAreWalked()
    {
        var game = CityGame();
        game.IsCity = true;
        game.Aetherytes[31] = (Home, new Vector3(390, 0, 0), true);
        var step = Step() with { Position = new Vector3(400, 0, 0) };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), step with { Mount = true }));
        game.Position = Vector3.Zero;
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), step with { DisableNavmesh = true }));
        game.Position = Vector3.Zero;
        game.Statuses.Add(565);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), step));
        Assert.DoesNotContain(game.Log, static entry => entry.StartsWith("aethernet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task City_RealPathsDecide()
    {
        var game = CityGame();
        game.IsCity = true;
        game.Aetherytes[31] = (Home, new Vector3(390, 0, 0), true);
        // A straight road.
        game.PathLength = static (from, to) => Vector3.Distance(from, to) < 100 ? 10 : 90;
        Assert.False(await game.City().ShortenAsync(new Vector3(400, 0, 0), CancellationToken.None));
        // No way on foot.
        game.PathLength = static (from, to) => Vector3.Distance(from, to) < 30 ? 10 : float.PositiveInfinity;
        game.Aetherytes[31] = (Home, new Vector3(60, 0, 0), true);
        Assert.True(await game.City().ShortenAsync(new Vector3(70, 0, 0), CancellationToken.None));
    }

    [Fact]
    public async Task City_AFailedTripIsNotTriedAgain()
    {
        var game = CityGame();
        game.IsCity = true;
        game.AethernetWorks = false;
        game.Aetherytes[31] = (Home, new Vector3(390, 0, 0), true);
        var city = game.City();
        for (var i = 0; i < 2; i++)
            Assert.False(await city.ShortenAsync(new Vector3(400, 0, 0), CancellationToken.None));
        Assert.Single(game.Log, static entry => entry == "aethernet 30 31");
    }

    [Fact]
    public async Task City_IntoAnotherDistrict()
    {
        var game = CityGame();
        game.IsCity = true;
        game.Aetherytes[31] = (Field, new Vector3(200, 0, 0), true);
        var route = await game.City().PlanAsync(Field, new Vector3(210, 0, 0), CancellationToken.None);
        Assert.Equal((null, 30u, 31u), (route!.Teleport?.Id, route.From!.Id, route.To!.Id));
        Assert.True(await game.City().RideAsync(route, null, CancellationToken.None));
        Assert.Equal(Field, game.Territory);
        game.IsCity = false;
        Assert.Null(await game.City().PlanAsync(Field, null, CancellationToken.None));
    }

    [Fact]
    public async Task City_StepsGoFromDistrictToDistrictByAethernet()
    {
        var game = CityGame();
        game.IsCity = true;
        game.Territory = Field;
        game.Aetherytes[31] = (Field, new Vector3(5, 0, 0), true);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(10, 0, 0) }));
        Assert.Contains("aethernet 31 30", game.Log);
        Assert.DoesNotContain(game.Log, static entry => entry.StartsWith("teleport", StringComparison.Ordinal));
    }

    // Move ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(QuestStepType.WalkTo, null, 0.25f)]
    [InlineData(QuestStepType.AttuneAetheryte, null, 10f)]
    [InlineData(QuestStepType.RegisterFreeOrFavoredAetheryte, null, 10f)]
    [InlineData(QuestStepType.Interact, null, 3f)]
    [InlineData(QuestStepType.WalkTo, 7f, 7f)]
    public void StopDistances(QuestStepType type, float? given, float expected) =>
        Assert.Equal(expected, QuestMoveRules.StopDistance(Step(type) with { StopDistance = given }));

    [Theory]
    [InlineData(10f, 0f, QuestPlayerState.None, false)]
    [InlineData(10f, 8f, QuestPlayerState.None, true)]
    [InlineData(20f, 0f, QuestPlayerState.None, true)]
    [InlineData(10f, 0f, QuestPlayerState.InFlight, true)]
    public void ShortTripsAreNotFlown(float away, float up, QuestPlayerState state, bool expected)
    {
        var world = new QuestWorld { FlyingTerritories = new HashSet<uint> { Home } };
        var step = Step() with { Fly = true };
        Assert.Equal(expected, QuestMoveRules.Fly(step, new Vector3(away, up, 0), Vector3.Zero, state, world, false));
        Assert.False(QuestMoveRules.Fly(step, new Vector3(away, up, 0), Vector3.Zero, state, world, true));
        Assert.False(QuestMoveRules.Fly(step, new Vector3(away, up, 0), Vector3.Zero, state, new QuestWorld(), false));
        Assert.False(QuestMoveRules.Fly(step with { Fly = null }, new Vector3(away, up, 0), Vector3.Zero, state, world, false));
    }

    [Fact]
    public async Task Move_PositionsOfAetherytesAndFinishedJumps()
    {
        var game = CityGame();
        game.Position = new Vector3(100, 0, 0);
        game.AetheryteNames["City"] = 30;
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), Step(QuestStepType.AttuneAetheryte) with { Aetheryte = "City" }));
        Is(QuestStepOutcome.Done, await game.RunAsync(
            new QuestMoveHandler(), Step(QuestStepType.AttuneAethernetShard) with { AethernetShard = "[City] Guild" }));
        Assert.Equal(["move <0, 0, 0> 10 walk", "move <200, 0, 0> 3 walk"], game.Log);

        game.Log.Clear();
        var jump = Step(QuestStepType.Jump) with { Position = new Vector3(5, 0, 0), JumpDestination = new QuestJumpDestination { Position = game.Position } };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), jump));
        Assert.Empty(game.Log);
    }

    [Fact]
    public async Task Move_WithoutPositionTheObjectHasToBeThere()
    {
        var game = new Fake();
        var step = Step() with { Target = 7, StopDistance = 4 };
        Is(QuestStepOutcome.Failed, await game.RunAsync(new QuestMoveHandler(), step));
        game.After(TimeSpan.FromSeconds(1), () => game.Objects.Add(Fake.Object(7, new Vector3(3, 0, 0))));
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), step));
        Assert.Empty(game.Log);
        game.Objects[0] = Fake.Object(7, new Vector3(30, 0, 0));
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), step));
        Assert.Equal(["move <30, 0, 0> 4 walk"], game.Log);
    }

    [Fact]
    public async Task Move_FliesAndLands()
    {
        var game = new Fake();
        game.Flying.Add(Home);
        game.OnMove = () =>
        {
            game.State = QuestPlayerState.Mounted | QuestPlayerState.InFlight;
            return null;
        };
        game.OnLand = () => game.State = QuestPlayerState.Mounted;
        var step = Step() with { Position = new Vector3(90, 0, 0), Fly = true, Land = true };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), step));
        Assert.Equal(["move <90, 0, 0> 3 fly", "land"], game.Log);
    }

    [Fact]
    public async Task Move_FailuresAreTold()
    {
        var game = new Fake { OnMove = static () => "卡住了" };
        var step = Step() with { Position = new Vector3(90, 0, 0) };
        var failed = await game.RunAsync(new QuestMoveHandler(), step);
        Is(QuestStepOutcome.Failed, failed);
        Assert.Contains("卡住了", failed.Detail);
        game.OnMove = () =>
        {
            game.State = QuestPlayerState.InCombat;
            return "被打断";
        };
        Is(QuestStepOutcome.Retry, await game.RunAsync(new QuestMoveHandler(), step));
    }

    private static Fake StuckGame(params string?[] trips)
    {
        var game = new Fake { Position = new Vector3(500, 0, 0) };
        game.AddAetheryte(10, Home, Vector3.Zero);
        game.AddAetheryte(11, Home, new Vector3(1000, 0, 0));
        game.Attuned.UnionWith([10u, 11u]);
        var left = new Queue<string?>(trips);
        game.OnMove = () => left.Count > 0 ? left.Dequeue() : null;
        return game;
    }

    [Fact]
    public async Task Move_StuckTripStartsAgainFromTheNearestAetheryte()
    {
        var game = StuckGame("卡住了");
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0) }));
        Assert.Equal(["move <900, 0, 0> 3 walk", "teleport 11", "move <900, 0, 0> 3 walk"], game.Log);
    }

    [Fact]
    public async Task Move_StuckFlightEndsOnFoot()
    {
        var game = StuckGame("卡住了", "又卡住了");
        game.Flying.Add(Home);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0), Fly = true }));
        Assert.Equal(
            // The second flight did not get away from the aetheryte, so there is no use in another teleport.
            ["move <900, 0, 0> 3 fly", "teleport 11", "move <900, 0, 0> 3 fly", "move <900, 0, 0> 3 walk"], game.Log);
    }

    [Fact]
    public async Task Move_StuckFlightAwayFromTheAetheryteTeleportsAgain()
    {
        var game = StuckGame("卡住了", "又卡住了");
        game.Flying.Add(Home);
        var moves = 0;
        var inner = game.OnMove;
        game.OnMove = () =>
        {
            if (++moves == 2)
                game.Position = new Vector3(870, 0, 0);
            return inner();
        };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0), Fly = true }));
        Assert.Equal(2, game.Log.Count(static entry => entry == "teleport 11"));
    }

    [Theory]
    [InlineData(39f, QuestPlayerState.None, false)]
    [InlineData(40f, QuestPlayerState.None, true)]
    [InlineData(300f, QuestPlayerState.InDuty, false)]
    [InlineData(20f, QuestPlayerState.InFlight, true)]
    [InlineData(10f, QuestPlayerState.InFlight, false)]
    public void WhatTheDataLeavesOpenIsFlownWhenFar(float away, QuestPlayerState state, bool expected)
    {
        var world = new QuestWorld { FlyingTerritories = new HashSet<uint> { Home } };
        var to = new Vector3(away, 0, 0);
        Assert.Equal(expected, QuestMoveRules.Fly(Step(), to, Vector3.Zero, state, world, false));
        Assert.False(QuestMoveRules.Fly(Step() with { Fly = false }, to, Vector3.Zero, state, world, false));
        Assert.False(QuestMoveRules.Fly(Step() with { Mount = false }, to, Vector3.Zero, state, world, false));
        Assert.False(QuestMoveRules.Fly(Step() with { DisableNavmesh = true }, to, Vector3.Zero, state, world, false));
        Assert.False(QuestMoveRules.Fly(Step(), to, Vector3.Zero, state, new QuestWorld(), false));
    }

    [Fact]
    public async Task Move_WhatTheDataLeavesOpenIsFlownAndWalkedWhenThatFails()
    {
        var game = StuckGame("走不到");
        game.Flying.Add(Home);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0) }));
        Assert.Equal(["move <900, 0, 0> 3 fly", "move <900, 0, 0> 3 walk"], game.Log);

        // Not where the data or the settings forbid it, nor while something is carried.
        var cases = new (Action<Fake> Change, QuestStep Step)[]
        {
            (static _ => { }, Step() with { Fly = false }),
            (static _ => { }, Step() with { Mount = false }),
            (static _ => { }, Step() with { DisableNavmesh = true }),
            (static game => game.Options = game.Options with { NeverFly = true }, Step()),
            (static game => game.Statuses.Add(404), Step()),
        };
        foreach (var (change, step) in cases)
        {
            game = StuckGame("走不到");
            game.Flying.Add(Home);
            change(game);
            await game.RunAsync(new QuestMoveHandler(), step with { Position = new Vector3(900, 0, 0) });
            Assert.DoesNotContain(game.Log, static entry => entry.EndsWith("fly", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Move_FlightWithoutATeleportIsStillTriedOnFoot()
    {
        var game = StuckGame("卡住了");
        game.Attuned.Clear();
        game.Flying.Add(Home);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0), Fly = true }));
        Assert.Equal(["move <900, 0, 0> 3 fly", "move <900, 0, 0> 3 walk"], game.Log);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task Move_GivesUpAfterAFixedNumberOfTrips(bool fly, int trips)
    {
        var game = StuckGame("甲", "乙", "丙", "丁", "戊");
        if (fly)
            game.Flying.Add(Home);
        var result = await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0), Fly = fly });
        Is(QuestStepOutcome.Failed, result);
        Assert.Contains("甲", result.Detail);
        // Doing the sequence before again would not help.
        Assert.True(result.Final);
        Assert.Equal(trips, game.Log.Count(static entry => entry.StartsWith("move", StringComparison.Ordinal)));
        Assert.Equal(1, game.Log.Count(static entry => entry.StartsWith("teleport", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Move_DoesNotTeleportWhereThatIsNoUse()
    {
        var step = Step() with { Position = new Vector3(900, 0, 0) };
        var cases = new (Action<Fake> Change, QuestStep Step, string Why)[]
        {
            (static game => game.NavigationWorks = false, step, "导航"),
            (static game => game.State = QuestPlayerState.InDuty, step, "副本"),
            (static game => game.Statuses.Add(565), step, "不能传送的状态"),
            (static game => game.Attuned.Clear(), step, "没有可以传送的以太之光"),
            (static _ => { }, step with { Mount = true }, "坐骑"),
        };
        foreach (var (change, trip, why) in cases)
        {
            var game = StuckGame("卡住了");
            change(game);
            var result = await game.RunAsync(new QuestMoveHandler(), trip);
            Is(QuestStepOutcome.Failed, result);
            Assert.Contains(why, result.Detail);
            Assert.Single(game.Log);
        }
    }

    [Fact]
    public async Task Move_TeleportThatDoesNotHappenIsAFailure()
    {
        var game = StuckGame("卡住了");
        game.TeleportsWork = false;
        var result = await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0) });
        Is(QuestStepOutcome.Failed, result);
        Assert.Single(game.Log, static entry => entry.StartsWith("move", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Move_FightOrZoneChangeOnALaterTripDoesTheStepAgain()
    {
        foreach (var change in new Action<Fake>[] { static game => game.State = QuestPlayerState.InCombat, static game => game.Territory = Field })
        {
            var game = StuckGame();
            var trips = 0;
            game.OnMove = () =>
            {
                if (++trips == 2)
                    change(game);
                return "x";
            };
            Is(QuestStepOutcome.Retry, await game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0) }));
            Assert.Equal(2, trips);
        }
    }

    [Fact]
    public async Task Move_CancellationEndsTheEscape()
    {
        using var source = new CancellationTokenSource();
        var game = StuckGame("卡住了");
        game.OnTeleport = _ =>
        {
            source.Cancel();
            return true;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => game.RunAsync(new QuestMoveHandler(), Step() with { Position = new Vector3(900, 0, 0) }, source.Token));
        Assert.Equal(["move <900, 0, 0> 3 walk", "teleport 11"], game.Log);
    }

    // Leftovers ----------------------------------------------------------------------------------

    private static QuestAlliedMountHandler AlliedMount(params QuestSequence[] sequences) =>
        new(_ => new QuestPath { Id = Quest, NameEn = "x", Group = "x", Sequences = sequences });

    private static Fake MountedGame()
    {
        var game = new Fake { State = QuestPlayerState.Mounted, Mounted = 307, Territory = Field };
        game.AetheryteNames["Ultima Thule - Base Omicron"] = 181;
        game.AddAetheryte(181, Home, Vector3.Zero);
        game.Attuned.Add(181);
        game.ActionNames["Throw"] = 10013;
        return game;
    }

    private static readonly QuestSequence LendsMount = new(1, [Step() with { Target = 1044060 }], true);
    private static readonly QuestSequence ThrowsFromMount = new(2, [Step(QuestStepType.Action) with { Action = "Throw" }], true);

    [Fact]
    public async Task AlliedMount_IsLeftForTheHandIn()
    {
        var game = MountedGame();
        game.Sequence = 255;
        Is(QuestStepOutcome.Done, await game.RunAsync(AlliedMount(LendsMount, ThrowsFromMount), Step(QuestStepType.CompleteQuest)));
        Assert.Equal(["teleport 181"], game.Log);
    }

    [Fact]
    public async Task AlliedMount_IsKeptWhileTheQuestNeedsIt()
    {
        var game = MountedGame();
        game.Sequence = 2;
        Is(QuestStepOutcome.Done, await game.RunAsync(AlliedMount(LendsMount, ThrowsFromMount), ThrowsFromMount.Steps[0]));
        Assert.Empty(game.Log);
        // Lent by another quest: this one has not handed it out yet.
        game.Sequence = 1;
        Is(QuestStepOutcome.Done, await game.RunAsync(AlliedMount(LendsMount, ThrowsFromMount), LendsMount.Steps[0]));
        Assert.Equal(["teleport 181"], game.Log);
    }

    [Fact]
    public async Task AlliedMount_IsLeftOnFootByAQuestWithoutMountedSteps()
    {
        var game = MountedGame();
        Is(QuestStepOutcome.Done, await game.RunAsync(AlliedMount(LendsMount), Step()));
        Assert.Equal(["dismount"], game.Log);
    }

    [Fact]
    public async Task AlliedMount_WithoutAetheryteDismounts()
    {
        var game = MountedGame();
        game.Attuned.Clear();
        game.Sequence = 255;
        Is(QuestStepOutcome.Done, await game.RunAsync(AlliedMount(ThrowsFromMount), Step()));
        Assert.Equal(["dismount"], game.Log);
    }

    [Fact]
    public async Task AlliedMount_OtherMountsAndQuestsAreLeftAlone()
    {
        var game = MountedGame();
        game.Mounted = 1;
        game.Sequence = 255;
        Is(QuestStepOutcome.Done, await game.RunAsync(AlliedMount(ThrowsFromMount), Step()));
        game = MountedGame();
        game.Accepted = false;
        Is(QuestStepOutcome.Done, await game.RunAsync(AlliedMount(ThrowsFromMount), Step()));
        Assert.Empty(game.Log);
        Assert.False(AlliedMount().Handles(game.Context(Step()) with { Quest = QuestElementId.Quest(4349), Sequence = 1 }));
    }

    [Fact]
    public async Task GatheringWindow_IsClosedAndWaitedFor()
    {
        var game = new Fake();
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestGatheringWindowHandler(), Step()));
        Assert.Empty(game.Log);
        game.State = QuestPlayerState.Gathering;
        game.GatheringWindows = 2;
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestGatheringWindowHandler(), Step()));
        Assert.Equal(["close", "close"], game.Log);
        Assert.Equal(QuestPlayerState.None, game.State);
    }

    [Fact]
    public async Task GatheringWindow_ThatDoesNotCloseEnds()
    {
        var game = new Fake { State = QuestPlayerState.Gathering, GatheringWindows = int.MaxValue };
        var started = game.Clock;
        Is(QuestStepOutcome.Retry, await game.RunAsync(new QuestGatheringWindowHandler(), Step()));
        Assert.True(game.Clock - started < TimeSpan.FromSeconds(15));
        // Fishing has no such window.
        game = new Fake { State = QuestPlayerState.Gathering | QuestPlayerState.Fishing };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestGatheringWindowHandler(), Step()));
    }

    [Fact]
    public async Task StartDelay()
    {
        var game = new Fake();
        var started = game.Clock;
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestStartDelayHandler(), Step() with { DelaySecondsAtStart = 5 }));
        Assert.Equal(TimeSpan.FromSeconds(5), game.Clock - started);
    }

    // Wait at end --------------------------------------------------------------------------------

    private static readonly IReadOnlyList<QuestVariableFlag?> Flags = [null, null, null, null, null, new QuestVariableFlag(null, 8)];

    private static QuestWaitAtEndHandler End() => new(new QuestRewardHandler());

    [Fact]
    public async Task End_CompletionFlags()
    {
        var game = new Fake();
        var step = Step() with { CompletionFlags = Flags };
        game.After(TimeSpan.FromSeconds(10), () => game.Variables = [0, 0, 0, 0, 0, 8]);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step));
        game.Variables = new byte[6];
        game.Refusal = "没有匹配的选项";
        var stalled = await game.RunAsync(End(), step);
        Is(QuestStepOutcome.Retry, stalled);
        Assert.Contains("没有匹配的选项", stalled.Detail);
        game.After(TimeSpan.FromSeconds(2), () => game.Sequence = 2);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step));
    }

    [Fact]
    public async Task End_Combat()
    {
        var game = new Fake { State = QuestPlayerState.InCombat };
        var started = game.Clock;
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step(QuestStepType.Combat) with { EnemySpawnType = QuestEnemySpawnType.FinishCombatIfAny }));
        Assert.Equal(started, game.Clock);
        game.After(TimeSpan.FromSeconds(20), () => game.State = QuestPlayerState.None);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step(QuestStepType.Combat)));
        game.State = QuestPlayerState.InCombat;
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), Step(QuestStepType.Combat)));
    }

    [Theory]
    [InlineData(QuestStepType.WaitForManualProgress)]
    [InlineData(QuestStepType.Instruction)]
    [InlineData(QuestStepType.Snipe)]
    public async Task End_ManualStepsWaitForProgress_ThenAskThePlayer(QuestStepType type)
    {
        var game = new Fake();
        game.After(TimeSpan.FromSeconds(30), () => game.Variables = [1, 0, 0, 0, 0, 0]);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step(type)));
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(End(), Step(type)));
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(End(), Step(type) with { CompletionFlags = Flags }));
        game.After(TimeSpan.FromSeconds(5), () => game.Sequence = 255);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step(type)));
    }

    [Theory]
    [InlineData(QuestStepType.WalkTo)]
    [InlineData(QuestStepType.Jump)]
    public async Task End_WalkAndJumpDoNotWait(QuestStepType type)
    {
        var game = new Fake { State = QuestPlayerState.Occupied };
        var started = game.Clock;
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step(type)));
        Assert.Equal(started, game.Clock);
    }

    [Fact]
    public async Task End_NpcWalksToAPlace()
    {
        var game = new Fake();
        var step = Step(QuestStepType.WaitForNpcAtPosition) with { Target = 7, Position = new Vector3(10, 0, 0), NpcWaitDistance = 2 };
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), step));
        game.Objects.Add(Fake.Object(7));
        game.After(TimeSpan.FromSeconds(30), () => game.Objects[0] = Fake.Object(7, new Vector3(9, 0, 0)));
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step));
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), step with { NpcWaitDistance = null }));
        Is(QuestStepOutcome.Failed, await game.RunAsync(End(), step with { Target = null }));
    }

    [Theory]
    [InlineData(QuestStepType.Interact)]
    [InlineData(QuestStepType.UseItem)]
    public async Task End_TargetTerritory(QuestStepType type)
    {
        var game = new Fake();
        game.After(TimeSpan.FromSeconds(2), () => game.State = QuestPlayerState.Loading);
        game.After(TimeSpan.FromSeconds(30), () =>
        {
            game.Territory = Field;
            game.State = QuestPlayerState.None;
        });
        var step = Step(type) with { TargetTerritory = Field, Position = new Vector3(1, 0, 0) };
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step));
        game.Territory = Home;
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), step));

        // The same territory: the player is taken to another place in it.
        var inside = step with { TargetTerritory = Home };
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), inside));
        game.After(TimeSpan.FromSeconds(2), () => game.Position = new Vector3(60, 0, 0));
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), inside));
    }

    [Fact]
    public async Task End_AcceptOwnAndOtherQuest()
    {
        var game = new Fake { Accepted = false, Sequence = 0 };
        var step = Step(QuestStepType.AcceptQuest);
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), step));
        game.After(TimeSpan.FromSeconds(3), () => game.Accepted = true);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step));

        // A quest that completes at once; a repeatable one that was completed before does not count.
        game.Accepted = false;
        game.Completed = true;
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), step));
        game.WhyNot = "已完成";
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step));

        game = new Fake();
        game.OtherAccepted.Add(55);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step with { PickUpQuestId = 55 }));
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), step with { PickUpQuestId = 56 }));
        game.NewGamePlus = true;
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step with { PickUpQuestId = 56 }));
    }

    [Fact]
    public async Task End_AcceptFromAnNpcWithoutMarkerIsTriedOnceMoreOnly()
    {
        var step = Step(QuestStepType.AcceptQuest) with { Target = 7 };
        var game = new Fake { Accepted = false, Sequence = 0 };
        game.Objects.Add(Fake.Object(7) with { Kind = QuestObjectKind.Npc, NamePlateIconId = 0 });
        var started = game.Clock;
        var result = await game.RunAsync(End(), step);
        Is(QuestStepOutcome.Retry, result);
        Assert.Equal(1, result.MaxRetries);
        Assert.Contains("任务标记", result.Detail);
        Assert.InRange((game.Clock - started).TotalSeconds, 7, 12);

        // With a marker, or with a window that was not answered, it is tried as often as any step.
        game.Objects[0] = game.Objects[0] with { NamePlateIconId = 71201 };
        Assert.Null((await game.RunAsync(End(), step)).MaxRetries);
        game.Objects[0] = game.Objects[0] with { NamePlateIconId = 0 };
        game.Refusal = "认不出的窗口";
        Assert.Null((await game.RunAsync(End(), step)).MaxRetries);
    }

    [Fact]
    public async Task End_CompleteUsesRewards()
    {
        var game = new Fake { Sequence = 255, Options = new QuestEngineOptions { UseRewardItems = true } };
        game.Rewards = [new(500, 1, TimeSpan.Zero, false)];
        var step = Step(QuestStepType.CompleteQuest);
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), step));
        Assert.Empty(game.Log);
        game.After(TimeSpan.FromSeconds(4), () => game.Accepted = false);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), step));
        Assert.Equal(["use 500"], game.Log);
    }

    [Fact]
    public async Task End_OtherStepsWaitForTheTalkToEnd()
    {
        var game = new Fake { State = QuestPlayerState.Cutscene };
        // A long cutscene counts only a tenth.
        game.After(TimeSpan.FromMinutes(20), () => game.State = QuestPlayerState.None);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step()));
        game.WindowBusy = true;
        game.Refusal = "认不出的窗口";
        var stalled = await game.RunAsync(End(), Step());
        Is(QuestStepOutcome.Failed, stalled);
        Assert.Contains("认不出的窗口", stalled.Detail);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step(QuestStepType.None)));
    }

    [Fact]
    public async Task Waits_EndSoonWhenNothingGoesOn()
    {
        foreach (var step in new[] { Step() with { CompletionFlags = Flags }, Step(QuestStepType.CompleteQuest), Step(QuestStepType.AcceptQuest) with { PickUpQuestId = 56 } })
        {
            var game = new Fake();
            var started = game.Clock;
            Is(QuestStepOutcome.Retry, await game.RunAsync(End(), step));
            Assert.InRange((game.Clock - started).TotalSeconds, 15, 25);

            // A talk goes on: the effect may still come.
            game = new Fake { State = QuestPlayerState.Occupied };
            game.After(TimeSpan.FromSeconds(40), () =>
            {
                game.Accepted = false;
                game.OtherAccepted.Add(56);
                game.State = QuestPlayerState.None;
            });
            Is(QuestStepOutcome.Done, await game.RunAsync(End(), step));
        }
    }

    [Fact]
    public async Task Waits_EndWhenAWindowStaysUnanswered_AndThePlayerIsTold()
    {
        var game = new Fake { WindowBusy = true, State = QuestPlayerState.Occupied, Refusal = "没有对应的选项" };
        var started = game.Clock;
        var stalled = await game.RunAsync(End(), Step());
        Is(QuestStepOutcome.Failed, stalled);
        Assert.Contains("没有对应的选项", stalled.Detail);
        Assert.InRange((game.Clock - started).TotalSeconds, 20, 35);
        Assert.Contains("没有对应的选项", Assert.Single(game.Reports));

        // The player answers it.
        game.After(TimeSpan.FromSeconds(15), () =>
        {
            game.Refusal = null;
            game.WindowBusy = false;
            game.State = QuestPlayerState.None;
        });
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step()));

        // In steps the player does by hand the windows are theirs.
        game.Refusal = "没有对应的选项";
        game.After(TimeSpan.FromSeconds(90), () => game.Sequence = 255);
        Is(QuestStepOutcome.Done, await game.RunAsync(End(), Step(QuestStepType.Instruction)));
    }

    [Fact]
    public async Task Waits_EndOnDeathAndCancellation()
    {
        var game = new Fake { State = QuestPlayerState.Dead };
        var started = game.Clock;
        Is(QuestStepOutcome.Retry, await game.RunAsync(End(), Step() with { CompletionFlags = Flags }));
        Assert.Equal(started, game.Clock);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Fake().RunAsync(End(), Step() with { CompletionFlags = Flags }, stop.Token));
    }

    // Gather, fish, craft ------------------------------------------------------------------------

    private static QuestGatheringPoint Point(uint id, string suffix, params QuestStep[] steps) => new()
    {
        Id = id,
        NameEn = $"Place{suffix}",
        Group = "g",
        Steps = steps.Length > 0 ? steps : [Step(QuestStepType.None, Field)],
        Groups = [new([new(1, null, [new(new Vector3(5, 6, 7), null, null, null, null)])])],
    };

    private static QuestGatherHandler Gather(Fake game, Dictionary<uint, QuestGatheringPoint> points, uint[]? questPoints = null)
    {
        QuestGatherHandler? self = null;
        IReadOnlyList<IQuestStepHandler> All() =>
            [End(), new QuestMoveHandler(), self!, new QuestSkipCheckHandler(), new QuestAetheryteShortcutHandler()];
        self = new QuestGatherHandler(id => points.GetValueOrDefault(id), _ => questPoints ?? [], All);
        return self;
    }

    private static QuestStep GatherStep(int count = 3, int? collectability = null) =>
        Step(QuestStepType.Gather, Field) with { ItemsToGather = [new() { ItemId = 38276, ItemCount = count, Collectability = collectability }] };

    [Fact]
    public async Task Gather_TravelsChangesClassAndGathers()
    {
        var game = FieldGame();
        game.Job = 19;
        game.AcceptedJob = 17;
        game.Sources = [new(906, 16), new(908, 17)];
        game.OnGather = (_, _, _) =>
        {
            game.Stock[38276] = new QuestItemStock(3);
            return null;
        };
        var handler = Gather(game, new() { [906] = Point(906, "_MIN"), [908] = Point(908, "_BTN") });
        Is(QuestStepOutcome.Done, await game.RunAsync(handler, GatherStep()));
        Assert.Equal(["job 17", "teleport 20", "move <5, 6, 7> 3 walk", "gather 38276 908 17"], game.Log);
        Assert.Equal(QuestStepType.Gather, game.WindowStep?.Step.Type);
    }

    [Fact]
    public async Task Gather_OwnedItemsNeedNoPointOrClass()
    {
        var game = new Fake { Job = 19 };
        game.Stock[38276] = new QuestItemStock(3);
        Is(QuestStepOutcome.Done, await game.RunAsync(Gather(game, []), GatherStep()));
        Assert.Empty(game.Log);

        // Collectables count by their collectability.
        Is(QuestStepOutcome.Failed, await game.RunAsync(Gather(game, []), GatherStep(collectability: 600)));
        game.Collectables[38276] = 3;
        Is(QuestStepOutcome.Done, await game.RunAsync(Gather(game, []), GatherStep(collectability: 600)));
    }

    [Fact]
    public async Task Gather_PrefersPointsWithData_AndTheStepsPoint()
    {
        var game = FieldGame();
        game.Territory = Field;
        game.Job = 16;
        game.Sources = [new(1, 16), new(2, 16)];
        game.OnGather = (_, _, _) => "没采到";
        var points = new Dictionary<uint, QuestGatheringPoint> { [2] = Point(2, "_MIN"), [3] = Point(3, "_BTN") };
        var failed = await game.RunAsync(Gather(game, points), GatherStep());
        Is(QuestStepOutcome.Failed, failed);
        Assert.Contains("没采到", failed.Detail);
        Assert.Contains("gather 38276 2 16", game.Log);
        Is(QuestStepOutcome.Failed, await game.RunAsync(Gather(game, points), GatherStep() with { GatheringPoint = 3 }));
        Assert.Contains("gather 38276 3 17", game.Log);

        // Quest items are only listed in ruri's own data.
        game.Sources = [];
        game.Log.Clear();
        Is(QuestStepOutcome.Failed, await game.RunAsync(Gather(game, points, [2]), GatherStep()));
        Assert.Contains("gather 38276 2 16", game.Log);

        // Nothing known: the engine is asked with the class of the step.
        game.JobNames["Botanist"] = [17];
        Is(QuestStepOutcome.Failed, await game.RunAsync(
            Gather(game, []), GatherStep() with { RequiredQuestAcceptedJob = ["Botanist"] }));
        Assert.Contains("gather 38276 0 17", game.Log);
        game.Job = 19;
        var unknown = await game.RunAsync(Gather(game, []), GatherStep());
        Is(QuestStepOutcome.Failed, unknown);
        Assert.Contains("用哪个职业", unknown.Detail);
    }

    [Fact]
    public async Task Gather_SkippedTravelStepsOnlySkipThemselves()
    {
        var game = FieldGame();
        game.Territory = Field;
        game.Job = 16;
        game.Sources = [new(1, 16)];
        game.OnGather = (_, _, _) =>
        {
            game.Stock[38276] = new QuestItemStock(3);
            return null;
        };
        var entrance = WithStepIf(
            Step(QuestStepType.Interact) with { Target = 5, Position = Vector3.One }, new QuestSkipCondition { InTerritory = [Field] });
        Is(QuestStepOutcome.Done, await game.RunAsync(
            Gather(game, new() { [1] = Point(1, "_MIN", entrance, Step(QuestStepType.None, Field)) }), GatherStep()));
        Assert.Equal(["gather 38276 1 16"], game.Log);
    }

    [Fact]
    public async Task Fish_ItemsAndFlags()
    {
        var game = new Fake { Job = 19, State = QuestPlayerState.Mounted };
        game.OnFish = (item, _) =>
        {
            game.Stock[item.ItemId] = new QuestItemStock(item.ItemCount);
            return Task.FromResult<string?>(null);
        };
        var step = Step(QuestStepType.Fish) with { ItemsToGather = [new() { ItemId = 1, ItemCount = 2 }, new() { ItemId = 2, ItemCount = 1 }] };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestFishHandler(), step));
        Assert.Equal(["dismount", "job 18", "fish 1", "fish 2"], game.Log);

        // Only the variables count: the engine is stopped when they match.
        game.Log.Clear();
        game.OnFish = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };
        game.After(TimeSpan.FromSeconds(30), () => game.Variables = [0, 0, 0, 0, 0, 8]);
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestFishHandler(), Step(QuestStepType.Fish) with { CompletionFlags = Flags }));
        Assert.Equal(["fish 0"], game.Log);

        game.Variables = new byte[6];
        var limit = await game.RunAsync(new QuestFishHandler(), Step(QuestStepType.Fish) with { CompletionFlags = Flags });
        Is(QuestStepOutcome.Failed, limit);
        Assert.Contains("分钟没有钓够", limit.Detail);
        Is(QuestStepOutcome.Failed, await game.RunAsync(new QuestFishHandler(), Step(QuestStepType.Fish)));
    }

    [Fact]
    public async Task Fish_CancellationWaitsForTheEngineToStop()
    {
        using var source = new CancellationTokenSource();
        var stopped = false;
        var game = new Fake { Job = 18 };
        game.OnFish = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                await Task.Delay(50, CancellationToken.None);
                stopped = true;
                throw;
            }

            return null;
        };
        game.After(TimeSpan.FromSeconds(5), source.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => game.RunAsync(new QuestFishHandler(), Step(QuestStepType.Fish) with { CompletionFlags = Flags }, source.Token));
        Assert.True(stopped);
    }

    [Fact]
    public async Task Craft_OnlyWhatIsMissing_InTheWantedQuality()
    {
        var game = new Fake();
        var step = Step(QuestStepType.Craft) with { ItemId = 9, ItemCount = 6 };
        game.Stock[9] = new QuestItemStock(4, 1);
        game.OnCraft = (item, count, _) =>
        {
            game.Stock[item] = new QuestItemStock(game.Stock[item].Total + count, game.Stock[item].HighQuality + count);
            return null;
        };
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestCraftHandler(), step));
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestCraftHandler(), step));
        Is(QuestStepOutcome.Done, await game.RunAsync(new QuestCraftHandler(), step with { ItemQuality = QuestItemQuality.HighQuality }));
        Assert.Equal(["craft 9 2 nq", "craft 9 3 hq"], game.Log);
        game.Stock.Clear();
        game.OnCraft = static (_, _, _) => "缺材料";
        var failed = await game.RunAsync(new QuestCraftHandler(), step);
        Is(QuestStepOutcome.Failed, failed);
        Assert.Contains("缺材料", failed.Detail);
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(new QuestCraftHandler(), Step(QuestStepType.Craft)));
    }

    [Fact]
    public async Task FightsAreEndedBeforeAStepIsDoneAgain()
    {
        var game = FieldGame();
        game.State = QuestPlayerState.InCombat;
        var fights = 0;
        var answer = QuestStepResult.Done;
        var guarded = new QuestFightOffHandler(new QuestAetheryteShortcutHandler(), (_, _) =>
        {
            fights++;
            return Task.FromResult(answer);
        });
        Is(QuestStepOutcome.Retry, await game.RunAsync(guarded, FieldStep()));
        answer = QuestStepResult.NeedsPlayer("打不过");
        Is(QuestStepOutcome.NeedsPlayer, await game.RunAsync(guarded, FieldStep()));
        Assert.Equal(2, fights);
        game.State = QuestPlayerState.None;
        Is(QuestStepOutcome.Done, await game.RunAsync(guarded, FieldStep()));
        Assert.Equal(2, fights);
    }

    // Composition --------------------------------------------------------------------------------

    [Fact]
    public void AllHandlersHaveTheirOwnOrder()
    {
        var handlers = QuestSharedSteps.Create(QuestPathLibrary.Load(), static () => []);
        Assert.Equal(handlers.Count, handlers.Select(static handler => handler.Order).Distinct().Count());
        Assert.Equal(handlers.Select(static handler => handler.Order).Order(), handlers.Select(static handler => handler.Order));
        Assert.Equal(390, handlers[^1].Order);
    }

    /// <summary>A small game: territories, aetherytes, items; delays move its clock.</summary>
    private sealed class Fake
    {
        private readonly List<(DateTimeOffset At, Action Act)> _timers = [];

        public Fake()
        {
            OnSwitchJob = job =>
            {
                Job = job;
                return true;
            };
        }

        public DateTimeOffset Clock { get; private set; } = new(2026, 11, 23, 0, 0, 0, TimeSpan.Zero);

        public List<string> Log { get; } = [];

        public List<string> Reports { get; } = [];

        public QuestEngineOptions Options { get; set; } = new();

        public QuestPlayerState State { get; set; }

        public uint Territory { get; set; } = Home;

        public Vector3 Position { get; set; }

        public uint Job { get; set; } = 19;

        public bool Accepted { get; set; } = true;

        public bool Completed { get; set; }

        public byte Sequence { get; set; } = 1;

        public byte[] Variables { get; set; } = new byte[6];

        public uint AcceptedJob { get; set; }

        public bool NewGamePlus { get; set; }

        public string? WhyNot { get; set; }

        public string? Refusal { get; set; }

        public bool WindowBusy { get; set; }

        public QuestStepContext? WindowStep { get; private set; }

        public HashSet<uint> Attuned { get; } = [];

        public HashSet<uint> Currents { get; } = [];

        public HashSet<uint> Flying { get; } = [];

        public HashSet<uint> Statuses { get; } = [];

        public HashSet<uint> OtherAccepted { get; } = [];

        public Dictionary<uint, QuestItemStock> Stock { get; } = [];

        public Dictionary<uint, int> Collectables { get; } = [];

        public Dictionary<string, uint> AetheryteNames { get; } = [];

        public Dictionary<string, (uint Row, uint Territory)> ShardNames { get; } = [];

        public Dictionary<string, uint[]> JobNames { get; } = [];

        public Dictionary<string, uint> ActionNames { get; } = [];

        public List<QuestObject> Objects { get; } = [];

        public IReadOnlyList<uint>? AcceptJobs { get; set; }

        public IReadOnlyList<QuestRewardItem> Rewards { get; set; } = [];

        public IReadOnlyList<QuestGatherSource> Sources { get; set; } = [];

        public bool TeleportsWork { get; set; } = true;

        public bool NavigationWorks { get; set; } = true;

        public uint Mounted { get; set; }

        /// <summary>Gathering windows that are open, one behind the other.</summary>
        public int GatheringWindows { get; set; }

        public bool AethernetWorks { get; set; } = true;

        /// <summary>The aetherytes are one aethernet that is also used where no data names it.</summary>
        public bool IsCity { get; set; }

        public Func<Vector3, Vector3, float?> PathLength { get; set; } = static (_, _) => null;

        public ICityTravel City()
        {
            var context = Context(Step());
            return new CityTravel(_ => Task.FromResult(context.Game), () => context.Travel, QuestNameTable.Load(), Reports.Add, DelayAsync);
        }

        public Vector3? TeleportTarget { get; set; }

        public Func<uint, bool> OnSwitchJob { get; set; }

        public Action? OnRemoveCrystal { get; set; }

        public Func<uint, bool> OnTeleport { get; set; } = static _ => true;

        public Func<QuestObject, bool> OnInteract { get; set; } = static _ => true;

        public Func<string?> OnMove { get; set; } = static () => null;

        public Action OnLand { get; set; } = static () => { };

        public Func<QuestGatherItem, uint, uint, string?> OnGather { get; set; } = static (_, _, _) => null;

        public Func<QuestGatherItem, CancellationToken, Task<string?>> OnFish { get; set; } = static (_, _) => Task.FromResult<string?>(null);

        public Func<uint, int, bool, string?> OnCraft { get; set; } = static (_, _, _) => null;

        public Dictionary<uint, (uint Territory, Vector3 Position, bool Shard)> Aetherytes { get; } = [];

        public static QuestObject Object(uint id, Vector3 position = default) =>
            new(id, id, QuestObjectKind.Npc, position, 1, true, 0, "x");

        public void AddAetheryte(uint id, uint territory, Vector3 position, bool shard = false) => Aetherytes[id] = (territory, position, shard);

        public void After(TimeSpan time, Action act) => _timers.Add((Clock + time, act));

        public Task<QuestStepResult> RunAsync(IQuestStepHandler handler, QuestStep step, CancellationToken ct = default)
        {
            var context = Context(step);
            return handler.Handles(context) ? handler.RunAsync(context, ct) : Task.FromResult(QuestStepResult.Done);
        }

        public QuestStepContext Context(QuestStep step) => new()
        {
            Quest = Quest,
            QuestName = "测试",
            Sequence = Accepted ? Sequence : (byte)0,
            StepIndex = 0,
            Step = step,
            SequenceSteps = [step],
            Game = QuestRunnerTests.DefaultProxy<IQuestGame>.Create(Answer),
            Travel = QuestRunnerTests.DefaultProxy<IQuestTravel>.Create(Travel),
            Windows = QuestRunnerTests.DefaultProxy<IQuestWindows>.Create(Windows),
            Work = QuestRunnerTests.DefaultProxy<IQuestWork>.Create(Work),
            Names = QuestRunnerTests.DefaultProxy<IQuestNameResolver>.Create(Names),
            Options = Options,
            Report = Reports.Add,
            Delay = DelayAsync,
            Now = () => Clock,
        };

        private async Task DelayAsync(TimeSpan time, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Clock += time;
            foreach (var timer in _timers.Where(timer => timer.At <= Clock).ToArray())
            {
                _timers.Remove(timer);
                timer.Act();
            }

            await Task.Yield();
        }

        private object? Answer(string method, object?[] args) => method switch
        {
            nameof(IQuestGame.StateAsync) => Task.FromResult(State),
            nameof(IQuestGame.PositionAsync) => Task.FromResult<Vector3?>(Position),
            nameof(IQuestGame.TerritoryAsync) => Task.FromResult(Territory),
            nameof(IQuestGame.JobAsync) => Task.FromResult((Job, 100)),
            nameof(IQuestGame.ProgressAsync) => Task.FromResult(Progress((QuestElementId)args[0]!)),
            nameof(IQuestGame.WorldAsync) => Task.FromResult(new QuestWorld
            {
                Territory = Territory,
                Position = Position,
                QuestVariables = Accepted ? Variables : null,
                FlyingTerritories = Flying,
                IsNewGamePlus = NewGamePlus,
                CurrentClassJob = Job,
                AcceptedClassJob = AcceptedJob,
            }),
            nameof(IQuestGame.ItemStockAsync) => Task.FromResult(Stock.GetValueOrDefault((uint)args[0]!)),
            nameof(IQuestGame.CollectableStockAsync) => Task.FromResult(Collectables.GetValueOrDefault((uint)args[0]!)),
            nameof(IQuestGame.FindObjectAsync) => Task.FromResult(Objects.FirstOrDefault(found => found.BaseId == (uint)args[0]!)),
            nameof(IQuestGame.InteractAsync) => Logged($"interact {((QuestObject)args[0]!).BaseId}", OnInteract((QuestObject)args[0]!)),
            nameof(IQuestGame.UseItemAsync) => Logged($"use {args[0]}", true),
            nameof(IQuestGame.HasStatusAsync) => Task.FromResult(Statuses.Contains((uint)args[0]!)),
            nameof(IQuestGame.TeleportAsync) => Task.FromResult(Teleport((uint)args[0]!)),
            nameof(IQuestGame.AethernetAsync) => Logged($"aethernet {args[0]} {args[1]}", Aethernet((uint)args[1]!)),
            nameof(IQuestGame.CityCrystalsAsync) => Task.FromResult<IReadOnlyList<CityCrystal>>(
                IsCity
                    ? [.. Aetherytes.Select(entry => new CityCrystal(
                        entry.Key, entry.Value.Territory, entry.Value.Position, 1, !entry.Value.Shard, Attuned.Contains(entry.Key)))]
                    : []),
            nameof(IQuestGame.AetherytePositionsAsync) => Task.FromResult<IReadOnlyDictionary<uint, Vector3>>(
                Aetherytes.Where(entry => entry.Value.Territory == (uint)args[0]!).ToDictionary(static entry => entry.Key, static entry => entry.Value.Position)),
            nameof(IQuestGame.AetheryteAsync) => Task.FromResult(
                Aetherytes.TryGetValue((uint)args[0]!, out var known) ? new QuestAetheryte((uint)args[0]!, known.Territory, known.Shard) : null),
            nameof(IQuestGame.IsAetheryteAttunedAsync) => Task.FromResult(Attuned.Contains((uint)args[0]!)),
            nameof(IQuestGame.IsAetherCurrentUnlockedAsync) => Task.FromResult(Currents.Contains((uint)args[0]!)),
            nameof(IQuestGame.MainAetheryteAsync) => Task.FromResult(
                Aetherytes.FirstOrDefault(entry => entry.Value.Territory == (uint)args[0]! && !entry.Value.Shard).Key),
            nameof(IQuestGame.SwitchJobAsync) => Logged($"job {args[0]}", OnSwitchJob((uint)args[0]!)),
            nameof(IQuestGame.RemoveJobCrystalAsync) => RemoveCrystal(),
            nameof(IQuestGame.SaveGearsetAsync) => Logged((bool)args[0]! ? "gearset new" : "gearset", true),
            nameof(IQuestGame.MountAsync) => Mount((bool)args[0]!),
            nameof(IQuestGame.MountIdAsync) => Task.FromResult(Mounted),
            nameof(IQuestGame.CloseGatheringAsync) => Task.FromResult(CloseGathering()),
            nameof(IQuestGame.AcceptJobsAsync) => Task.FromResult(AcceptJobs),
            nameof(IQuestGame.RewardItemsAsync) => Task.FromResult(Rewards),
            nameof(IQuestGame.GatherSourcesAsync) => Task.FromResult(Sources),
            nameof(IQuestGame.WhyNotAcceptableAsync) => Task.FromResult(WhyNot),
            _ => null,
        };

        private QuestProgress Progress(QuestElementId quest) => quest == Quest
            ? new QuestProgress(Accepted, Completed, Accepted ? Sequence : (byte)0, Variables, AcceptedJob)
            : new QuestProgress(OtherAccepted.Contains(quest.Value), false, 0, new byte[6], 0);

        private Task<bool> Logged(string entry, bool result)
        {
            Log.Add(entry);
            return Task.FromResult(result);
        }

        private bool Teleport(uint aetheryte)
        {
            if (!OnTeleport(aetheryte))
                return false;
            Log.Add($"teleport {aetheryte}");
            if (!TeleportsWork)
                return true;
            State = QuestPlayerState.Casting;
            After(TimeSpan.FromSeconds(5), () => State = QuestPlayerState.Loading);
            After(TimeSpan.FromSeconds(8), () =>
            {
                State = QuestPlayerState.None;
                Territory = Aetherytes[aetheryte].Territory;
                Position = TeleportTarget ?? Aetherytes[aetheryte].Position;
            });
            return true;
        }

        private bool Aethernet(uint to)
        {
            if (!AethernetWorks)
                return false;
            After(TimeSpan.FromSeconds(2), () => (Territory, Position) = (Aetherytes[to].Territory, Aetherytes[to].Position));
            return true;
        }

        private bool CloseGathering()
        {
            if (GatheringWindows == 0)
                return false;
            Log.Add("close");
            if (--GatheringWindows == 0)
                After(TimeSpan.FromSeconds(2), () => State &= ~QuestPlayerState.Gathering);
            return true;
        }

        private Task<bool> RemoveCrystal()
        {
            Log.Add("crystal");
            OnRemoveCrystal?.Invoke();
            return Task.FromResult(OnRemoveCrystal is not null);
        }

        private Task<bool> Mount(bool mount)
        {
            Log.Add(mount ? "mount" : "dismount");
            State = mount ? State | QuestPlayerState.Mounted : State & ~QuestPlayerState.Mounted;
            return Task.FromResult(true);
        }

        private object? Travel(string method, object?[] args)
        {
            switch (method)
            {
                case nameof(IQuestTravel.MoveToAsync):
                    Log.Add(FormattableString.Invariant($"move {args[1]} {args[3]} {((bool)args[4]! ? "fly" : "walk")}"));
                    var why = OnMove();
                    if (why is null)
                        Position = (Vector3)args[1]!;
                    return Task.FromResult(why);
                case nameof(IQuestTravel.DirectAsync):
                    Log.Add(FormattableString.Invariant($"direct {((IReadOnlyList<Vector3>)args[0]!)[0]}"));
                    return Task.FromResult<string?>(null);
                case nameof(IQuestTravel.PathLengthAsync):
                    return Task.FromResult(PathLength((Vector3)args[0]!, (Vector3)args[1]!));
                case nameof(IQuestTravel.GroundSpeedAsync):
                    return Task.FromResult(CityTravelPlanner.WalkSpeed);
                case nameof(IQuestTravel.IsUsableAsync):
                    return Task.FromResult(NavigationWorks);
                case nameof(IQuestTravel.LandAsync):
                    Log.Add("land");
                    OnLand();
                    return Task.FromResult(true);
                default:
                    return null;
            }
        }

        private object? Windows(string method, object?[] args)
        {
            switch (method)
            {
                case nameof(IQuestWindows.SetStep):
                    WindowStep = (QuestStepContext?)args[0];
                    return null;
                case nameof(IQuestWindows.IsBusyAsync):
                    return Task.FromResult(WindowBusy);
                default:
                    return Refusal;
            }
        }

        private object? Work(string method, object?[] args)
        {
            switch (method)
            {
                case nameof(IQuestWork.GatherAsync):
                    var item = (QuestGatherItem)args[0]!;
                    var point = ((QuestGatheringPoint?)args[1])?.Id ?? 0;
                    Log.Add($"gather {item.ItemId} {point} {args[2]}");
                    return Task.FromResult(OnGather(item, point, (uint)args[2]!));
                case nameof(IQuestWork.FishAsync):
                    Log.Add($"fish {((QuestGatherItem)args[0]!).ItemId}");
                    return OnFish((QuestGatherItem)args[0]!, (CancellationToken)args[1]!);
                case nameof(IQuestWork.CraftAsync):
                    Log.Add($"craft {args[0]} {args[1]} {((bool)args[2]! ? "hq" : "nq")}");
                    return Task.FromResult(OnCraft((uint)args[0]!, (int)args[1]!, (bool)args[2]!));
                default:
                    return null;
            }
        }

        private object? Names(string method, object?[] args)
        {
            var name = (string)args[0]!;
            return method switch
            {
                nameof(IQuestNameResolver.Aetheryte) => AetheryteNames.TryGetValue(name, out var row) ? row : null,
                nameof(IQuestNameResolver.AethernetShard) => ShardNames.TryGetValue(name, out var shard) ? shard.Row : null,
                nameof(IQuestNameResolver.AethernetTerritory) => ShardNames.TryGetValue(name, out var place) ? place.Territory : null,
                nameof(IQuestNameResolver.Action) => ActionNames.TryGetValue(name, out var action) ? action : null,
                nameof(IQuestNameResolver.ClassJobs) => JobNames.GetValueOrDefault(name) ?? [],
                _ => null,
            };
        }
    }
}
