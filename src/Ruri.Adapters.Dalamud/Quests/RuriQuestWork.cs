using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Work;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Ruri's engines, wired in by the plugin. A missing one refuses the work with a reason.</summary>
public sealed record QuestWorkEngines
{
    /// <summary>Item, count, high quality; null on success.</summary>
    public Func<uint, int, bool, CancellationToken, Task<string?>>? Craft { get; init; }

    /// <summary>Ordinary items and collectables by item (travels on its own); item with the count still missing, class.</summary>
    public Func<QuestGatherItem, uint, CancellationToken, Task<string?>>? GatherItem { get; init; }

    public Func<QuestGatherItem, CancellationToken, Task<string?>>? Fish { get; init; }

    /// <summary>Talks to the shop's npc; the quest windows pick the menu entry, buy and close the shop.</summary>
    public Func<uint, CancellationToken, Task<string?>>? OpenShop { get; init; }

    public Func<QuestStepContext, CancellationToken, Task<string?>>? Fight { get; init; }
}

/// <summary>
/// Quest work by ruri's engines. Key items, and whatever the item engine cannot get, are gathered at the nodes of
/// the point's own data. Pending Manual Validation.
/// </summary>
public sealed class RuriQuestWork : IQuestWork
{
    private const uint FirstKeyItem = 2_000_000;

    /// <summary>The window waits for the swing itself (<see cref="FieldNodeWindow"/>); this is only the item coming in.</summary>
    private static readonly QuestNodeLimits NodeLimits = new() { Swing = TimeSpan.FromMilliseconds(400) };

    private static readonly TimeSpan PurchaseLimit = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan PurchasePoll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RefusalLimit = TimeSpan.FromSeconds(4);

    private readonly IQuestGame _game;
    private readonly IQuestTravel _travel;
    private readonly IQuestNodeWindow _window;
    private readonly QuestWorkEngines _engines;
    private readonly Action<string> _report;
    private readonly Func<uint, string> _itemName;
    private readonly Func<string?>? _refusal;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <param name="refusal">Why the quest windows do not answer an open window; null = nothing is refused.</param>
    public RuriQuestWork(
        IQuestGame game, IQuestTravel travel, IQuestNodeWindow window, QuestWorkEngines engines, Action<string> report, Func<uint, string> itemName,
        Func<string?>? refusal = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _refusal = refusal;
        _delay = delay ?? Task.Delay;
        _game = game ?? throw new ArgumentNullException(nameof(game));
        _travel = travel ?? throw new ArgumentNullException(nameof(travel));
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _itemName = itemName ?? throw new ArgumentNullException(nameof(itemName));
    }

    public Task<string?> CraftAsync(uint itemId, int count, bool highQuality, CancellationToken ct)
        => _engines.Craft?.Invoke(itemId, count, highQuality, ct) ?? Missing("制作");

    public async Task<string?> GatherAsync(QuestGatherItem item, QuestGatheringPoint? point, uint classJob, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        var missing = item.ItemCount - await OwnedAsync(item, ct).ConfigureAwait(false);
        if (missing <= 0)
            return null;
        if (!await _game.SwitchJobAsync(classJob, ct).ConfigureAwait(false))
            return "没能换成采集职业";
        // Collectables need the engine's own rotation, key items are not in its data.
        var collectable = item.Collectability is > 0;
        string? engineReason = null;
        if (item.ItemId < FirstKeyItem && _engines.GatherItem is { } engine)
        {
            engineReason = await engine(item with { ItemCount = missing }, classJob, ct).ConfigureAwait(false);
            if (engineReason is null || collectable)
                return engineReason;
        }

        if (collectable)
            return await Missing("收藏品采集").ConfigureAwait(false);
        if (point is null)
            return engineReason ?? "没有这件物品的采集点数据";
        var nodes = new QuestNodeGatherer(_game, _travel, _window, _report, id => $"「{_itemName(id)}」", NodeLimits);
        return await nodes.GatherAsync(item, point, ct).ConfigureAwait(false);
    }

    private async Task<int> OwnedAsync(QuestGatherItem item, CancellationToken ct)
        => item.Collectability is { } collectability and > 0
            ? await _game.CollectableStockAsync(item.ItemId, collectability, ct).ConfigureAwait(false)
            : (await _game.ItemStockAsync(item.ItemId, ct).ConfigureAwait(false)).Total;

    public Task<string?> FishAsync(QuestGatherItem item, CancellationToken ct)
        => _engines.Fish?.Invoke(item, ct) ?? Missing("钓鱼");

    /// <summary>Opens the shop and waits for the goods, wherever the game puts them (gear goes to the armoury).</summary>
    public async Task<string?> BuyAsync(uint shopNpc, uint itemId, int count, QuestPurchaseMenu? menu, CancellationToken ct)
    {
        if (_engines.OpenShop is not { } open)
            return await Missing("购买").ConfigureAwait(false);
        var wanted = (await _game.ItemStockAsync(itemId, ct).ConfigureAwait(false)).Total + count;
        if (await open(shopNpc, ct).ConfigureAwait(false) is { } why)
            return why;
        string? refusal = null;
        var refused = TimeSpan.Zero;
        for (var waited = TimeSpan.Zero; waited < PurchaseLimit; waited += PurchasePoll)
        {
            await _delay(PurchasePoll, ct).ConfigureAwait(false);
            if ((await _game.ItemStockAsync(itemId, ct).ConfigureAwait(false)).Total >= wanted)
                return null;
            // What the windows refuse for a while (no gil, not for sale) does not change by waiting.
            var now = _refusal?.Invoke();
            refused = now is not null && now == refusal ? refused + PurchasePoll : TimeSpan.Zero;
            refusal = now;
            if (refused >= RefusalLimit)
                return refusal;
        }

        return $"没买到「{_itemName(itemId)}」";
    }

    public Task<string?> FightAsync(QuestStepContext context, CancellationToken ct)
        => _engines.Fight?.Invoke(context, ct) ?? Missing("战斗");

    private static Task<string?> Missing(string what) => Task.FromResult<string?>($"{what}还没有接好，这一步要你自己做");
}
