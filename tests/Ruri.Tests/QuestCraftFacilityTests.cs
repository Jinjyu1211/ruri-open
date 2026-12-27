using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestCraftFacilityTests
{
    private const uint Status = 549;

    private const string Json = """
        {"quests":{"1487":{"nameEn":"T","group":"g","questSequence":[
          {"sequence":2,"steps":[{"type":"Interact","territory":154,"target":1009218,"position":[1,2,3]}]},
          {"sequence":3,"steps":[{"type":"EquipItem","territory":154,"itemId":8568},{"type":"Craft","territory":154,"itemId":8129,"itemCount":1}]}]}}}
        """;

    private static readonly QuestPathLibrary Library = QuestPathLibrary.Load(
        new MemoryStream(Encoding.UTF8.GetBytes(Json)), new MemoryStream(Encoding.UTF8.GetBytes("""{"gatheringPoints":{}}""")));

    [Fact]
    public async Task WithoutTheStatusTheLastNpcIsVisitedAgain()
    {
        var run = new Run(hasStatus: false);
        var result = await run.CraftAsync();
        Assert.Equal(QuestStepOutcome.Done, result.Outcome);
        Assert.Equal([1009218u], run.Talked);
        Assert.Equal(QuestStepType.Craft, run.LastStep);
    }

    [Fact]
    public async Task WithTheStatusOrWithoutARequirementNothingIsDone()
    {
        var active = new Run(hasStatus: true);
        Assert.Equal(QuestStepOutcome.Done, (await active.CraftAsync()).Outcome);
        Assert.Empty(active.Talked);

        var plain = new Run(hasStatus: false, required: 0);
        Assert.Equal(QuestStepOutcome.Done, (await plain.CraftAsync()).Outcome);
        Assert.Empty(plain.Talked);
    }

    [Fact]
    public async Task ATalkThatDoesNotHelpFailsWithAReason()
    {
        var run = new Run(hasStatus: false, gives: false);
        var result = await run.CraftAsync();
        Assert.Equal(QuestStepOutcome.Failed, result.Outcome);
        Assert.Contains("制作设施", result.Detail);
    }

    private sealed class Run
    {
        private readonly uint _required;
        private readonly bool _gives;
        private bool _hasStatus;
        private DateTimeOffset _now = new(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);

        public Run(bool hasStatus, uint required = Status, bool gives = true)
        {
            _hasStatus = hasStatus;
            _required = required;
            _gives = gives;
        }

        public List<uint> Talked { get; } = [];

        public QuestStepType? LastStep { get; private set; }

        public Task<QuestStepResult> CraftAsync()
        {
            var handlers = new IQuestStepHandler[] { new Talk(this) };
            var steps = Library.StepsOf(QuestElementId.Quest(1487), 3);
            var context = new QuestStepContext
            {
                Quest = QuestElementId.Quest(1487),
                QuestName = "T",
                Sequence = 3,
                StepIndex = 1,
                Step = steps[1],
                SequenceSteps = steps,
                Game = QuestRunnerTests.DefaultProxy<IQuestGame>.Create((method, _) => method switch
                {
                    nameof(IQuestGame.HasStatusAsync) => Task.FromResult(_hasStatus),
                    nameof(IQuestGame.ItemStockAsync) => Task.FromResult(new QuestItemStock(0)),
                    _ => null,
                }),
                Travel = QuestRunnerTests.DefaultProxy<IQuestTravel>.Create(static (_, _) => null),
                Windows = QuestRunnerTests.DefaultProxy<IQuestWindows>.Create((method, args) =>
                {
                    if (method == nameof(IQuestWindows.SetStep))
                        LastStep = ((QuestStepContext?)args[0])?.Step.Type;
                    return null;
                }),
                Work = QuestRunnerTests.DefaultProxy<IQuestWork>.Create(static (_, _) => null),
                Names = QuestRunnerTests.DefaultProxy<IQuestNameResolver>.Create(static (_, _) => null),
                Options = new QuestEngineOptions(),
                Report = static _ => { },
                Delay = (span, _) =>
                {
                    _now += span;
                    return Task.CompletedTask;
                },
                Now = () => _now,
            };
            return new QuestCraftFacilityHandler(Library, () => handlers, _ => _required).RunAsync(context, CancellationToken.None);
        }

        private sealed class Talk(Run run) : IQuestStepHandler
        {
            public int Order => 270;

            public bool Handles(QuestStepContext context) => context.Step.Type == QuestStepType.Interact;

            public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
            {
                run.Talked.Add(context.Step.Target!.Value);
                run._hasStatus = run._gives;
                return Task.FromResult(QuestStepResult.Done);
            }
        }
    }
}
