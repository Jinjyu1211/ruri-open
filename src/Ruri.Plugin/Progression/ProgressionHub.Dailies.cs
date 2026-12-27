using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Dailies;
using Ruri.Core.Models;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// Shared steps of the dailies (军队筹备, 理符): walking to an NPC (also into city districts
/// without an aetheryte), talking until a window opens, and obtaining an item through the order
/// pipeline (craft / gather / fish).
/// </summary>
internal sealed partial class ProgressionHub
{
    private DailiesDriver Dailies => _game.Dailies;

    /// <summary>
    /// Set by the plugin: puts the player into a territory that has no aetheryte of its own
    /// (利姆萨上层甲板…) via the city aetheryte and the aethernet. Null → such NPCs cannot be reached.
    /// </summary>
    public Func<uint, CancellationToken, Task<bool>>? EnterTerritory { get; set; }

    /// <summary>Walks next to an NPC, teleporting first when it is in another zone.</summary>
    private async Task GoToNpcAsync(uint territoryId, Vector3 position, string name, string zone, CancellationToken cancellationToken)
    {
        if (await _game.DistanceToAsync(territoryId, position, cancellationToken).ConfigureAwait(false) is <= 5f)
            return;
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
        Report($"前往{zone} {name}");
        bool arrived;
        if (await _game.DistanceToAsync(territoryId, position, cancellationToken).ConfigureAwait(false) is not null)
        {
            arrived = await navigator.TravelTo(position, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (await AetheryteForAsync(territoryId, position, zone, cancellationToken).ConfigureAwait(false) is { RowId: not 0 } aetheryte)
            {
                arrived = await navigator.TravelViaAetheryte(aetheryte.RowId, aetheryte.PlaceName.ValueNullable?.Name.ExtractText() ?? zone,
                    territoryId, position, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else if (await navigator.TravelInCity(territoryId, position, cancellationToken).ConfigureAwait(false) is { } inCity)
            {
                arrived = inCity;
            }
            else if (EnterTerritory is { } enter && await enter(territoryId, cancellationToken).ConfigureAwait(false))
            {
                arrived = await navigator.TravelTo(position, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                throw new ProgressionException($"没能进入{zone}（没有以太之光，城内以太水晶也没走通）。");
            }
        }

        // Right after a teleport the walk may fail for a moment: tried again, but not once more from the
        // place the last try ended at (2026-11-24: six times the same walk to a leve start in the air).
        var ended = arrived ? null : await Dailies.PlayerPositionAsync(cancellationToken).ConfigureAwait(false);
        for (var retry = 0; !arrived && retry < 6; retry++)
        {
            await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
            var now = await Dailies.PlayerPositionAsync(cancellationToken).ConfigureAwait(false);
            if (retry > 0 && now is { } at && ended is { } last && Vector3.Distance(at, last) < 1f)
                break;
            ended = now;
            if (await _game.DistanceToAsync(territoryId, position, cancellationToken).ConfigureAwait(false) is null)
                break;
            arrived = await navigator.TravelTo(position, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (!arrived)
            throw new ProgressionException($"没能走到{zone}的{name}。");
    }

    /// <summary>
    /// The attuned aetheryte of a zone nearest to a place (by the map); the zone's only one unasked.
    /// Null when the zone has none.
    /// </summary>
    private async Task<Lumina.Excel.Sheets.Aetheryte?> AetheryteForAsync(uint territoryId, Vector3 position, string zone, CancellationToken cancellationToken)
    {
        var rows = _data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
            .Where(row => row.IsAetheryte && row.Territory.RowId == territoryId).ToList();
        if (rows.Count <= 1)
            return rows.Count == 0 ? null : rows[0];
        var attuned = await Dailies.ReadAttunedAsync(rows.Select(static r => r.RowId).ToArray(), cancellationToken).ConfigureAwait(false);
        rows = rows.Where(r => attuned.Contains(r.RowId)).ToList();
        if (rows.Count == 0)
            throw new ProgressionException($"{zone}的以太之光都没开通，去不了。");
        var chosen = AetheryteChoice.Nearest(rows.Select(r => (r.RowId, AetherytePlace(r))).ToList(), position);
        return rows.First(r => r.RowId == chosen);
    }

    /// <summary>Where an aetheryte stands (x, z), from its mark on the zone's map.</summary>
    private Vector2? AetherytePlace(Lumina.Excel.Sheets.Aetheryte row)
    {
        if (row.Territory.ValueNullable?.Map.ValueNullable is not { } map
            || _data.GetSubrowExcelSheet<Lumina.Excel.Sheets.MapMarker>().GetRowOrDefault(map.MapMarkerRange) is not { } markers)
            return null;
        foreach (var marker in markers)
        {
            // Data type 3 marks aetherytes.
            if (marker.DataType == 3 && marker.DataKey.RowId == row.RowId)
                return new Vector2(AetheryteChoice.MarkerToWorld(marker.X, map.SizeFactor, map.OffsetX),
                    AetheryteChoice.MarkerToWorld(marker.Y, map.SizeFactor, map.OffsetY));
        }

        return null;
    }

    /// <summary>
    /// Talks to an NPC and works through its menu (rows found by text) and dialogue until
    /// <paramref name="addon"/> is open. With <paramref name="firstRowFallback"/> the first row is
    /// picked when no row matches.
    /// </summary>
    private async Task TalkUntilAsync(uint npcId, string npcName, string addon, IReadOnlyList<string> menuKeywords, bool firstRowFallback,
        CancellationToken cancellationToken)
        => await TalkUntilAsync(npcId, npcName, addon, entries => MenuText.Find(entries, menuKeywords), firstRowFallback, cancellationToken).ConfigureAwait(false);

    /// <summary>As above; <paramref name="findRow"/> gives the menu row to pick (-1 = none of them).</summary>
    private async Task TalkUntilAsync(uint npcId, string npcName, string addon, Func<IReadOnlyList<string>, int> findRow, bool firstRowFallback,
        CancellationToken cancellationToken)
    {
        if (await _game.IsAddonReadyAsync(addon, cancellationToken).ConfigureAwait(false))
            return;
        if (!await _game.InteractByNpcIdAsync(npcId, cancellationToken).ConfigureAwait(false))
            throw new ProgressionException($"没能和{npcName}交谈。");
        var seen = string.Empty;
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (await _game.IsAddonReadyAsync(addon, cancellationToken).ConfigureAwait(false))
                return;
            var entries = await Dailies.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
            if (entries.Count > 0)
            {
                var row = findRow(entries);
                if (row >= 0 && await Dailies.PickMenuAsync(row, cancellationToken).ConfigureAwait(false))
                    continue;
                if (row < 0 && seen != string.Join(" | ", entries))
                    _log.Information($"[Dailies] {npcName} menu has no such row: {seen = string.Join(" | ", entries)}");
            }

            if (firstRowFallback && await _game.PickFirstMenuEntryAsync(cancellationToken).ConfigureAwait(false))
                continue;
            await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
        }

        throw new ProgressionException($"{npcName} 的窗口没有打开。");
    }

    /// <summary>Picks 取消 on a leftover menu and clicks through goodbye lines.</summary>
    private async Task EndTalkAsync(CancellationToken cancellationToken)
    {
        // The NPC menu comes back a moment after a hand-in window closes; leaving it open keeps
        // the player occupied (2026-11-23: GC supply then failed every job switch and world
        // visit). Keep closing menus / talk until the player is actually free.
        for (var i = 0; i < 15; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (await Trade.CancelSelectStringAsync(cancellationToken).ConfigureAwait(false)
                || await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false))
                continue;
            if (await _game.WaitFreeAsync(TimeSpan.FromMilliseconds(600), cancellationToken).ConfigureAwait(false))
                break;
        }
    }

    /// <summary>
    /// Makes <paramref name="quantity"/> more of an item for a job's hand-in: crafted through the
    /// recipe of that job (HQ when asked), gathered by the built-in gatherer, or fished through a
    /// fisher order. False (and a status line) when it could not be made.
    /// </summary>
    private async Task<bool> ObtainForJobAsync(uint itemId, int quantity, uint jobId, bool hq, ProgressionCatalogs catalogs, string purpose,
        CancellationToken cancellationToken)
    {
        if (quantity <= 0)
            return true;
        _obtainProblem = null;
        try
        {
            if (JobNames.IsCrafter(jobId))
            {
                var recipe = catalogs.CraftingLog.Where(entry => entry.ItemId == itemId)
                    .OrderByDescending(entry => entry.ClassJobId == jobId).FirstOrDefault();
                if (recipe is null)
                {
                    Report($"{purpose}：{ItemName(itemId)} 没有配方，跳过");
                    return false;
                }

                Report($"{purpose}：{JobNames.Name(recipe.ClassJobId)} 制作 {ItemName(itemId)} ×{quantity}{(hq ? "（HQ）" : string.Empty)}");
                await SwitchJobAsync(recipe.ClassJobId, cancellationToken).ConfigureAwait(false);
                await CraftWithFallbackAsync(itemId, recipe.RecipeId, recipe.ClassJobId, quantity, hq, purpose, cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (jobId is 16 or 17)
            {
                Report($"{purpose}：采集 {ItemName(itemId)} ×{quantity}");
                await GatherAsync(itemId, quantity, collectable: false, minimumCollectability: 0, cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (jobId == 18)
            {
                Report($"{purpose}：钓 {ItemName(itemId)} ×{quantity}");
                await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
                var order = BuildOrder(itemId, 0, 0, quantity, hq: false, collectable: false);
                order["SourceIntent"] = nameof(OrderSourceIntent.Fisher);
                var result = await _runOrders(JsonSerializer.Serialize(new[] { order }, OrderJson), cancellationToken).ConfigureAwait(false);
                if (!result.Success)
                    throw new ProgressionException($"钓 {ItemName(itemId)} ×{quantity} 失败：{result.Detail}");
                return true;
            }

            Report($"{purpose}：不知道怎么获得 {ItemName(itemId)}，跳过");
            return false;
        }
        catch (ProgressionException ex)
        {
            _obtainProblem = ex.Message;
            Report($"{purpose}：{ex.Message}");
            return false;
        }
    }

    /// <summary>Why the last <see cref="ObtainForJobAsync"/> failed.</summary>
    private string? _obtainProblem;

    /// <summary>Confirmations never answered yes by a loop that confirms whatever pops up (teleports, giving up, leaving).</summary>
    internal static readonly string[] AlwaysRefuse = ["传送", "放弃", "退出", "离开", "解散", "丢弃"];

    /// <summary>
    /// Yes on a confirmation unless it warns about a cap or is one of <see cref="AlwaysRefuse"/>
    /// (then no). Returns null when none is open.
    /// </summary>
    private async Task<bool?> AnswerYesnoAsync(CancellationToken cancellationToken, params string[] refuseWhen)
    {
        var text = await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false);
        if (text is null)
            return null;
        if (refuseWhen.Concat(AlwaysRefuse).Any(word => text.Contains(word, StringComparison.Ordinal)))
        {
            _log.Information($"[Dailies] Refusing confirmation: {text}");
            await _game.FireCallbackAsync("SelectYesno", [1], cancellationToken).ConfigureAwait(false);
            return false;
        }

        return await _game.ConfirmYesnoAsync([string.Empty], cancellationToken).ConfigureAwait(false);
    }
}
