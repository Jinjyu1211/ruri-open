using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Interactions;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestInteractionTests
{
    private const uint Npc = 1000;

    private static QuestStep Step(QuestStepType type) => new() { Type = type, Territory = 100, Target = Npc };

    private static IReadOnlyList<QuestVariableFlag?> Flags(byte value) => [null, null, null, null, null, QuestVariableFlag.FromByte(value)];

    private static void Is(QuestStepOutcome outcome, QuestStepResult result) =>
        Assert.True(outcome == result.Outcome, $"{result.Outcome}: {result.Detail}");

    // Order --------------------------------------------------------------------------------------

    [Fact]
    public void HandlersKeepTheFixedOrder()
    {
        var handlers = new QuestStepFake().Handlers();
        Assert.Equal(handlers.Select(static handler => handler.Order).OrderBy(static order => order), handlers.Select(static handler => handler.Order));
        Assert.Equal([170, 270], Orders(handlers, Step(QuestStepType.CompleteQuest) with { NextQuestId = 5 }));

        // An emote, a line or an item takes the place of the talk.
        Assert.Equal([240], Orders(handlers, Step(QuestStepType.AcceptQuest) with { Emote = "bow" }));
        Assert.Equal([300], Orders(handlers, Step(QuestStepType.CompleteQuest) with { ChatMessage = new QuestChatMessage("K") }));
        Assert.Equal([310], Orders(handlers, Step(QuestStepType.CompleteQuest) with { ItemId = 7 }));
        Assert.Equal([100, 160, 235, 270, 380], Orders(handlers, Step(QuestStepType.SinglePlayerDuty)));
        Assert.Equal([100, 220], Orders(handlers, Step(QuestStepType.Combat)));
        Assert.Equal([100, 160, 230], Orders(handlers, Step(QuestStepType.Duty)));
    }

    private static int[] Orders(IReadOnlyList<IQuestStepHandler> handlers, QuestStep step)
    {
        var context = new QuestStepFake().Context(step);
        return handlers.Where(handler => handler.Handles(context)).Select(static handler => handler.Order).ToArray();
    }

    // Interact -----------------------------------------------------------------------------------

    [Fact]
    public async Task Interact_TalkCountsAndIsWaitedFor()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, icon: 71000);
        fake.OnInteract = _ =>
        {
            fake.After(0.5, () => fake.State |= QuestPlayerState.Occupied);
            fake.After(6, () => fake.State &= ~QuestPlayerState.Occupied);
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact)));
        Assert.Single(fake.Interacted);
        Assert.True(fake.Seconds >= 6);
    }

    [Fact]
    public async Task Interact_WaitsForTheMarkerAMoment()
    {
        // It comes late.
        var fake = new QuestStepFake();
        fake.Add(Npc);
        fake.After(5, () => fake.Add(Npc, icon: 71000));
        fake.OnInteract = _ =>
        {
            Assert.True(fake.Seconds >= 5);
            fake.Talk();
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact)));

        // It never comes: the talk is tried all the same.
        fake = new QuestStepFake();
        fake.Add(Npc);
        fake.TalkOnInteract();
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact)));
        Assert.InRange(fake.Seconds, 8, 15);

        // Nothing at all: soon over (45 to 70 s went by here on 2026-11-24).
        fake = new QuestStepFake();
        fake.Add(Npc);
        var refused = await fake.RunAsync(Step(QuestStepType.Interact));
        Is(QuestStepOutcome.Failed, refused);
        Assert.Contains("任务标记", refused.Detail);
        Assert.InRange(fake.Interacted.Count, 1, 2);
        Assert.InRange(fake.Seconds, 8, 20);

        // The quest moved on meanwhile.
        fake = new QuestStepFake();
        fake.Add(Npc);
        fake.After(2, () => fake.Sequence = 2);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact)));
        Assert.Empty(fake.Interacted);

        Assert.True(InteractStepHandler.SkipsMarker(fake.Context(Step(QuestStepType.Interact) with { TargetTerritory = 5 })));
        Assert.True(InteractStepHandler.SkipsMarker(fake.Context(Step(QuestStepType.Interact) with { Target = 1052475 })));
        Assert.True(InteractStepHandler.SkipsMarker(fake.Context(
            Step(QuestStepType.Interact) with { SkipConditions = new() { StepIf = new() { Never = true } } })));
        Assert.False(InteractStepHandler.SkipsMarker(fake.Context(Step(QuestStepType.Interact))));
    }

    [Fact]
    public async Task Interact_WindowNobodyAnswersEndsTheTalk()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, icon: 1);
        fake.OnInteract = _ =>
        {
            fake.State |= QuestPlayerState.Occupied;
            fake.LastRefusal = "窗口 JournalResult 点了 4 次没有反应";
            return true;
        };
        var refused = await fake.RunAsync(Step(QuestStepType.Interact));
        Is(QuestStepOutcome.Failed, refused);
        Assert.Contains("JournalResult", refused.Detail);
        Assert.InRange(fake.Seconds, 20, 40);

        // Open before the step: it keeps the player from talking at all.
        fake = new QuestStepFake { State = QuestPlayerState.Occupied, LastRefusal = "没有对应的选项" };
        fake.Add(Npc, icon: 1);
        Is(QuestStepOutcome.Failed, await fake.RunAsync(Step(QuestStepType.Interact)));
        Assert.InRange(fake.Seconds, 20, 40);
        Assert.Empty(fake.Interacted);
    }

    [Fact]
    public async Task Interact_MissingOrUntargetableObjects()
    {
        var fake = new QuestStepFake();
        Is(QuestStepOutcome.Skipped, await fake.RunAsync(Step(QuestStepType.Interact)));

        // It may still be loading.
        fake = new QuestStepFake();
        fake.After(4, () => fake.Add(Npc, icon: 1));
        fake.TalkOnInteract();
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact)));

        fake = new QuestStepFake();
        fake.Add(Npc, targetable: false);
        Is(QuestStepOutcome.Skipped, await fake.RunAsync(
            Step(QuestStepType.Interact) with { SkipConditions = new() { StepIf = new() { NotTargetable = true } } }));
        Is(QuestStepOutcome.Failed, await fake.RunAsync(Step(QuestStepType.Interact)));
    }

    [Fact]
    public async Task Interact_RepeatsUntilTheFlagsMatch()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, QuestObjectKind.EventObject);
        fake.OnInteract = _ =>
        {
            if (fake.Interacted.Count == 3)
                fake.Variables = [0, 0, 0, 0, 0, 0x80];
            else
                fake.Talk();
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact) with { CompletionFlags = Flags(0x80) }));
        Assert.Equal(3, fake.Interacted.Count);

        // Never endless.
        fake = new QuestStepFake();
        fake.Add(Npc, QuestObjectKind.EventObject);
        fake.TalkOnInteract();
        Is(QuestStepOutcome.Failed, await fake.RunAsync(Step(QuestStepType.Interact) with { CompletionFlags = Flags(0x80) }));
        Assert.InRange(fake.Interacted.Count, 2, 12);
    }

    [Fact]
    public async Task Interact_PickUpWaitsForTheItem()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, QuestObjectKind.EventObject);
        fake.OnInteract = _ =>
        {
            fake.Stock[55] = 1;
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact) with { PickUpItemId = 55 }));
    }

    [Fact]
    public async Task Interact_InterruptedCastIsFoughtOffAndRetried()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, QuestObjectKind.EventObject);
        fake.OnInteract = _ =>
        {
            fake.State |= QuestPlayerState.Casting;
            fake.Progress = new(1, 0, 0.4f, 2);
            fake.After(1, () =>
            {
                fake.State = (fake.State & ~QuestPlayerState.Casting) | QuestPlayerState.InCombat;
                fake.Progress = new(1, 0, 0, 2);
            });
            return true;
        };
        Is(QuestStepOutcome.Retry, await fake.RunAsync(Step(QuestStepType.Interact)));
        Assert.Equal(1, fake.FoughtOff);
    }

    [Fact]
    public async Task Interact_InterruptedWithoutAFightIsTriedAgain()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, QuestObjectKind.EventObject);
        fake.OnInteract = _ =>
        {
            var last = fake.Interacted.Count == 2;
            fake.State |= QuestPlayerState.Casting;
            fake.After(1, () =>
            {
                fake.State &= ~QuestPlayerState.Casting;
                fake.Progress = last ? new(2, 2, 2, 2) : new(1, 0, 0, 2);
            });
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact)));
        Assert.Equal(2, fake.Interacted.Count);
        Assert.Equal(0, fake.FoughtOff);
    }

    [Fact]
    public async Task Interact_GoesBackToTheAcceptedClass()
    {
        var fake = new QuestStepFake { Job = 19, AcceptedJob = 21 };
        fake.Add(Npc, icon: 1);
        fake.TalkOnInteract();
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact)));
        Assert.Equal(21u, fake.Job);
        fake = new QuestStepFake { Job = 19, AcceptedJob = 21, Settings = new() { KeepAcceptedClass = false } };
        fake.Add(Npc, icon: 1);
        fake.TalkOnInteract();
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Interact)));
        Assert.Equal(19u, fake.Job);
    }

    [Fact]
    public async Task TaxiStand_LevelAndUnlock()
    {
        var step = Step(QuestStepType.UnlockTaxiStand) with { TaxiStandId = 9 };
        Is(QuestStepOutcome.Skipped, await new QuestStepFake { Level = 9 }.RunAsync(step));
        var fake = new QuestStepFake();
        fake.Add(Npc, icon: 1);
        fake.OnInteract = _ =>
        {
            fake.Talk();
            fake.After(1.9, () => fake.TaxiStands.Add(9));
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Single(fake.Interacted);
    }

    [Theory]
    [InlineData(1, 0, 0.4f, true, true, QuestActionVerdict.Running)]
    [InlineData(1, 1, 2f, true, false, QuestActionVerdict.Completed)]
    [InlineData(1, 0, 0f, true, false, QuestActionVerdict.Interrupted)]
    [InlineData(0, 0, 2f, false, false, QuestActionVerdict.Nothing)]
    [InlineData(1, 1, 0f, false, false, QuestActionVerdict.Completed)]
    [InlineData(0, 0, 2f, true, false, QuestActionVerdict.Completed)]
    public void ActionProgressIsJudgedFromSnapshots(int used, int handled, float elapsed, bool castSeen, bool casting, QuestActionVerdict verdict) =>
        Assert.Equal(verdict, QuestActionProgressRules.Judge(
            new QuestActionProgress(0, 0, 2, 2), new QuestActionProgress((ushort)used, (ushort)handled, elapsed, 2), castSeen, casting));

    // Attuning -----------------------------------------------------------------------------------

    [Fact]
    public async Task Attune_RepeatsUntilUnlocked()
    {
        var fake = new QuestStepFake();
        fake.Names["Base"] = 8;
        fake.Add(8, QuestObjectKind.Aetheryte);
        fake.OnInteract = _ =>
        {
            if (fake.Interacted.Count == 2)
                fake.Attuned.Add(8);
            return fake.Interacted.Count >= 2;
        };
        var step = new QuestStep { Type = QuestStepType.AttuneAetheryte, Territory = 100, Aetheryte = "Base" };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Equal(2, fake.Interacted.Count);
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Equal(2, fake.Interacted.Count);
        Is(QuestStepOutcome.Failed, await fake.RunAsync(step with { Aetheryte = "Nowhere" }));
    }

    [Fact]
    public async Task Attune_CurrentsShardsAndRegistering()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, QuestObjectKind.EventObject);
        fake.OnInteract = _ => fake.Currents.Add(3);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.AttuneAetherCurrent) with { AetherCurrentId = 3 }));

        fake = new QuestStepFake();
        fake.Names["Shard"] = 40;
        fake.Add(40, QuestObjectKind.Aetheryte);
        fake.OnInteract = _ => fake.Attuned.Add(40);
        Is(QuestStepOutcome.Done, await fake.RunAsync(new QuestStep { Type = QuestStepType.AttuneAethernetShard, Territory = 100, AethernetShard = "Shard" }));

        fake = new QuestStepFake { CanRegister = true };
        fake.Names["Base"] = 8;
        fake.Add(8, QuestObjectKind.Aetheryte);
        fake.OnInteract = _ =>
        {
            fake.CanRegister = false;
            return true;
        };
        var register = new QuestStep { Type = QuestStepType.RegisterFreeOrFavoredAetheryte, Territory = 100, Aetheryte = "Base" };
        Is(QuestStepOutcome.Failed, await fake.RunAsync(register));
        fake.Attuned.Add(8);
        Is(QuestStepOutcome.Done, await fake.RunAsync(register));
        Is(QuestStepOutcome.Done, await fake.RunAsync(register));
        Assert.Single(fake.Interacted);
    }

    // Actions ------------------------------------------------------------------------------------

    [Fact]
    public async Task Action_DismountsExceptForMountActions()
    {
        var fake = new QuestStepFake { State = QuestPlayerState.Mounted };
        fake.Add(Npc, QuestObjectKind.Enemy);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Action) with { Action = "Roar" }));
        Assert.True(fake.State.HasFlag(QuestPlayerState.Mounted));
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Action) with { Action = "Esuna" }));
        Assert.False(fake.State.HasFlag(QuestPlayerState.Mounted));
        Assert.Equal([(6293u, false), (7568u, false)], fake.Actions);

        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Action) with { Action = "Duty Action I", Target = null }));
        Assert.Equal((26u, true), fake.Actions[^1]);
        Is(QuestStepOutcome.Failed, await fake.RunAsync(Step(QuestStepType.Action) with { Action = "No Such Thing" }));
    }

    [Fact]
    public async Task Action_WaitsForTargetAndFlags()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, QuestObjectKind.Enemy, targetable: false);
        fake.After(3, () => fake.Add(Npc, QuestObjectKind.Enemy));
        fake.OnAction = _ =>
        {
            if (fake.Actions.Count == 2)
                fake.Variables = [0, 0, 0, 0, 0, 0x40];
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Action) with { Action = "Cure", CompletionFlags = Flags(0x40) }));
        Assert.Equal(2, fake.Actions.Count);

        fake = new QuestStepFake { OnAction = static _ => false };
        fake.Add(Npc, QuestObjectKind.Enemy);
        Is(QuestStepOutcome.Failed, await fake.RunAsync(Step(QuestStepType.Action) with { Action = "Cure" }));
        Assert.InRange(fake.Seconds, 50, 90);
    }

    [Fact]
    public async Task Action_DiagnosisTakesEukrasiaOff()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc);
        fake.Statuses.Add(QuestActions.EukrasiaStatus);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Action) with { Action = "Diagnosis" }));
        Assert.Empty(fake.Statuses);
    }

    [Theory]
    [InlineData("Fuma Shuriken", new uint[] { 2259, 2265 })]
    [InlineData("Raiton", new uint[] { 2259, 2261, 2267 })]
    [InlineData("Katon", new uint[] { 2261, 2259, 2266 })]
    public async Task Action_Ninjutsu(string name, uint[] expected)
    {
        var fake = new QuestStepFake { Adjusted = QuestActions.Ninjutsu };
        fake.Add(Npc, QuestObjectKind.Enemy);
        fake.OnAction = _ =>
        {
            // One mudra makes the shuriken, the second one the wanted ninjutsu.
            fake.Adjusted = fake.Actions.Count == 1 ? QuestActions.FumaShuriken : expected[^1];
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Action) with { Action = name }));
        Assert.Equal(expected, fake.Actions.Select(static action => action.Id));
    }

    [Fact]
    public async Task StatusOff()
    {
        var fake = new QuestStepFake();
        var step = new QuestStep { Type = QuestStepType.StatusOff, Territory = 100, Status = "Hidden" };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        fake.Statuses.Add(614);
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Empty(fake.Statuses);
        fake.Statuses.Add(614);
        fake.StatusStays = true;
        Is(QuestStepOutcome.Failed, await fake.RunAsync(step));
    }

    // Emote and say ------------------------------------------------------------------------------

    [Fact]
    public async Task EmoteAndSay()
    {
        var fake = new QuestStepFake();
        fake.Names["bow"] = 5;
        Is(QuestStepOutcome.Retry, await fake.RunAsync(Step(QuestStepType.Emote) with { Emote = "bow" }));
        fake.Add(Npc);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Emote) with { Emote = "bow" }));
        Assert.Equal([(5u, (uint?)Npc)], fake.Emotes);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Emote) with { Emote = "bow", Target = null }));
        Assert.Equal((5u, (uint?)null), fake.Emotes[^1]);

        var say = Step(QuestStepType.Say) with { ChatMessage = new QuestChatMessage("KEY") };
        Is(QuestStepOutcome.Failed, await fake.RunAsync(say));
        fake.Texts["KEY"] = "你好";
        Is(QuestStepOutcome.Done, await fake.RunAsync(say));
        Assert.Equal(["你好"], fake.Said);
    }

    [Fact]
    public async Task EmoteAndSay_EndWhenTheQuestNoticed()
    {
        var fake = new QuestStepFake();
        fake.Names["bow"] = 5;
        fake.Add(Npc);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Emote) with { Emote = "bow" }));
        Assert.True(fake.Seconds >= 5);

        fake = new QuestStepFake();
        fake.Names["bow"] = 5;
        fake.Add(Npc);
        fake.After(1, () => fake.Variables = [1, 0, 0, 0, 0, 0]);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Emote) with { Emote = "bow" }));
        Assert.True(fake.Seconds < 2);

        fake = new QuestStepFake();
        fake.Add(Npc);
        fake.Texts["KEY"] = "你好";
        fake.After(1.5, () => fake.State |= QuestPlayerState.Occupied);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Say) with { ChatMessage = new QuestChatMessage("KEY") }));
        Assert.True(fake.Seconds < 3);
    }

    // Jump and dive ------------------------------------------------------------------------------

    [Fact]
    public async Task Jump_SingleAndAlreadyThere()
    {
        var fake = new QuestStepFake();
        var step = new QuestStep { Type = QuestStepType.Jump, Territory = 100, JumpDestination = new() { Position = new(10, 0, 0) } };
        fake.OnDirect = () => fake.Position = new(10, 0, 0);
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Equal(1, fake.Jumps);
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Equal(1, fake.Jumps);

        Is(QuestStepOutcome.Retry, await new QuestStepFake().RunAsync(step));
    }

    [Fact]
    public async Task Jump_RepeatedEndsByHeightOrLimit()
    {
        var step = new QuestStep
        {
            Type = QuestStepType.Jump,
            Territory = 100,
            JumpDestination = new() { Position = new(10, 5, 0), Type = QuestJumpType.RepeatedJumps },
        };
        var fake = new QuestStepFake();
        fake.OnJump = () => fake.Position += new Vector3(0, 1.6f, 0);
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Equal(3, fake.Jumps);

        fake = new QuestStepFake();
        Is(QuestStepOutcome.Failed, await fake.RunAsync(step));
        Assert.InRange(fake.Jumps, 10, 51);
    }

    [Fact]
    public async Task Dive_RetriesThenAsks()
    {
        var step = new QuestStep { Type = QuestStepType.Dive, Territory = 100 };
        Is(QuestStepOutcome.NeedsPlayer, await new QuestStepFake().RunAsync(step));
        var fake = new QuestStepFake { State = QuestPlayerState.Swimming };
        fake.OnDive = () =>
        {
            if (fake.Dives == 2)
                fake.State = QuestPlayerState.Diving;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        fake = new QuestStepFake { State = QuestPlayerState.Swimming };
        Is(QuestStepOutcome.NeedsPlayer, await fake.RunAsync(step));
        Assert.Equal(4, fake.Dives);
        Assert.True(fake.Seconds >= 10);
    }

    // Items --------------------------------------------------------------------------------------

    [Fact]
    public async Task UseItem_FourTargets()
    {
        var fake = new QuestStepFake();
        fake.Stock[7] = 3;
        fake.Add(Npc, position: new(3, 0, 0));
        var step = Step(QuestStepType.UseItem) with { ItemId = 7, Position = new(9, 9, 9) };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Is(QuestStepOutcome.Done, await fake.RunAsync(step with { GroundTarget = true }));
        Is(QuestStepOutcome.Done, await fake.RunAsync(step with { GroundTarget = true, Target = null }));
        Is(QuestStepOutcome.Done, await fake.RunAsync(step with { Target = null }));
        (uint Target, Vector3? Ground)[] expected = [(Npc, null), (0, new Vector3(3, 0, 0)), (0, new Vector3(9, 9, 9)), (0, null)];
        Assert.Equal(expected, fake.UsedItems);
    }

    [Fact]
    public async Task UseItem_MissingRefusedAndFlags()
    {
        var step = Step(QuestStepType.UseItem) with { ItemId = 7 };
        var fake = new QuestStepFake();
        Is(QuestStepOutcome.Failed, await fake.RunAsync(step));
        fake.Add(Npc);
        fake.Stock[7] = 1;
        fake.OnUseItem = static () => false;
        Is(QuestStepOutcome.Failed, await fake.RunAsync(step));
        Assert.Equal(6, fake.UsedItems.Count);

        fake = new QuestStepFake();
        fake.Add(Npc);
        fake.Stock[7] = 1;
        fake.OnUseItem = () =>
        {
            fake.After(1, () => fake.Variables = [0, 0, 0, 0, 0, 8]);
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step with { CompletionFlags = Flags(8) }));
        Assert.True(fake.Seconds < 4);

        // Without flags the end of the use is enough.
        fake = new QuestStepFake();
        fake.Add(Npc);
        fake.Stock[7] = 1;
        fake.OnUseItem = () =>
        {
            fake.After(1, () => fake.Progress = new(1, 1, 0, 0));
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.True(fake.Seconds < 2);
    }

    [Fact]
    public async Task UseItem_InterruptedIsFoughtOffAndRetried()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc);
        fake.Stock[7] = 1;
        fake.OnUseItem = () =>
        {
            fake.State |= QuestPlayerState.Casting;
            fake.After(1, () =>
            {
                fake.State = QuestPlayerState.InCombat;
                fake.Progress = new(1, 0, 0, 3);
            });
            return true;
        };
        Is(QuestStepOutcome.Retry, await fake.RunAsync(Step(QuestStepType.UseItem) with { ItemId = 7 }));
        Assert.Equal(1, fake.FoughtOff);
    }

    [Fact]
    public async Task UseItem_VesperBayTicketHasToBeConsumed()
    {
        var fake = new QuestStepFake();
        fake.Stock[UseItemStepHandler.VesperBayTicket] = 2;
        fake.OnUseItem = () =>
        {
            if (fake.UsedItems.Count == 2)
            {
                fake.Stock[UseItemStepHandler.VesperBayTicket] = 1;
                fake.Territory = 140;
            }

            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(
            new QuestStep { Type = QuestStepType.UseItem, Territory = 418, ItemId = UseItemStepHandler.VesperBayTicket, TargetTerritory = 140 }));
        Assert.Equal(2, fake.UsedItems.Count);
        Assert.Equal(1, fake.Directs);
    }

    [Fact]
    public async Task UseItem_WithoutTicketTakesTheFerry()
    {
        var fake = new QuestStepFake { Territory = 418, Position = new(500, 0, 500) };
        fake.Names["Limsa Lominsa"] = 8;
        fake.Names["[Limsa Lominsa] Aetheryte Plaza"] = 8;
        fake.Names["[Limsa Lominsa] Arcanists' Guild"] = 43;
        fake.Attuned.Add(43);
        fake.OnTeleport = _ => fake.Territory = 129;
        fake.After(1, () => fake.Add(1003540));
        fake.OnInteract = _ =>
        {
            fake.Territory = 140;
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(
            new QuestStep { Type = QuestStepType.UseItem, Territory = 418, ItemId = UseItemStepHandler.VesperBayTicket, TargetTerritory = 140 }));
        Assert.Equal([1003540u], fake.Interacted);
        Assert.Equal(1, fake.Aethernets);
    }

    [Fact]
    public async Task PurchaseBuysWhatIsMissing()
    {
        var fake = new QuestStepFake();
        fake.Stock[7] = 1;
        var step = Step(QuestStepType.PurchaseItem) with { ItemId = 7, ItemCount = 3 };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Equal([(Npc, 7u, 2)], fake.Bought);
        fake.Stock[7] = 3;
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Single(fake.Bought);
        fake.Stock[7] = 0;
        fake.BuyRefusal = "没钱";
        Assert.Contains("没钱", (await fake.RunAsync(step)).Detail);
    }

    // Gear ---------------------------------------------------------------------------------------

    [Fact]
    public async Task EquipAndUnequip()
    {
        var fake = new QuestStepFake();
        var equip = new QuestStep { Type = QuestStepType.EquipItem, Territory = 100, ItemId = 50 };
        Is(QuestStepOutcome.Done, await fake.RunAsync(equip));
        Assert.Contains(50u, fake.Worn);
        Is(QuestStepOutcome.Done, await fake.RunAsync(equip with { Type = QuestStepType.UnequipItem }));
        Assert.DoesNotContain(50u, fake.Worn);
        fake.GearStuck = true;
        Is(QuestStepOutcome.Failed, await fake.RunAsync(equip));
    }

    [Theory]
    [InlineData(1u, 0, QuestArmouryPart.MainHand)]
    [InlineData(5u, 4, QuestArmouryPart.Hands)]
    [InlineData(6u, 5, QuestArmouryPart.Waist)]
    [InlineData(7u, 6, QuestArmouryPart.Legs)]
    [InlineData(8u, 7, QuestArmouryPart.Feet)]
    [InlineData(9u, 8, QuestArmouryPart.Ears)]
    [InlineData(11u, 10, QuestArmouryPart.Wrists)]
    [InlineData(12u, 11, QuestArmouryPart.Rings)]
    [InlineData(13u, 0, QuestArmouryPart.MainHand)]
    [InlineData(15u, 3, QuestArmouryPart.Body)]
    [InlineData(17u, 13, QuestArmouryPart.SoulCrystal)]
    public void EquipSlotsAreNotShiftedByTheBelt(uint category, int slot, QuestArmouryPart part)
    {
        var place = QuestEquipSlots.Of(category);
        Assert.NotNull(place);
        Assert.Equal(slot, place.Slots[0]);
        Assert.Equal(part, place.Armoury);
        Assert.Null(QuestEquipSlots.Of(0));
    }

    [Fact]
    public async Task RecommendedGearBeforeFights()
    {
        var fake = new QuestStepFake();
        var combat = Step(QuestStepType.Combat) with { EnemySpawnType = QuestEnemySpawnType.OverworldEnemies };
        Is(QuestStepOutcome.Done, await fake.RunAsync(combat));
        Assert.Equal(1, fake.Recommended);
        fake.State = QuestPlayerState.InCombat;
        Is(QuestStepOutcome.Done, await fake.RunAsync(combat));
        Assert.Equal(1, fake.Recommended);

        fake = new QuestStepFake { Settings = new() { EquipBeforeFights = false } };
        Is(QuestStepOutcome.Done, await fake.RunAsync(combat));
        Assert.Equal(0, fake.Recommended);

        // Gear the quest asks for in this sequence stays.
        fake = new QuestStepFake { Others = [new QuestStep { Type = QuestStepType.EquipItem, Territory = 100 }] };
        Is(QuestStepOutcome.Done, await fake.RunAsync(combat));
        Assert.Equal(0, fake.Recommended);

        fake = new QuestStepFake { Job = 1, AcceptJobs = [1, 19] };
        fake.Stock[4542] = 1;
        fake.OnEquip = _ => fake.Job = 19;
        Is(QuestStepOutcome.Done, await fake.RunAsync(combat));
        Assert.Equal(1, fake.SavedSets);
    }

    // Combat step --------------------------------------------------------------------------------

    [Fact]
    public async Task Combat_WakesEnemiesOnlyWhenSomebodyFights()
    {
        var step = Step(QuestStepType.Combat) with { EnemySpawnType = QuestEnemySpawnType.AfterInteraction };
        var fake = new QuestStepFake { FightRefusal = "没有战斗插件" };
        fake.Add(Npc);
        var refused = await fake.RunAsync(step);
        Is(QuestStepOutcome.NeedsPlayer, refused);
        Assert.Contains("没有战斗插件", refused.Detail);
        Assert.Empty(fake.Interacted);

        fake.FightRefusal = null;
        fake.OnInteract = _ =>
        {
            fake.State |= QuestPlayerState.InCombat;
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Single(fake.Interacted);
        Assert.Equal(1, fake.Fights);

        // Done again in the middle of the fight: the object is left alone.
        Is(QuestStepOutcome.Done, await fake.RunAsync(step));
        Assert.Single(fake.Interacted);
        Assert.Equal(2, fake.Fights);
        Is(QuestStepOutcome.Failed, await fake.RunAsync(step with { EnemySpawnType = null }));
    }

    [Theory]
    [InlineData(QuestEnemySpawnType.AfterItemUse)]
    [InlineData(QuestEnemySpawnType.AfterAction)]
    [InlineData(QuestEnemySpawnType.AfterEmote)]
    [InlineData(QuestEnemySpawnType.AutoOnEnterArea)]
    [InlineData(QuestEnemySpawnType.FinishCombatIfAny)]
    public async Task Combat_OtherWaysToStart(QuestEnemySpawnType spawn)
    {
        var fake = new QuestStepFake();
        fake.Add(Npc);
        fake.Stock[7] = 1;
        fake.Names["bow"] = 5;
        Is(QuestStepOutcome.Done, await fake.RunAsync(
            Step(QuestStepType.Combat) with { EnemySpawnType = spawn, ItemId = 7, Action = "Cure", Emote = "bow" }));
        Assert.Equal(1, fake.Fights);
        Assert.Equal(spawn is QuestEnemySpawnType.AfterItemUse ? 1 : 0, fake.UsedItems.Count);
        Assert.Equal(spawn is QuestEnemySpawnType.AfterAction ? 1 : 0, fake.Actions.Count);
        Assert.Equal(spawn is QuestEnemySpawnType.AfterEmote ? 1 : 0, fake.Emotes.Count);
    }

    // Duties -------------------------------------------------------------------------------------

    private static QuestStep DutyStep(bool enabled = true) =>
        new() { Type = QuestStepType.Duty, Territory = 100, DutyOptions = new() { ContentFinderConditionId = 4, Enabled = enabled } };

    [Fact]
    public async Task Duty_IsHandedOver()
    {
        var fake = new QuestStepFake { CanRunDuty = true };
        fake.Duty = new(4, "溶洞", 1036, 0, 15, false);
        fake.OnStartDuty = () =>
        {
            fake.DutyRunning = true;
            fake.After(30, () => fake.CurrentDuty = 4);
            fake.After(600, () => fake.CurrentDuty = 0);
            fake.After(605, () => fake.DutyRunning = false);
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(DutyStep()));
        Assert.Equal(1, fake.DutyStops);
        Assert.Equal(QuestDutyMode.Regular, fake.DutyMode);
        Assert.Empty(fake.Notified);
    }

    [Fact]
    public async Task Duty_GoesToThePlayer()
    {
        var fake = new QuestStepFake();
        Is(QuestStepOutcome.NeedsPlayer, await fake.RunAsync(DutyStep()));
        fake.Duty = new(4, "溶洞", 1036, 100, 15, false);
        var missing = await fake.RunAsync(DutyStep());
        Is(QuestStepOutcome.NeedsPlayer, missing);
        Assert.Contains("溶洞", missing.Detail);
        Assert.Equal([4u], fake.OpenedFinder);
        Assert.Single(fake.Notified);

        fake.CanRunDuty = true;
        Assert.Contains("装等", (await fake.RunAsync(DutyStep())).Detail);
        Is(QuestStepOutcome.NeedsPlayer, await fake.RunAsync(DutyStep(enabled: false)));
        fake.ItemLevel = 200;

        // The runner gives up before it enters.
        Is(QuestStepOutcome.NeedsPlayer, await fake.RunAsync(DutyStep()));
        Assert.Equal(1, fake.DutyStops);
    }

    [Theory]
    [InlineData(100, 20, 15, false, true, QuestDutyMode.Regular)]
    [InlineData(30, 20, 15, false, true, QuestDutyMode.Support)]
    [InlineData(100, 20, 15, true, true, QuestDutyMode.Support)]
    [InlineData(100, 20, 15, false, false, QuestDutyMode.Support)]
    [InlineData(100, 700, 100, false, true, QuestDutyMode.Regular)]
    public void DutyModes(int level, int itemLevel, int sync, bool trial, bool unrestricted, QuestDutyMode mode) =>
        Assert.Equal(mode, QuestDutyRules.Mode(
            QuestElementId.Quest(1), new QuestDutyInfo(4, "x", 1, 400, sync, trial), level, itemLevel, new() { UnrestrictedDuties = unrestricted }));

    [Fact]
    public void DutyListsAndSpecialQuests()
    {
        var options = new QuestDutyOptions { ContentFinderConditionId = 4, Enabled = false };
        Assert.False(QuestDutyRules.IsAllowed(options, new()));
        Assert.True(QuestDutyRules.IsAllowed(options, new() { AllowedDuties = new HashSet<uint> { 4 } }));
        Assert.False(QuestDutyRules.IsAllowed(options with { Enabled = true }, new() { BlockedDuties = new HashSet<uint> { 4 } }));
        var duty = new QuestDutyInfo(4, "x", 1, 0, 90, false);
        Assert.Equal(QuestDutyMode.Variant, QuestDutyRules.Mode(QuestElementId.Quest(4646), duty, 100, 0, new()));
        Assert.Equal(QuestDutyMode.Regular, QuestDutyRules.Mode(QuestElementId.Quest(358), duty, 10, 0, new()));
    }

    // Solo duties --------------------------------------------------------------------------------

    private static QuestStep SoloStep => Step(QuestStepType.SinglePlayerDuty) with { SinglePlayerDutyOptions = new() { Enabled = true } };

    private static QuestStepFake SoloFake(uint territory = 999)
    {
        var fake = new QuestStepFake { SoloAvailable = true, SoloDuty = new(77, "战斗", territory, 0, 50, false) };
        fake.Add(Npc, icon: 1);
        return fake;
    }

    [Fact]
    public async Task Solo_NothingThatLeadsInsideIsToldSoon()
    {
        var fake = SoloFake();
        fake.Add(Npc, icon: 1);
        fake.TalkOnInteract();
        var refused = await fake.RunAsync(SoloStep);
        Is(QuestStepOutcome.Retry, refused);
        Assert.Contains("没有进入", refused.Detail);
        Assert.True(fake.Seconds < 45, $"{fake.Seconds}");
    }

    [Fact]
    public async Task Solo_PlaysAndLeaves()
    {
        var fake = SoloFake();
        fake.OnInteract = _ =>
        {
            fake.Talk();
            fake.After(5, () => fake.CurrentDuty = 77);
            fake.After(60, () =>
            {
                fake.CurrentDuty = 0;
                fake.Sequence = 2;
            });
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(SoloStep));
        Assert.Equal([QuestSoloDutyAi.Battle], fake.Ais);
        Assert.True(fake.AiOff);
        Assert.Equal(1, fake.PartyLeaves);
    }

    [Fact]
    public async Task Solo_ThePluginWaitsBeforeAnybodyIsTalkedTo()
    {
        var fake = SoloFake();
        uint[] armed = [];
        fake.OnInteract = _ =>
        {
            armed = [.. fake.SoloArmed];
            return false;
        };
        Assert.NotEqual(QuestStepOutcome.Done, (await fake.RunAsync(SoloStep)).Outcome);
        Assert.Equal([77u], armed);
        // The runner does this however the step ended.
        foreach (var handler in fake.Handlers())
        {
            if (handler is IQuestStepCleanup cleanup)
                await cleanup.StepEndedAsync();
        }

        Assert.Empty(fake.SoloArmed);
        Assert.True(fake.AiOff);
    }

    [Fact]
    public async Task Solo_APluginThatGivesUpIsStoppedAndThePlayerGoesOn()
    {
        var fake = SoloFake();
        fake.CurrentDuty = 77;
        var looks = 0;
        fake.SoloPulse = () => ++looks < 5 ? new("MasterPlayer：正在打", null) : new(null, "MasterPlayer 打不下去了：没有响应");
        var result = await fake.RunAsync(SoloStep);
        Is(QuestStepOutcome.NeedsPlayer, result);
        Assert.Contains("没有响应", result.Detail);
        Assert.True(fake.AiOff);
        // The same text is told once.
        Assert.Equal("单人任务「战斗」：MasterPlayer：正在打", Assert.Single(fake.Reports));
    }

    [Fact]
    public async Task Solo_APluginThatPlaysAllOfItGetsNoHelp()
    {
        var fake = SoloFake(676);
        fake.PlaysWholeDuty = true;
        fake.CurrentDuty = 77;
        fake.After(20, () =>
        {
            fake.CurrentDuty = 0;
            fake.Sequence = 2;
        });
        Is(QuestStepOutcome.Done, await fake.RunAsync(SoloStep));
        Assert.Equal([QuestSoloDutyAi.Battle], fake.Ais);
        Assert.Empty(fake.Interacted);
    }

    [Fact]
    public async Task Solo_AStepTheDataDoesNotAllowIsLeftToThePlugins()
    {
        var fake = SoloFake();
        fake.CurrentDuty = 77;
        fake.After(20, () =>
        {
            fake.CurrentDuty = 0;
            fake.Sequence = 2;
        });
        Is(QuestStepOutcome.Done, await fake.RunAsync(SoloStep with { SinglePlayerDutyOptions = null }));

        fake = new QuestStepFake
        {
            SoloAvailable = true, SoloDuty = new(77, "战斗", 999, 0, 50, false), Settings = new() { BlockedDuties = new HashSet<uint> { 77 } },
        };
        Is(QuestStepOutcome.NeedsPlayer, await fake.RunAsync(SoloStep));
        Assert.Empty(fake.SoloArmed);
    }

    [Fact]
    public async Task Solo_FailuresAreRetriedFiveTimes()
    {
        var fake = SoloFake();
        fake.OnInteract = _ =>
        {
            fake.Talk();
            fake.After(5, () => fake.CurrentDuty = 77);
            fake.After(30, () => fake.CurrentDuty = 0);
            return true;
        };
        var handlers = fake.Handlers();
        for (var attempt = 0; attempt < 4; attempt++)
            Is(QuestStepOutcome.Retry, await fake.RunAsync(SoloStep, handlers));
        Is(QuestStepOutcome.NeedsPlayer, await fake.RunAsync(SoloStep, handlers));
    }

    [Fact]
    public async Task Solo_WithoutBossModNobodyIsTalkedTo()
    {
        var fake = SoloFake();
        fake.SoloAvailable = false;
        var refused = await fake.RunAsync(SoloStep);
        Is(QuestStepOutcome.NeedsPlayer, refused);
        Assert.Contains("战斗", refused.Detail);
        Assert.Empty(fake.Interacted);
        Assert.Single(fake.Notified);
    }

    [Fact]
    public async Task Solo_StartedInsideSkipsTheWayIn()
    {
        var fake = SoloFake();
        fake.CurrentDuty = 77;
        fake.After(20, () =>
        {
            fake.CurrentDuty = 0;
            fake.Sequence = 2;
        });
        Is(QuestStepOutcome.Done, await fake.RunAsync(SoloStep));
        Assert.Empty(fake.Interacted);
    }

    [Fact]
    public async Task Solo_ScriptWaitsForConditions()
    {
        var fake = SoloFake(1052);
        fake.CurrentDuty = 77;
        fake.Add(14643, QuestObjectKind.Enemy);
        fake.After(30, () => fake.SoloConditions.Add(QuestSoloDutyCondition.Unconscious));
        fake.After(50, () => fake.SoloConditions.Clear());
        fake.After(100, () =>
        {
            fake.CurrentDuty = 0;
            fake.Sequence = 2;
        });
        Is(QuestStepOutcome.Done, await fake.RunAsync(SoloStep));
        Assert.Equal([QuestSoloDutyAi.Battle, QuestSoloDutyAi.Battle], fake.Ais);
        Assert.Equal(1, fake.SoloPauses);
        Assert.Equal(14643u, fake.Target);
    }

    [Fact]
    public void Solo_ScriptsAreData()
    {
        foreach (var territory in new uint[] { 1052, 665, 688, 1298, 701, 676, 1244, 1246, 261 })
            Assert.True(SoloDutyScripts.Of(territory).Count > 0);
        Assert.Equal(new SoloDutyAction.Ai(QuestSoloDutyAi.Battle), Assert.Single(SoloDutyScripts.Of(1235)));
        Assert.Equal(new SoloDutyAction.Ai(QuestSoloDutyAi.Movement), Assert.Single(SoloDutyScripts.Of(1298)));
        Assert.Equal(7, SoloDutyScripts.Of(1246).OfType<SoloDutyAction.Move>().Count());
        Assert.Equal(6, SoloDutyScripts.Of(676).OfType<SoloDutyAction.Interact>().Count());
        Assert.Equal(9, SoloDutyScripts.Of(261).OfType<SoloDutyAction.UseAction>().Count());
        Assert.Equal((1045u, 1298u), SoloDutyScripts.Fixed(QuestElementId.Quest(5325)));
    }

    // Next quest and notification ----------------------------------------------------------------

    [Fact]
    public async Task NextQuestIsOnlyHandedOn()
    {
        var fake = new QuestStepFake();
        fake.Add(Npc, icon: 1);
        fake.TalkOnInteract();
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.CompleteQuest) with { NextQuestId = 4602 }));
        Assert.Equal([QuestElementId.Quest(4602)], fake.Next);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.CompleteQuest) with { NextQuestId = 4601 }));
        Assert.Single(fake.Next);
    }

    [Fact]
    public async Task SnipeIsOffByDefault()
    {
        var fake = new QuestStepFake { CanSnipe = true };
        fake.Add(Npc, icon: 1);
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Snipe)));
        Assert.Empty(fake.Interacted);
        Assert.Single(fake.Notified);
    }

    [Fact]
    public async Task SnipeIsArmedOnlyForTheInteraction()
    {
        var fake = new QuestStepFake { AutoSnipe = true, CanSnipe = true };
        fake.Add(Npc, icon: 1);
        var armed = false;
        fake.OnInteract = _ =>
        {
            armed = fake.SnipeArmed;
            fake.Talk();
            fake.After(3, () => fake.Sequence++);
            return true;
        };
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Snipe)));
        Assert.True(armed);
        Assert.False(fake.SnipeArmed);
        Assert.Empty(fake.Notified);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SnipeWithoutEffectIsLeftToThePlayer(bool canSnipe)
    {
        var fake = new QuestStepFake { AutoSnipe = true, CanSnipe = canSnipe };
        fake.Add(Npc, icon: 1);
        fake.TalkOnInteract();
        Is(QuestStepOutcome.Done, await fake.RunAsync(Step(QuestStepType.Snipe)));
        Assert.Equal(canSnipe ? 1 : 0, fake.Interacted.Count);
        Assert.False(fake.SnipeArmed);
        Assert.Single(fake.Notified);
    }

    [Fact]
    public async Task ManualStepsNotify()
    {
        var fake = new QuestStepFake();
        foreach (var type in new[] { QuestStepType.Instruction, QuestStepType.WaitForManualProgress, QuestStepType.Snipe })
            Is(QuestStepOutcome.Done, await fake.RunAsync(Step(type)));
        Assert.Equal(3, fake.Notified.Count);
    }
}
