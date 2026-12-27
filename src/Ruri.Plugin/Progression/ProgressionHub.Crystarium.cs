using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Dailies;
using Ruri.Core.Progression;
using Ruri.Core.Quests;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 水晶都 中庸工艺馆交易: makes (HQ) or gathers what a department asks for, hands it in six slots at a time and so
/// raises the contribution rank that opens its story quests. Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    private const uint QuestRowOffset = 0x10000;
    private const int CrystariumFillAttempts = 2;
    private const int CrystariumRewardSlots = 2;

    private IReadOnlyList<CrystariumFacet>? _crystariumFacets;
    private readonly Dictionary<int, CrystariumWindow> _crystariumSeen = [];

    private CrystariumDriver Crystarium => _game.Crystarium;

    private IReadOnlyList<CrystariumFacet> CrystariumFacets => _crystariumFacets ??= CrystariumCatalogBuilder.Facets(_data.Excel);

    private CrystariumFacet? CrystariumFacetOf(uint job) => CrystariumFacets.FirstOrDefault(facet => facet.Jobs.Contains(job));

    private sealed record CrystariumState(IReadOnlySet<ushort> Open, IReadOnlySet<ushort> Completed, int Level);

    private async Task<CrystariumState> ReadCrystariumAsync(uint job, CancellationToken cancellationToken)
    {
        var open = await Crystarium.ReadOpenStoriesAsync(cancellationToken).ConfigureAwait(false)
                   ?? throw new ProgressionException("读不到中庸工艺馆的任务进度。");
        var ids = Enumerable.Range(0, CrystariumDeliveries.FacetNames.Count).SelectMany(CrystariumDeliveries.Stories)
            .Select(static story => story.Quest).Append(CrystariumDeliveries.UnlockQuest).Select(static id => id + QuestRowOffset).ToArray();
        var completed = (await _game.ReadCompletedQuestsAsync(ids, cancellationToken).ConfigureAwait(false))
            .Select(static id => (ushort)(id - QuestRowOffset)).ToHashSet();
        var level = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);
        _log.Information($"[Crystarium] Open stories: {string.Join(",", open.Order())}; completed: {string.Join(",", completed.Order())}.");
        return new CrystariumState(open, completed, level);
    }

    /// <summary>Why a trade quest is not given yet (rank of a Crystarium department); null = nothing known against it.</summary>
    private async Task<string?> WhyTradeQuestNotOfferedAsync(uint questId, CancellationToken cancellationToken)
    {
        if (questId < QuestRowOffset || CrystariumDeliveries.StoryOf(questId - QuestRowOffset) is null
            || await Journal.IsQuestAcceptedAsync(questId, cancellationToken).ConfigureAwait(false))
            return null;
        return await Crystarium.ReadOpenStoriesAsync(cancellationToken).ConfigureAwait(false) is { } open
            ? CrystariumDeliveries.WhyNotOffered(questId - QuestRowOffset, open)
            : null;
    }

    /// <summary>Read-only: rank, what each rank asks for and what it pays. Empty when the job has no department.</summary>
    private async Task<IReadOnlyList<string>> DescribeCrystariumAsync(uint job, CancellationToken cancellationToken)
    {
        if (CrystariumFacetOf(job) is not { } facet)
            return [];
        var state = await ReadCrystariumAsync(job, cancellationToken).ConfigureAwait(false);
        if (!state.Completed.Contains(CrystariumDeliveries.UnlockQuest))
            return [];
        var seen = _crystariumSeen.GetValueOrDefault(facet.Index);
        var standing = CrystariumDeliveries.Standing(facet.Index, state.Open, state.Completed, seen);
        var next = CrystariumDeliveries.Next(facet, state.Open, state.Completed, state.Level, seen);
        var lines = new List<string>
        {
            $"中庸工艺馆「{facet.Name}」（{facet.NpcName}）：{CrystariumDeliveries.Text(standing)}；接下来"
            + next.Move switch
            {
                CrystariumMove.Done => "没有要交的",
                CrystariumMove.Deliver => "交纳物品",
                CrystariumMove.Story => $"做剧情任务「{QuestNameOf(next.Quest + QuestRowOffset)}」",
                _ => $"还不行：{next.Why}",
            },
        };
        foreach (var request in facet.Requests.Where(request => standing.MaxRank < CrystariumDeliveries.LastRank && request.Rank >= standing.MinRank))
        {
            var owned = await BagCountAsync(request.ItemId, cancellationToken).ConfigureAwait(false);
            lines.Add($"  {request.Rank} 级（要 {request.Level} 级）：{ItemName(request.ItemId)}×{request.Quantity * CrystariumDeliveries.SlotsPerRank}"
                      + $"（背包有 {owned}），交满得 {request.Scrips * CrystariumDeliveries.SlotsPerRank} 票、{request.Exp * CrystariumDeliveries.SlotsPerRank} 经验"
                      + (JobNames.IsCrafter(job) ? "，HQ 再多一半" : string.Empty));
        }

        return lines;
    }

    /// <summary>
    /// One visit: brings what the open rank asks for and hands it in. Throws with the reason when it cannot.
    /// </summary>
    private async Task DeliverToCrystariumAsync(CrystariumFacet facet, uint job, CancellationToken cancellationToken)
    {
        if (job == CrystariumDeliveries.FisherJob)
            throw new ProgressionException("水生资源（捕鱼人）的交纳请手动做。");
        using var inPlace = Ruri.Core.Execution.CraftInPlace.Begin();
        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        var level = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);

        // Only the window tells the rank; once it was seen, the items are made before going there.
        if (!_crystariumSeen.TryGetValue(facet.Index, out var window))
        {
            window = await OpenCrystariumAsync(facet, cancellationToken).ConfigureAwait(false);
            if (await NeedsCrystariumItemsAsync(window, cancellationToken).ConfigureAwait(false))
                await LeaveCrystariumAsync(cancellationToken).ConfigureAwait(false);
        }

        var request = facet.At(window.Rank) ?? throw new ProgressionException("交纳窗口的贡献等级和客户端数据对不上。");
        var most = CrystariumDeliveries.MostScrips(request, window.Open);
        if (window.CurrencyMax > 0 && window.CurrencyOwned + most > window.CurrencyMax)
        {
            _crystariumSeen.Remove(facet.Index);
            await LeaveCrystariumAsync(cancellationToken).ConfigureAwait(false);
            throw new ProgressionException(CrystariumDeliveries.CapText(window.CurrencyOwned, most, window.CurrencyMax));
        }

        if (await NeedsCrystariumItemsAsync(window, cancellationToken).ConfigureAwait(false))
            await ObtainCrystariumItemsAsync(CrystariumDeliveries.Batch(facet, window, level), job, cancellationToken).ConfigureAwait(false);
        if (await NeedsCrystariumItemsAsync(window, cancellationToken).ConfigureAwait(false))
            throw new ProgressionException($"{ItemName(window.ItemId)} 没有备齐，没有去交。");
        if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < CrystariumRewardSlots)
        {
            await LeaveCrystariumAsync(cancellationToken).ConfigureAwait(false);
            throw new ProgressionException($"背包要留 {CrystariumRewardSlots} 格放升级的报酬，先清一下背包。");
        }

        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        var now = await OpenCrystariumAsync(facet, cancellationToken).ConfigureAwait(false);
        if (now.ItemId != window.ItemId || now.Open > window.Open)
        {
            // Handed in by hand meanwhile: the next visit plans again.
            await LeaveCrystariumAsync(cancellationToken).ConfigureAwait(false);
            throw new ProgressionException("交纳窗口要的东西变了，重新安排。", deferred: true);
        }

        await FillAndDeliverCrystariumAsync(facet, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int Hq, int Nq)> CrystariumOwnedAsync(uint itemId, CancellationToken cancellationToken)
        => (await _game.ReadItemCountAsync(itemId, true, cancellationToken).ConfigureAwait(false),
            await _game.ReadItemCountAsync(itemId, false, cancellationToken).ConfigureAwait(false));

    private async Task<bool> NeedsCrystariumItemsAsync(CrystariumWindow window, CancellationToken cancellationToken)
    {
        var (hq, nq) = await CrystariumOwnedAsync(window.ItemId, cancellationToken).ConfigureAwait(false);
        return CrystariumDeliveries.SlotsReady(hq, nq, window.Quantity) < window.Open;
    }

    /// <summary>The first need is the open rank; problems with the later ones are only reported.</summary>
    private async Task ObtainCrystariumItemsAsync(IReadOnlyList<CrystariumNeed> needs, uint job, CancellationToken cancellationToken)
    {
        if (!JobNames.IsCrafter(job))
        {
            var need = needs[0].Request;
            var owned = await BagCountAsync(need.ItemId, cancellationToken).ConfigureAwait(false);
            var missing = CrystariumDeliveries.MissingPlain(needs[0].Slots, owned, need.Quantity);
            if (missing <= 0)
                return;
            Report($"中庸工艺馆：采 {ItemName(need.ItemId)}×{missing}");
            await GatherAsync(need.ItemId, missing, collectable: false, 0, cancellationToken).ConfigureAwait(false);
            return;
        }

        var catalogs = await _catalogTask.ConfigureAwait(false);
        var crafts = new List<CraftNeed>();
        foreach (var need in needs)
        {
            var (hq, nq) = await CrystariumOwnedAsync(need.Request.ItemId, cancellationToken).ConfigureAwait(false);
            var missing = CrystariumDeliveries.Missing(need.Slots, hq, nq, need.Request.Quantity);
            if (missing > 0 && CraftNeedFor(need.Request.ItemId, job, missing, true, catalogs) is { } craft)
                crafts.Add(craft);
        }

        if (crafts.Count == 0)
            return;
        Report($"中庸工艺馆：做 {string.Join("、", crafts.Select(n => $"{ItemName(n.ItemId)}×{n.Quantity}（HQ）"))}");
        if (crafts.Count > 1)
            await CraftTogetherAsync(crafts, catalogs, "中庸工艺馆", cancellationToken).ConfigureAwait(false);

        var first = needs[0];
        var (hqNow, nqNow) = await CrystariumOwnedAsync(first.Request.ItemId, cancellationToken).ConfigureAwait(false);
        var left = CrystariumDeliveries.Missing(first.Slots, hqNow, nqNow, first.Request.Quantity);
        if (left <= 0 || CraftNeedFor(first.Request.ItemId, job, left, true, catalogs) is not { } single)
            return;
        await SwitchJobAsync(single.JobId, cancellationToken).ConfigureAwait(false);
        await CraftWithFallbackAsync(single.ItemId, single.RecipeId, single.JobId, left, true, "中庸工艺馆", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Goes to the department's NPC and talks until its delivery window is open and checked.</summary>
    private async Task<CrystariumWindow> OpenCrystariumAsync(CrystariumFacet facet, CancellationToken cancellationToken)
    {
        if (!await _game.IsAddonReadyAsync(CrystariumDriver.SupplyAddon, cancellationToken).ConfigureAwait(false))
            await TalkToAsync(
                new QuestNpcLocation(facet.NpcId, facet.NpcName, CrystariumDeliveries.Territory, CrystariumDeliveries.NpcPositions[facet.Index]),
                cancellationToken).ConfigureAwait(false);

        var calm = 0;
        // A rank goes up with a scene of its own before the window opens.
        for (var i = 0; i < 600; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (await _game.IsAddonReadyAsync(CrystariumDriver.SupplyAddon, cancellationToken).ConfigureAwait(false))
            {
                // It fills its values a moment after it shows.
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                return await CheckedCrystariumAsync(facet, cancellationToken).ConfigureAwait(false);
            }

            if (await AnswerCrystariumTalkAsync(firstMenu: true, cancellationToken).ConfigureAwait(false))
            {
                calm = 0;
                continue;
            }

            calm = (await _game.ReadStandingAsync(cancellationToken).ConfigureAwait(false)).Busy ? 0 : calm + 1;
            if (calm >= 12)
                break;
        }

        await LeaveCrystariumAsync(cancellationToken).ConfigureAwait(false);
        throw new ProgressionException($"{facet.NpcName}没有打开交纳窗口（职业等级不够下一种委托，或有剧情任务要先做）。");
    }

    private async Task<CrystariumWindow> CheckedCrystariumAsync(CrystariumFacet facet, CancellationToken cancellationToken)
    {
        var window = await Crystarium.ReadAsync(cancellationToken).ConfigureAwait(false);
        var why = window is null ? "读不懂交纳窗口" : CrystariumDeliveries.WhyNotThisWindow(facet, window);
        if (window is not null && why is null)
        {
            _log.Information($"[Crystarium] {facet.Name}: rank {window.Rank}, delivered {window.Delivered}, item {window.ItemId}x{window.Quantity}, "
                             + $"slots {string.Concat(window.Filled.Select(static f => f ? '1' : '0'))}, scrips {window.CurrencyOwned}/{window.CurrencyMax} +{window.Reward}.");
            _crystariumSeen[facet.Index] = window;
            return window;
        }

        await StopAtCrystariumAsync(facet, why!, cancellationToken).ConfigureAwait(false);
        throw new ProgressionException($"{why}，没有交，请自己看一下。");
    }

    /// <summary>Logs the window's values, then closes it without handing anything in.</summary>
    private async Task StopAtCrystariumAsync(CrystariumFacet facet, string why, CancellationToken cancellationToken)
    {
        _crystariumSeen.Remove(facet.Index);
        foreach (var addon in new[] { CrystariumDriver.SupplyAddon, CrystariumDriver.NumberAddon })
            _log.Warning($"[Crystarium] {why}: {addon} {await _game.DumpAtkValuesAsync(addon, cancellationToken).ConfigureAwait(false)}");
        await LeaveCrystariumAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One click on whatever the talk or scene shows; false when there is nothing.</summary>
    private async Task<bool> AnswerCrystariumTalkAsync(bool firstMenu, CancellationToken cancellationToken)
    {
        if (await Crystarium.CloseResultAsync(cancellationToken).ConfigureAwait(false))
            return true;
        var menu = await Journal.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
        if (menu.Entries.Count > 0)
        {
            var entry = CrystariumDeliveries.MenuEntry(menu.Entries);
            // The NPC's own menu has icons (its quests too); a plain list is a question of the scene, any answer does.
            if (menu.Addon == "SelectIconString" && (entry < 0 || !firstMenu))
            {
                _log.Information($"[Crystarium] Menu without deliveries: {string.Join(" | ", menu.Entries)}");
                await _game.FireCallbackAsync(menu.Addon, [-1], cancellationToken).ConfigureAwait(false);
                if (firstMenu)
                    throw new ProgressionException($"NPC 的菜单里没有中庸工艺馆交易（{string.Join("、", menu.Entries)}）。");
                return true;
            }

            return await Journal.PickMenuEntryAsync(menu.Addon, Math.Max(0, entry), cancellationToken).ConfigureAwait(false);
        }

        return await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes the window and ends the talk; nothing is handed in.</summary>
    private async Task LeaveCrystariumAsync(CancellationToken cancellationToken)
    {
        await Crystarium.CloseAsync(cancellationToken).ConfigureAwait(false);
        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task FillAndDeliverCrystariumAsync(CrystariumFacet facet, CancellationToken cancellationToken)
    {
        var failures = 0;
        for (var guard = 0; guard < 20; guard++)
        {
            var window = await CheckedCrystariumAsync(facet, cancellationToken).ConfigureAwait(false);
            var (hq, nq) = await CrystariumOwnedAsync(window.ItemId, cancellationToken).ConfigureAwait(false);
            var next = CrystariumDeliveries.NextFill(window, hq, nq);
            if (next.Action == CrystariumFillAction.Refuse)
            {
                await StopAtCrystariumAsync(facet, next.Why, cancellationToken).ConfigureAwait(false);
                throw new ProgressionException($"{next.Why}，没有交。");
            }

            if (next.Action == CrystariumFillAction.Deliver)
            {
                await PressCrystariumDeliverAsync(facet, window, hq + nq, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (await FillCrystariumSlotAsync(window, next.Slot, byCallback: failures > 0, cancellationToken).ConfigureAwait(false))
                continue;
            if (++failures < CrystariumFillAttempts)
                continue;
            await StopAtCrystariumAsync(facet, "物品放不进交纳窗口", cancellationToken).ConfigureAwait(false);
            throw new ProgressionException("物品放不进交纳窗口，没有交，请自己交。");
        }

        await StopAtCrystariumAsync(facet, "交纳窗口放了很多次还没放满", cancellationToken).ConfigureAwait(false);
        throw new ProgressionException("交纳窗口放了很多次还没放满，没有交。");
    }

    private async Task<bool> FillCrystariumSlotAsync(CrystariumWindow window, int slot, bool byCallback, CancellationToken cancellationToken)
    {
        if (!await Crystarium.OpenSlotAsync(slot, cancellationToken).ConfigureAwait(false))
            return false;
        var picked = false;
        var counted = false;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            if (!picked)
            {
                picked = await Crystarium.PickAsync(byCallback, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // It takes a moment to close: the number is sent once.
            if (!counted && await _game.IsAddonReadyAsync(CrystariumDriver.NumberAddon, cancellationToken).ConfigureAwait(false))
            {
                counted = true;
                if (await Crystarium.ConfirmNumberAsync(window.Quantity, window.Filled.Count(static f => !f), cancellationToken).ConfigureAwait(false) == 0)
                    return false;
                continue;
            }

            if (await Crystarium.ReadAsync(cancellationToken).ConfigureAwait(false) is { } now && slot < now.Open && now.Filled[slot])
                return true;
        }

        return false;
    }

    private async Task PressCrystariumDeliverAsync(CrystariumFacet facet, CrystariumWindow window, int owned, CancellationToken cancellationToken)
    {
        if (!await Crystarium.DeliverAsync(cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("交纳按钮没有按下去。");
        _crystariumSeen.Remove(facet.Index);
        var expected = owned - (window.Open * window.Quantity);
        var calm = 0;
        var capWarning = false;
        // Thanks, and the scene and reward of the rank when it goes up.
        for (var i = 0; i < 600 && calm < 8; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is { } question)
            {
                _log.Warning($"[Crystarium] Asked: {question}");
                capWarning |= SealCapWarnings.Any(word => question.Contains(word, StringComparison.Ordinal));
                await _game.FireCallbackAsync("SelectYesno", [1], cancellationToken).ConfigureAwait(false);
                if (capWarning)
                    break;
                continue;
            }

            if (await AnswerCrystariumTalkAsync(firstMenu: false, cancellationToken).ConfigureAwait(false))
                calm = 0;
            else
                calm = (await _game.ReadStandingAsync(cancellationToken).ConfigureAwait(false)).Busy ? 0 : calm + 1;
        }

        var left = await BagCountAsync(window.ItemId, cancellationToken).ConfigureAwait(false);
        if (capWarning || left > expected)
        {
            await StopAtCrystariumAsync(facet, capWarning ? "票据会超过上限" : "交了以后背包里的数量没有变化", cancellationToken).ConfigureAwait(false);
            throw new ProgressionException(capWarning ? "票据会超过上限，没有交，先花掉一些。" : "交了以后背包里的数量没有变化，停止。");
        }

        Report($"中庸工艺馆：{facet.Name} {window.Rank} 级交了 {ItemName(window.ItemId)}×{window.Open * window.Quantity}");
    }

    /// <summary>
    /// Delivers (and only that) until the story quest of the job's department opens. Null when it is open now,
    /// otherwise why not.
    /// </summary>
    private async Task<string?> DeliverUntilOfferedAsync(ushort quest, uint job, CancellationToken cancellationToken)
    {
        if (CrystariumDeliveries.StoryOf(quest) is not { } story || CrystariumFacets.FirstOrDefault(f => f.Index == story.Facet) is not { } facet)
            return null;
        var replanned = 0;
        // Three ranks at most, and one more look.
        for (var round = 0; round < 8; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await ReadCrystariumAsync(job, cancellationToken).ConfigureAwait(false);
            if (CrystariumDeliveries.WhyNotOffered(quest, state.Open) is not { } why)
                return null;
            var next = CrystariumDeliveries.Next(facet, state.Open, state.Completed, state.Level, _crystariumSeen.GetValueOrDefault(facet.Index));
            if (next.Move != CrystariumMove.Deliver)
                return next.Why.Length > 0 ? $"{why}；{next.Why}" : why;
            Report($"{why}，去{facet.NpcName}处交纳");
            try
            {
                await DeliverToCrystariumAsync(facet, job, cancellationToken).ConfigureAwait(false);
            }
            catch (ProgressionException ex) when (ex.Deferred && replanned++ < 2)
            {
                Report(ex.Message);
            }
            catch (ProgressionException ex)
            {
                // The list is only sure to be fresh after the visit.
                var open = await Crystarium.ReadOpenStoriesAsync(cancellationToken).ConfigureAwait(false);
                return open is not null && CrystariumDeliveries.WhyNotOffered(quest, open) is null ? null : $"{why}；{ex.Message}";
            }
        }

        return "交了很多轮，贡献等级还是不够";
    }

    /// <summary>One delivery of the job's department (debug verb).</summary>
    public async Task<string> RunCrystariumDeliveryAsync(uint job, CancellationToken cancellationToken)
    {
        if (CrystariumFacetOf(job) is not { } facet)
            throw new ProgressionException($"{JobNames.Name(job)}没有中庸工艺馆的部门。");
        var state = await ReadCrystariumAsync(job, cancellationToken).ConfigureAwait(false);
        var next = CrystariumDeliveries.Next(facet, state.Open, state.Completed, state.Level, _crystariumSeen.GetValueOrDefault(facet.Index));
        if (next.Move != CrystariumMove.Deliver)
            return string.Join("\n", await DescribeCrystariumAsync(job, cancellationToken).ConfigureAwait(false));
        await DeliverToCrystariumAsync(facet, job, cancellationToken).ConfigureAwait(false);
        return string.Join("\n", await DescribeCrystariumAsync(job, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Opens the department's window, reads it and closes it again: nothing is handed in (debug verb).</summary>
    public async Task<string> LookAtCrystariumAsync(uint job, CancellationToken cancellationToken)
    {
        if (CrystariumFacetOf(job) is not { } facet)
            throw new ProgressionException($"{JobNames.Name(job)}没有中庸工艺馆的部门。");
        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        await OpenCrystariumAsync(facet, cancellationToken).ConfigureAwait(false);
        _log.Information($"[Crystarium] {CrystariumDriver.SupplyAddon} {await _game.DumpAtkValuesAsync(CrystariumDriver.SupplyAddon, cancellationToken).ConfigureAwait(false)}");
        await LeaveCrystariumAsync(cancellationToken).ConfigureAwait(false);
        return string.Join("\n", await DescribeCrystariumAsync(job, cancellationToken).ConfigureAwait(false));
    }
}
