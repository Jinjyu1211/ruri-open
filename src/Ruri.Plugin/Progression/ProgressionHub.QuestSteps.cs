using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Progression;
using Ruri.Core.Quests;

namespace Ruri.ProgressionRuns;

/// <summary>
/// Shared quest steps for repeatable quests (allied society dailies, relic tool upgrades): walk to
/// the NPC, pick the quest in its menu, accept, make the quest items from the given materials, and
/// hand in (上交 window, JournalResult). Every step checks the quest state afterwards and fails
/// closed. Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    private QuestJournalDriver Journal => _game.Journal;

    private Task<QuestCatalogBuilder>? _questCatalogTask;

    /// <summary>Quest descriptions from the client sheets (built once, off the framework thread).</summary>
    internal Task<QuestCatalogBuilder> QuestCatalogAsync()
        => _questCatalogTask ??= Task.Run(() => new QuestCatalogBuilder(_data.Excel));

    /// <summary>Teleports / walks to a quest NPC (within 5 y).</summary>
    internal async Task GoToQuestNpcAsync(QuestNpcLocation npc, CancellationToken cancellationToken)
    {
        if (!npc.HasPosition)
            throw new ProgressionException($"不知道{npc.Name}站在哪里（客户端数据里没有位置）。");
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        if (await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is <= 5f)
            return;
        var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
        var zone = _data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(npc.TerritoryId)?.PlaceName.ValueNullable?.Name.ExtractText()
                   ?? npc.TerritoryId.ToString();
        var aetheryte = _data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
            .FirstOrDefault(row => row.IsAetheryte && row.Territory.RowId == npc.TerritoryId);
        Report($"前往{zone} {npc.Name}");
        var arrived = await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is not null
            ? await navigator.TravelTo(npc.Position, cancellationToken: cancellationToken).ConfigureAwait(false)
            : aetheryte.RowId != 0
                ? await navigator.TravelViaAetheryte(aetheryte.RowId, aetheryte.PlaceName.ValueNullable?.Name.ExtractText() ?? zone,
                    npc.TerritoryId, npc.Position, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await GoIntoDistrictAsync(navigator, npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false);
        for (var retry = 0; !arrived && retry < 6; retry++)
        {
            // Right after a teleport the navmesh may still be loading.
            await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
            if (await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is null)
                break;
            arrived = await navigator.TravelTo(npc.Position, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (!arrived)
            throw new ProgressionException($"没能走到{zone}的{npc.Name}。");
    }

    /// <summary>To a place in a zone that has no aetheryte of its own.</summary>
    private async Task<bool> GoIntoDistrictAsync(INavigator navigator, uint territoryId, Vector3 position, CancellationToken cancellationToken)
    {
        if (await navigator.TravelInCity(territoryId, position, cancellationToken).ConfigureAwait(false) is { } arrived)
            return arrived;
        // TravelTo only walks in the present zone.
        return EnterTerritory is { } enter && await enter(territoryId, cancellationToken).ConfigureAwait(false)
            && await navigator.TravelTo(position, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Talks to the NPC (by id, then by name) after walking there.</summary>
    private async Task TalkToAsync(QuestNpcLocation npc, CancellationToken cancellationToken)
    {
        await GoToQuestNpcAsync(npc, cancellationToken).ConfigureAwait(false);
        await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        // Position may come from a neighbouring NPC (no Level row): walk the last stretch to the
        // NPC as the object table shows it.
        if (await _game.FindNearbyNpcAsync([npc.NpcId], 8f, cancellationToken).ConfigureAwait(false) == 0
            && (await _game.NpcPositionAsync(npc.NpcId, cancellationToken).ConfigureAwait(false)
                ?? (npc.Name.Length > 0 ? await _game.NpcPositionAsync(npc.Name, cancellationToken).ConfigureAwait(false) : null)) is { } actual
            && _navigator() is { } navigator)
        {
            await navigator.TravelTo(actual, cancellationToken: cancellationToken).ConfigureAwait(false);
            await _game.WaitIdleAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        if (await _game.InteractByNpcIdAsync(npc.NpcId, cancellationToken).ConfigureAwait(false))
            return;
        if (npc.Name.Length > 0 && await _game.InteractByNameAsync(npc.Name, cancellationToken).ConfigureAwait(false))
            return;
        throw new ProgressionException($"没能和{npc.Name}交谈。");
    }

    /// <summary>
    /// Talks to the NPC and returns its menu (the quests it offers today), clicking through any
    /// greeting first. Empty when no menu came up (the NPC started a quest talk directly).
    /// </summary>
    internal async Task<(string Addon, IReadOnlyList<string> Entries)> OpenQuestMenuAsync(QuestNpcLocation npc, CancellationToken cancellationToken)
    {
        await TalkToAsync(npc, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < 25; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            var menu = await Journal.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
            if (menu.Entries.Count > 0)
            {
                _log.Information($"[Quest] {npc.Name} menu: {string.Join(" | ", menu.Entries)}");
                return menu;
            }

            if (await _game.IsAddonReadyAsync(QuestJournalDriver.JournalAcceptAddon, cancellationToken).ConfigureAwait(false))
                return (string.Empty, []);
            await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
        }

        return (string.Empty, []);
    }

    /// <summary>Closes an open menu with its last entry (取消 / 离开).</summary>
    internal async Task CloseQuestMenuAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 6; i++)
        {
            var menu = await Journal.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
            if (menu.Entries.Count > 0)
                await Journal.PickMenuEntryAsync(menu.Addon, menu.Entries.Count - 1, cancellationToken).ConfigureAwait(false);
            else if (!await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false))
                break;
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Clicks through the talk that follows an accept / hand-in.</summary>
    private async Task FinishTalkAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            if (!await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false))
                break;
        }

        await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes the quest's items as <paramref name="jobId"/> from the materials the NPC gave (the planner
    /// uses the bag first, and only as many as they allow are made). Returns the number of items made. With
    /// <paramref name="strict"/> off, missing materials are not an error (they come in a later step).
    /// </summary>
    internal async Task<int> CraftQuestItemsAsync(RepeatableQuest quest, uint jobId, CancellationToken cancellationToken, bool strict = true)
    {
        var crafts = quest.CraftsFor(jobId);
        if (crafts.Count == 0)
            throw new ProgressionException($"{JobNames.Name(jobId)} 没有任务 {quest.Name} 的配方。");
        var made = 0;
        foreach (var craft in crafts)
        {
            var bag = new Dictionary<uint, int>();
            foreach (var material in craft.MaterialsPerCraft.Keys)
                bag[material] = await BagCountAsync(material, cancellationToken).ConfigureAwait(false);

            var count = QuestMenuText.CraftsFromMaterials(craft, id => bag.GetValueOrDefault(id));
            if (count <= 0)
            {
                // Already made (resumed run) or the materials come in a later step.
                if (await BagCountAsync(craft.ItemId, cancellationToken).ConfigureAwait(false) > 0 || !strict)
                    continue;
                throw new ProgressionException($"背包里没有任务 {quest.Name} 给的材料（{string.Join("、", craft.MaterialsPerCraft.Keys.Select(ItemName))}）。");
            }

            Report($"{quest.Name}：用{JobNames.Name(jobId)}制作 {craft.ItemName} ×{count}");
            await SwitchJobAsync(jobId, cancellationToken).ConfigureAwait(false);
            using var asIs = Ruri.Core.Execution.CraftInPlace.BeginAsIs();
            await CraftAsync(craft.ItemId, craft.RecipeId, jobId, count, hq: craft.CanHq, collectable: false, cancellationToken)
                .ConfigureAwait(false);
            made += count;
        }

        return made;
    }

    private async Task<int> BagCountAsync(uint itemId, CancellationToken cancellationToken)
        => await _game.ReadItemCountAsync(itemId, false, cancellationToken).ConfigureAwait(false)
           + await _game.ReadItemCountAsync(itemId, true, cancellationToken).ConfigureAwait(false);

    /// <summary>Hands the quest in at its target NPC. True once the quest is no longer accepted.</summary>
    internal async Task<bool> HandInQuestAsync(RepeatableQuest quest, CancellationToken cancellationToken)
    {
        if (!await Journal.IsQuestAcceptedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false))
            return true;
        var npc = quest.Target ?? quest.Issuer ?? throw new ProgressionException($"不知道任务 {quest.Name} 交给谁。");
        await VisitTargetAsync(quest, npc, cancellationToken).ConfigureAwait(false);
        var done = !await Journal.IsQuestAcceptedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false);
        Report(done ? $"已交付任务 {quest.Name}" : $"没能交付任务 {quest.Name}");
        return done;
    }

    private static bool IsNpc(uint id) => id is >= 1000000 and < 2000000;

    /// <summary>
    /// Visits one quest target (NPC: talk; event object: use the quest object standing there) and
    /// drives the windows that follow (menu → quest name, 上交, 完成, yes/no, talk) until the quest
    /// sequence moves on or the quest is handed in. True when it moved.
    /// </summary>
    private async Task<bool> VisitTargetAsync(RepeatableQuest quest, QuestNpcLocation target, CancellationToken cancellationToken)
    {
        var sequence = await Journal.QuestSequenceAsync(quest.QuestId, cancellationToken).ConfigureAwait(false);
        if (IsNpc(target.NpcId))
        {
            await TalkToAsync(target, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await GoToQuestNpcAsync(target with { Name = target.Name.Length > 0 ? target.Name : "任务地点" }, cancellationToken).ConfigureAwait(false);
            var ids = quest.ObjectIds.Append(target.NpcId).Where(static id => id != 0).ToArray();
            var objects = await _game.Field.FindAsync(ids, target.Position, 15f, cancellationToken).ConfigureAwait(false);
            var usable = objects.FirstOrDefault(static o => o.Targetable);
            if (usable is null)
            {
                _log.Information($"[Quest] {quest.Name}: no usable object near {target.Position}.");
                return false;
            }

            if (usable.Distance > 3.5f && _navigator() is { } navigator)
                await navigator.TravelTo(usable.Position, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!await _game.Field.InteractAsync(usable.GameObjectId, cancellationToken).ConfigureAwait(false))
                return false;
        }

        var handedOver = false;
        for (var i = 0; i < 80; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (!await Journal.IsQuestAcceptedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false)
                || await Journal.QuestSequenceAsync(quest.QuestId, cancellationToken).ConfigureAwait(false) != sequence)
            {
                await FinishTalkAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (await _game.IsAddonReadyAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false))
            {
                if (handedOver && i % 10 != 0)
                    continue;
                handedOver = await Trade.FillAndHandOverAsync(cancellationToken).ConfigureAwait(false);
                if (!handedOver)
                {
                    await _game.CloseAddonAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false);
                    Report($"任务 {quest.Name} 的物品放不进上交窗口（数量或品质不够？）");
                    return false;
                }

                continue;
            }

            if (await _game.IsAddonReadyAsync(QuestJournalDriver.JournalResultAddon, cancellationToken).ConfigureAwait(false))
            {
                if (!await Journal.CompleteQuestAsync(cancellationToken).ConfigureAwait(false))
                    _log.Warning($"[Quest] JournalResult buttons: {await Journal.DescribeButtonsAsync(QuestJournalDriver.JournalResultAddon, cancellationToken).ConfigureAwait(false)}");
                continue;
            }

            var menu = await Journal.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
            if (menu.Entries.Count > 0)
            {
                var index = QuestMenuText.FindEntry(menu.Entries, quest.Name);
                if (index < 0)
                {
                    await CloseQuestMenuAsync(cancellationToken).ConfigureAwait(false);
                    _log.Information($"[Quest] {target.Name}: menu without {quest.Name}: {string.Join(" | ", menu.Entries)}");
                    return false;
                }

                await Journal.PickMenuEntryAsync(menu.Addon, index, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!await _game.ConfirmQuestYesnoAsync(cancellationToken).ConfigureAwait(false)
                && !await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false)
                && i > 15)
            {
                // Nothing on screen for a while and the sequence did not move.
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs an accepted quest to the end, sequence by sequence: craft as soon as the given materials
    /// are in the bag, gather the quest item (gatherers), visit the sequence's targets (Quest.TodoParams)
    /// and hand in at sequence 255. True once the quest is handed in.
    /// </summary>
    internal async Task<bool> RunQuestToEndAsync(RepeatableQuest quest, uint jobId, CancellationToken cancellationToken)
    {
        // The quest engine knows the exact steps; the generic runner below is for quests without a path.
        if (await RunWithEngineAsync(quest.QuestId, quest.Name, cancellationToken).ConfigureAwait(false) is true)
            return true;
        return await RunQuestStepsAsync(quest, jobId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The rest of an accepted quest without the engine.</summary>
    private async Task<bool> RunQuestStepsAsync(RepeatableQuest quest, uint jobId, CancellationToken cancellationToken)
    {
        var stuck = 0;
        var gathered = false;
        for (var guard = 0; guard < 40; guard++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await Journal.IsQuestAcceptedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false))
            {
                Report($"已交付任务 {quest.Name}");
                return true;
            }

            var sequence = await Journal.QuestSequenceAsync(quest.QuestId, cancellationToken).ConfigureAwait(false);
            if (JobNames.IsCrafter(jobId) && quest.CraftsFor(jobId).Count > 0)
                await CraftQuestItemsAsync(quest, jobId, cancellationToken, strict: sequence == 255).ConfigureAwait(false);
            if (JobNames.IsGatherer(jobId) && jobId != JobNames.Fisher && !gathered && quest.GatherItemByJob.ContainsKey(jobId))
            {
                await GatherQuestItemsAsync(quest, jobId, sequence, cancellationToken).ConfigureAwait(false);
                gathered = true;
            }

            var moved = false;
            if (sequence == 255)
            {
                var target = quest.Target ?? quest.Issuer ?? throw new ProgressionException($"不知道任务 {quest.Name} 交给谁。");
                moved = await VisitTargetAsync(quest, target, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                foreach (var target in quest.StepTargets.GetValueOrDefault(sequence) ?? [])
                {
                    if (await VisitTargetAsync(quest, target, cancellationToken).ConfigureAwait(false))
                    {
                        moved = true;
                        break;
                    }
                }
            }

            stuck = moved ? 0 : stuck + 1;
            if (stuck >= 3)
            {
                Report($"任务 {quest.Name} 卡在第 {sequence} 步，停下（需要手动完成）");
                return false;
            }
        }

        return false;
    }

    /// <summary>Quest path data, loaded off the game thread on first use.</summary>
    public Ruri.Quests.QuestPathLibraryLoader QuestPaths { get; set; } = new();

    /// <summary>
    /// Gathers the quest item at the quest's own gathering points: walks to the quest's map markers
    /// (and the sequence's targets), uses the nearest quest node, and stops when a node no longer
    /// offers the item (the quest has enough) or after a few nodes.
    /// </summary>
    private async Task GatherQuestItemsAsync(RepeatableQuest quest, uint jobId, int sequence, CancellationToken cancellationToken)
    {
        var item = quest.GatherItemByJob[jobId];
        var points = quest.GatherPointsByJob.GetValueOrDefault(jobId) ?? [];
        if (points.Count == 0)
            throw new ProgressionException($"任务 {quest.Name} 没有{JobNames.Name(jobId)}的采集点数据。");
        await SwitchJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        var markers = await _game.Field.ReadQuestMarkersAsync(quest.QuestId, cancellationToken).ConfigureAwait(false);
        var issuer = quest.Issuer?.NpcId ?? 0;
        var areas = markers.Where(static m => m.TerritoryId != 0)
            .Select(m => new QuestNpcLocation(0, "采集区域", m.TerritoryId, m.Position))
            .Concat((quest.StepTargets.GetValueOrDefault(sequence) ?? []).Where(t => t.NpcId != issuer))
            .ToList();
        _log.Information($"[Quest] {quest.Name}: gather {item} at points [{string.Join(",", points)}], {areas.Count} areas.");
        var nodes = 0;
        // Already next to the quest's nodes (Questionable got stuck there): no trip. Then the nearest
        // area first; the markers of the quest's other jobs are among them.
        var stops = new List<QuestNpcLocation?> { null };
        var distances = new Dictionary<QuestNpcLocation, float>();
        foreach (var area in areas)
            distances[area] = await _game.DistanceToAsync(area.TerritoryId, area.Position, cancellationToken).ConfigureAwait(false) ?? float.MaxValue;
        // Known node positions beat the map markers, which also show the quest's other jobs and talks.
        var library = await QuestPaths.GetAsync().ConfigureAwait(false);
        if (library.GatheringPoints.FirstOrDefault(p => p.Groups.Any(g => g.Nodes.Any(n => points.Contains(n.Target)))) is { } known
            && known.TravelSteps.LastOrDefault()?.Territory is { } territory
            && known.Groups.SelectMany(static g => g.Nodes).SelectMany(static n => n.Locations).FirstOrDefault() is { } first)
            stops.Add(new QuestNpcLocation(0, "采集区域", territory, first.Position));
        stops.AddRange(areas.OrderBy(a => distances[a]));
        foreach (var area in stops)
        {
            if (area is not null)
            {
                _log.Information($"[Quest] {quest.Name}: area {area.TerritoryId} {area.Position:0}.");
                try
                {
                    await GoToQuestNpcAsync(area, cancellationToken).ConfigureAwait(false);
                }
                catch (ProgressionException ex)
                {
                    Report($"{quest.Name}：{ex.Message}");
                    continue;
                }
            }

            for (var miss = 0; miss < 3 && nodes < 10;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = (await _game.Field.FindAsync(points.ToArray(), null, 120f, cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(static o => o.Targetable);
                if (found is null)
                {
                    if (area is null)
                        break;
                    miss++;
                    await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (found.Distance > 3f && _navigator() is { } navigator)
                    await navigator.TravelTo(found.Position, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!await _game.Field.InteractAsync(found.GameObjectId, cancellationToken).ConfigureAwait(false))
                {
                    miss++;
                    continue;
                }

                if (!await _game.WaitAddonAsync(QuestFieldDriver.GatheringAddon, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
                {
                    _log.Warning($"[Quest] {quest.Name}: node {found.BaseId} did not open ({found.Distance:0.0} y).");
                    miss++;
                    continue;
                }

                var swings = await _game.Field.GatherItemAtOpenNodeAsync(item, cancellationToken).ConfigureAwait(false);
                await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                if (swings < 0)
                {
                    Report($"{quest.Name}：{ItemName(item)} 采够了");
                    return;
                }

                nodes++;
                Report($"{quest.Name}：采集 {ItemName(item)}（第 {nodes} 个采集点）");
                // The objective is done when the quest's map markers point somewhere else.
                var after = await _game.Field.ReadQuestMarkersAsync(quest.QuestId, cancellationToken).ConfigureAwait(false);
                if (!after.Select(static m => m.Position).ToHashSet().SetEquals(markers.Select(static m => m.Position)))
                {
                    Report($"{quest.Name}：{ItemName(item)} 采够了");
                    return;
                }
            }

            if (nodes > 0)
                return;
        }

        if (nodes == 0)
            throw new ProgressionException($"任务 {quest.Name} 的采集区域里没找到采集点。");
    }
}
