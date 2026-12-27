using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Travel;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>City trips outside of quests, made by the quest engine's own parts.</summary>
public sealed class CityTravel(
    Func<CancellationToken, Task<IQuestGame>> game,
    Func<IQuestTravel> travel,
    IQuestNameResolver names,
    Action<string> report,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : ICityTravel
{
    public async Task<CityRoute?> PlanAsync(uint territory, Vector3? destination, CancellationToken cancellationToken)
    {
        if (territory == 0)
            return null;
        var context = await ContextAsync(territory, destination, cancellationToken).ConfigureAwait(false);
        return await QuestCityWays.PlanAsync(
            context, territory, destination, true, CityTravelPlanner.TaskGain, false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RideAsync(CityRoute route, Vector3? destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route is not { From: { } from, To: { } to })
            return false;
        report($"坐城内以太网去{to.Name}");
        var context = await ContextAsync(to.Territory, destination, cancellationToken).ConfigureAwait(false);
        return await QuestCityWays.RideAsync(context, from, to, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ShortenAsync(Vector3 destination, CancellationToken cancellationToken)
    {
        var context = await ContextAsync(0, destination, cancellationToken).ConfigureAwait(false);
        return await QuestCityWays.ShortenAsync(context, destination, CityTravelPlanner.TaskGain, false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<QuestStepContext> ContextAsync(uint territory, Vector3? destination, CancellationToken ct)
    {
        var step = new QuestStep { Type = QuestStepType.WalkTo, Territory = territory, Position = destination };
        return new QuestStepContext
        {
            Quest = default,
            QuestName = string.Empty,
            Sequence = 0,
            StepIndex = 0,
            Step = step,
            SequenceSteps = [step],
            Game = await game(ct).ConfigureAwait(false),
            Travel = travel(),
            Windows = NoWindows.Instance,
            Work = NoWork.Instance,
            Names = names,
            Options = new QuestEngineOptions(),
            Report = report,
            Delay = delay ?? Task.Delay,
            Now = static () => DateTimeOffset.UtcNow,
        };
    }

    private sealed class NoWindows : IQuestWindows
    {
        public static readonly NoWindows Instance = new();

        public string? LastRefusal => null;

        public void SetStep(QuestStepContext? context)
        {
        }

        public Task<bool> IsBusyAsync(CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class NoWork : IQuestWork
    {
        public static readonly NoWork Instance = new();

        private static readonly Task<string?> None = Task.FromResult<string?>("这里只走路");

        public Task<string?> CraftAsync(uint itemId, int count, bool highQuality, CancellationToken ct) => None;

        public Task<string?> GatherAsync(QuestGatherItem item, QuestGatheringPoint? point, uint classJob, CancellationToken ct) => None;

        public Task<string?> FishAsync(QuestGatherItem item, CancellationToken ct) => None;

        public Task<string?> BuyAsync(uint shopNpc, uint itemId, int count, QuestPurchaseMenu? menu, CancellationToken ct) => None;

        public Task<string?> FightAsync(QuestStepContext context, CancellationToken ct) => None;
    }
}
