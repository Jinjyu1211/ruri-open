using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Automation;
using Ruri.Core.Catalog;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// Crafter / gatherer leveling: re-plans after every step with <see cref="DohDolLevelingPlanner"/>
/// from fresh game state (level, quest log), so a failed or interrupted step never leaves the
/// run believing something happened that did not.
/// </summary>
internal sealed partial class ProgressionHub
{
    private const int MaxStepsPerJob = 400;
    private static readonly TimeSpan QuestTimeout = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan QuestIdleGrace = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CosmicSlice = TimeSpan.FromHours(3);
    private static readonly TimeSpan CosmicGrace = TimeSpan.FromMinutes(5);

    public async Task<string> RunDohDolLevelingAsync(DohDolLevelingSettings settings, bool buyGear, CancellationToken cancellationToken)
    {
        if (settings.Jobs.Count == 0)
            throw new ProgressionException("请先选择要练级的职业。");
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var results = new List<string>();
        foreach (var job in settings.Jobs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                results.Add(await LevelJobAsync(job, settings, buyGear, catalogs, cancellationToken).ConfigureAwait(false));
            }
            catch (ProgressionException ex)
            {
                results.Add($"{JobNames.Name(job)}：{ex.Message}");
                Report(results[^1]);
            }
        }

        var summary = string.Join("\n", results);
        Report(results.Count == 0 ? "练级结束。" : results[^1]);
        return summary;
    }

    private async Task<string> LevelJobAsync(
        uint job, DohDolLevelingSettings settings, bool buyGear, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        var name = JobNames.Name(job);
        // Previous quests outside the book (main scenario before the trade lines) are read too.
        var jobQuests = Book.ForJob(job).SelectMany(static quest => quest.PreviousQuestIds.Append(quest.QuestId)).Distinct().ToArray();
        var skipped = new HashSet<uint>();
        var prepared = new HashSet<uint>();
        var lastGearCheck = 0;
        DohDolStep? previous = null;
        var previousLevel = -1;
        var repeats = 0;
        string? cosmicOff = null;
        for (var step = 0; step < MaxStepsPerJob; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var level = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);
            var completed = await _game.ReadCompletedQuestsAsync(jobQuests, cancellationToken).ConfigureAwait(false);
            var cosmicReason = cosmicOff
                ?? (level >= 10 && settings.UseCosmic ? await CosmicBlockerAsync(job, cancellationToken).ConfigureAwait(false) : "未启用");
            var state = new DohDolJobState
            {
                ClassJobId = job,
                Level = level,
                CompletedQuests = completed,
                EarlyRequiredQuests = catalogs.EarlyRequiredQuests,
                SkippedQuests = skipped,
                LastGearCheckLevel = buyGear ? lastGearCheck : int.MaxValue / 2,
                CosmicAvailable = cosmicReason is null,
            };
            var next = DohDolLevelingPlanner.Next(Book, settings with { GearCheckEveryLevels = buyGear ? settings.GearCheckEveryLevels : 0 }, state);
            Report(next.Reason);
            if (next.Kind == DohDolStepKind.Done)
                return next.Reason;

            // The same step at the same level again and again is not making progress.
            repeats = previous is not null && previous.Kind == next.Kind && previous.Quest?.QuestId == next.Quest?.QuestId && previousLevel == level
                ? repeats + 1
                : 0;
            previous = next;
            previousLevel = level;
            if (repeats >= DohDolLevelingPlanner.RepeatLimit(next.Kind))
            {
                if (next.Quest is { } stuckQuest)
                {
                    skipped.Add(stuckQuest.QuestId);
                    continue;
                }

                return $"{name} {level} 级：「{next.Reason}」重复多次没有升级，停止这个职业。";
            }

            switch (next.Kind)
            {
                case DohDolStepKind.UnlockJob:
                case DohDolStepKind.ClassQuest:
                    if (await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false)
                        && await _cosmic.HasMissionAsync(cancellationToken).ConfigureAwait(false))
                        return $"{name} {level} 级：要去做「{next.Quest!.Name}」，但宇宙探索的任务还没结束；先完成或放弃它。";
                    if (next.Quest!.IsTrade)
                        await PrepareTradeQuestsAsync(job, level, completed, skipped, prepared, cancellationToken).ConfigureAwait(false);
                    if (!await DoClassQuestAsync(next.Quest!, job, level, cancellationToken).ConfigureAwait(false))
                        skipped.Add(next.Quest!.QuestId);
                    break;
                case DohDolStepKind.GearCheck:
                    lastGearCheck = level;
                    if (await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false))
                    {
                        // Buying would teleport off the planet in the middle of cosmic leveling.
                        Report($"{name} {level} 级：在宇宙探索星球上，这次不去 NPC 买装备。");
                        break;
                    }

                    await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
                    await UpgradeGearAsync(job, level, cancellationToken).ConfigureAwait(false);
                    break;
                case DohDolStepKind.FreeCraft:
                    if (await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false))
                        return $"{name} {level} 级：要普通制作，但现在在宇宙探索星球上（{cosmicOff ?? "宇宙探索不能用"}）；先离开星球或解决宇宙探索的问题。";
                    await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
                    await FreeCraftAsync(job, level, DohDolLevelingPlanner.FreeCraftBatch(settings.CraftBatch, repeats), cancellationToken).ConfigureAwait(false);
                    break;
                case DohDolStepKind.FreeGather:
                    if (await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false))
                        return $"{name} {level} 级：要普通采集，但现在在宇宙探索星球上（{cosmicOff ?? "宇宙探索不能用"}）；先离开星球或解决宇宙探索的问题。";
                    await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
                    await FreeGatherAsync(catalogs, job, level, settings.GatherBatch, cancellationToken).ConfigureAwait(false);
                    break;
                case DohDolStepKind.Cosmic:
                    await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
                    var stopAt = Math.Min(settings.TargetLevel,
                        buyGear && settings.GearCheckEveryLevels > 0 ? level + settings.GearCheckEveryLevels : DohDolLevelingPlanner.MaxLevel);
                    stopAt = DohDolLevelingPlanner.NextStopLevel(Book, settings, state, stopAt);
                    try
                    {
                        await CosmicLevelAsync(job, level, stopAt, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ProgressionException ex)
                    {
                        // No cosmic for this job this run: keep leveling by crafting / gathering.
                        cosmicOff = ex.Message;
                        Report($"{ex.Message}；改为普通制作/采集练级。");
                    }

                    break;
            }
        }

        return $"{name}：步骤数达到上限，停止。";
    }

    /// <summary>
    /// Test hook for the cosmic stage: switch job, start cosmic in leveling mode, let it run for
    /// <paramref name="seconds"/>, stop it and report what happened (mode restored afterwards).
    /// </summary>
    public async Task<string> TestCosmicStageAsync(uint job, int seconds, CancellationToken cancellationToken)
    {
        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        if (await _cosmic.CanStartAsync(cancellationToken).ConfigureAwait(false) is { } reason)
            return $"{JobNames.Name(job)}：宇宙探索不能开始：{reason}";
        if (!await _cosmic.StartLevelingAsync(cancellationToken).ConfigureAwait(false))
            return $"{JobNames.Name(job)}：宇宙探索没有启动。";
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Clamp(seconds, 5, 3600));
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                if (!await _cosmic.IsRunningAsync(cancellationToken).ConfigureAwait(false))
                    return $"{JobNames.Name(job)}：宇宙探索在 {seconds} 秒内自己停了（看宇宙探索的停止原因）。";
            }

            return $"{JobNames.Name(job)}：宇宙探索练级模式运行了 {seconds} 秒，已停止并恢复原模式。";
        }
        finally
        {
            await _cosmic.StopAsync("练级测试结束", !cancellationToken.IsCancellationRequested, CosmicGrace, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<string?> CosmicBlockerAsync(uint job, CancellationToken cancellationToken)
    {
        if (await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) != job)
        {
            // The check reads the current job; it is repeated after the switch in CosmicLevelAsync.
            return await _cosmic.CanStartAsync(cancellationToken).ConfigureAwait(false) is { } reason
                   && !reason.Contains("职业", StringComparison.Ordinal)
                ? reason
                : null;
        }

        return await _cosmic.CanStartAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CosmicLevelAsync(uint job, int level, int stopAt, CancellationToken cancellationToken)
    {
        if (await _cosmic.CanStartAsync(cancellationToken).ConfigureAwait(false) is { } reason)
            throw new ProgressionException($"宇宙探索不能开始：{reason}");
        Report($"{JobNames.Name(job)} {level} 级：宇宙探索练级，到 {stopAt} 级暂停检查任务/装备");
        if (!await _cosmic.StartLevelingAsync(cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("宇宙探索没有启动。");
        var deadline = DateTime.UtcNow + CosmicSlice;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                var now = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);
                if (now >= stopAt)
                    return;
                if (!await _cosmic.IsRunningAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (now == level)
                        throw new ProgressionException("宇宙探索自己停了，等级没有变化（看宇宙探索页的停止原因）。");
                    return;
                }
            }
        }
        finally
        {
            // Let the running mission finish so no synthesis is left half done; an emergency stop
            // (cancelled token) stops at once.
            await _cosmic.StopAsync("练级：阶段结束", !cancellationToken.IsCancellationRequested, CosmicGrace, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<bool> DoClassQuestAsync(ClassQuest quest, uint job, int level, CancellationToken cancellationToken)
    {
        if (await WhyTradeQuestNotOfferedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false) is { } closed)
        {
            Report($"「{quest.Name}」现在接不到：{closed}；跳过这个任务。");
            return false;
        }

        // What can be had before accepting comes first (crafters make it, gatherers gather it); what needs a
        // material or a node the quest opens is done by the quest engine on the way.
        try
        {
            if (JobNames.IsCrafter(job))
            {
                var catalogs = await _catalogTask.ConfigureAwait(false);
                if (await MakeQuestItemsAsync(quest, job, catalogs, cancellationToken).ConfigureAwait(false) is { } problem)
                {
                    Report($"准备「{quest.Name}」的上交物品失败：{problem}；跳过这个任务。");
                    return false;
                }
            }
            else
            {
                await GatherQuestTurnInsAsync(quest, job, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ProgressionException ex)
        {
            Report($"准备「{quest.Name}」的上交物品失败：{ex.Message}；跳过这个任务。");
            return false;
        }

        // Class quests are accepted and handed in on the class's own job.
        if (level > 0)
            await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        if (await RunWithEngineAsync(quest.QuestId, quest.Name, cancellationToken).ConfigureAwait(false) is { } engineResult)
            return engineResult;
        if (!_questionable.GetStatus().Available)
            throw new ProgressionException($"ruri 没有职业任务「{quest.Name}」的路径，Questionable 也没装或没启用。");
        var shortId = (quest.QuestId - 0x10000).ToString();
        Report($"Questionable：开始职业任务「{quest.Name}」（{quest.Level} 级）");
        var begin = await _questionable.BeginQuestAsync(shortId, cancellationToken).ConfigureAwait(false);
        if (begin.Disposition != AutomationDisposition.Completed)
        {
            Report($"Questionable 没有开始「{quest.Name}」：{begin.Detail}；跳过。");
            return false;
        }

        return await WaitForQuestAsync(quest.QuestId, quest.Name, shortId, cancellationToken).ConfigureAwait(false);
    }

    private async Task GatherQuestTurnInsAsync(ClassQuest quest, uint job, CancellationToken cancellationToken)
    {
        var hasPath = await QuestPathAsync(quest.QuestId).ConfigureAwait(false) is not null;
        if (hasPath && await Journal.IsQuestAcceptedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false))
            return;
        foreach (var turnIn in quest.TurnIns)
        {
            // Quest items (古代生物的皮肤碎片 …) grow only at nodes the accepted quest opens.
            if (hasPath && !QuestItemPreparation.CanGatherNow(turnIn.ItemId, SourcesOf))
                continue;
            var missing = turnIn.Count - await BagCountAsync(turnIn.ItemId, cancellationToken).ConfigureAwait(false);
            if (missing <= 0)
                continue;
            Report($"「{quest.Name}」需要 {ItemName(turnIn.ItemId)} ×{turnIn.Count}，还差 {missing}");
            await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
            await GatherAsync(turnIn.ItemId, missing, collectable: false, 0, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UpgradeGearAsync(uint job, int level, CancellationToken cancellationToken)
    {
        if (!_gear.IsInitialized)
        {
            Report("装备数据还没读完，跳过这次装备检查。");
            return;
        }

        var equipped = await _game.ReadEquippedAsync(_gear, cancellationToken).ConfigureAwait(false);
        var upgrades = GearUpgradePlanner.Plan(_gear, job, level, equipped);
        if (upgrades.Count == 0)
        {
            Report($"{JobNames.Name(job)} {level} 级：NPC 没有更好的装备。");
            return;
        }

        var ring = 0;
        var changed = new HashSet<int>();
        foreach (var upgrade in upgrades)
        {
            try
            {
                Report($"购买并换上 {upgrade.Item.Name}（{upgrade.Slot}，属性 +{upgrade.ScoreGain}）");
                if (await _game.ReadItemCountAsync(upgrade.Item.ItemId, false, cancellationToken).ConfigureAwait(false) <= 0
                    && await _game.ReadItemCountAsync(upgrade.Item.ItemId, true, cancellationToken).ConfigureAwait(false) <= 0)
                    await BuyAsync(upgrade.Item.ItemId, 1, cancellationToken).ConfigureAwait(false);
                var ringIndex = upgrade.Slot == GearSlot.Ring ? RingSlotFor(equipped, upgrade, ref ring) : 0;
                if (await _game.EquipAsync(upgrade.Item.ItemId, upgrade.Slot, ringIndex, cancellationToken).ConfigureAwait(false))
                    changed.Add(GearsetSavePolicy.SlotIndex(upgrade.Slot, ringIndex));
                else
                    _log.Warning($"[Leveling] Equip of {upgrade.Item.Name} was not confirmed.");
            }
            catch (ProgressionException ex)
            {
                Report($"{upgrade.Item.Name}：{ex.Message}");
            }
        }

        if (changed.Count == 0)
            return;
        // Only into the job's own set, and only the pieces put on here may differ from it.
        var now = await _game.ReadEquippedAsync(_gear, cancellationToken).ConfigureAwait(false);
        var (setId, _) = await _game.FindGearsetAsync(job, cancellationToken).ConfigureAwait(false);
        var saved = setId >= 0
                    && await _game.SaveGearsetAsync(setId, cancellationToken, GearsetSavePolicy.Replacements(equipped, now, changed)).ConfigureAwait(false);
        Report(saved
            ? $"换上 {changed.Count} 件新装备，已保存到套装 {setId + 1}。"
            : $"换上 {changed.Count} 件新装备；没有存进套装（没有{JobNames.Name(job)}的套装，或身上其他部件和套装不一样）。");
    }

    private static int RingSlotFor(IReadOnlyList<EquippedPiece> equipped, GearUpgrade upgrade, ref int used)
    {
        var rings = equipped.Where(static piece => piece.Slot == GearSlot.Ring).ToArray();
        for (var index = 0; index < rings.Length && index < 2; index++)
        {
            if (rings[index].ItemId == upgrade.CurrentItemId && (used & (1 << index)) == 0)
            {
                used |= 1 << index;
                return index;
            }
        }

        var free = (used & 1) == 0 ? 0 : 1;
        used |= 1 << free;
        return free;
    }

    private async Task FreeCraftAsync(uint job, int level, int batch, CancellationToken cancellationToken)
    {
        var pick = FreeLevelingPicker.Pick(CraftCandidates(job), level)
            ?? throw new ProgressionException($"{JobNames.Name(job)} {level} 级没有可做的配方。");
        Report($"{JobNames.Name(job)} {level} 级：制作 {pick.Name}（{pick.Level} 级配方）×{batch}");
        await CraftAsync(pick.ItemId, pick.RecipeId, job, Math.Max(1, batch), hq: false, collectable: false, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task FreeGatherAsync(ProgressionCatalogs catalogs, uint job, int level, int batch, CancellationToken cancellationToken)
    {
        var pick = catalogs.GatheringLog
            .Where(entry => entry.ClassJobId == job && entry.Level <= level && entry.Level > 0 && entry.HasKnownNode
                && !entry.TimedOnly && !entry.Hidden && !entry.NeedsFolklore && !entry.Collectable
                && entry.ItemId is not (>= 2 and <= 19))
            .OrderByDescending(static entry => entry.Level)
            .ThenBy(static entry => entry.ItemId)
            .FirstOrDefault()
            ?? throw new ProgressionException($"{JobNames.Name(job)} {level} 级没有可采集的普通素材。");
        Report($"{JobNames.Name(job)} {level} 级：采集 {pick.Name}（{pick.Level} 级）×{batch}");
        await GatherAsync(pick.ItemId, Math.Max(1, batch), collectable: false, 0, cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyList<FreeLevelingPicker.Candidate>? _craftCandidateCache;
    private uint _craftCandidateJob;

    /// <summary>
    /// Normal recipes of the job (no master book, no expert, no specialist, no quest gate),
    /// scored by the NPC price of their materials (crystals free). Untradable products are quest
    /// and society deliveries whose materials cannot be bought; a material counts as sold only
    /// when the planner may really buy it (open shop, known place outside the housing wards).
    /// </summary>
    private IReadOnlyList<FreeLevelingPicker.Candidate> CraftCandidates(uint job)
    {
        if (_craftCandidateCache is { } cached && _craftCandidateJob == job)
            return cached;
        var list = new List<FreeLevelingPicker.Candidate>();
        foreach (var recipe in _data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>())
        {
            if (recipe.CraftType.RowId + 8 != job || recipe.ItemResult.RowId == 0 || recipe.RecipeLevelTable.RowId == 0
                || recipe.SecretRecipeBook.RowId != 0 || recipe.IsExpert || recipe.IsSpecializationRequired
                || recipe.Quest.RowId != 0 || recipe.ItemResult.Value.AlwaysCollectable
                || recipe.ItemResult.Value.IsUntradable || recipe.ItemRequired.RowId != 0 || recipe.StatusRequired.RowId != 0)
                continue;
            var cost = 0;
            var buyable = true;
            for (var index = 0; index < recipe.Ingredient.Count; index++)
            {
                var ingredient = recipe.Ingredient[index].RowId;
                var amount = recipe.AmountIngredient[index];
                if (ingredient == 0 || amount == 0 || ingredient is >= 2 and <= 19)
                    continue;
                if (_vendors.BestGilOffer(ingredient) is { RequiresUnlock: false, HasLocation: true, IsHousingDistrict: false } offer)
                {
                    cost += (int)Math.Min(1_000_000m, offer.GilUnitPrice ?? 1_000_000m) * amount;
                }
                else
                {
                    buyable = false;
                    cost += 10_000;
                }
            }

            list.Add(new FreeLevelingPicker.Candidate(
                recipe.ItemResult.RowId, recipe.RowId, ItemName(recipe.ItemResult.RowId),
                recipe.RecipeLevelTable.Value.ClassJobLevel, cost, buyable));
        }

        _craftCandidateCache = list;
        _craftCandidateJob = job;
        return list;
    }
}
