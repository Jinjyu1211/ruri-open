using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Inventory;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 精选 (aetherial reduction of collectables) and 分解 (desynthesis), one slot at a time with the
/// slot checked before and after.
/// Pending manual validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    private HashSet<uint>? _armoireItems;

    public IReadOnlyList<BagCarePick> LastReductionPreview { get; private set; } = [];

    public IReadOnlyList<BagCarePick> LastDesynthPreview { get; private set; } = [];

    private BagCareDriver BagCare => _game.BagCare;

    /// <summary>What recent task runs brought in and is still all theirs; empty when the ledger cannot be read.</summary>
    private async Task<IReadOnlySet<BagKey>> ReadGainedAsync(CancellationToken cancellationToken)
    {
        if (!await UseLedgerAsync(cancellationToken).ConfigureAwait(false))
            return new HashSet<BagKey>();
        var owned = await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false);
        Ledger.Reconcile(owned);
        return Ledger.Current(owned).Select(static g => g.Key).ToHashSet();
    }

    /// <summary>Items orders / hand-ins still need: the keep list of the page plus the workbench's.</summary>
    private async Task<HashSet<uint>> ReductionProtectedAsync(IReadOnlyCollection<uint> keepItems, CancellationToken cancellationToken)
    {
        var keep = keepItems.ToHashSet();
        if (GainKeepItems is { } read)
            keep.UnionWith(await read(cancellationToken).ConfigureAwait(false));
        return keep;
    }

    public Task<string> DescribeBagCareAsync(CancellationToken cancellationToken) => BagCare.DescribeAsync(cancellationToken);

    private async Task<IReadOnlyList<BagCareItem>> ReadBagCareItemsAsync(bool includeArmoury, CancellationToken cancellationToken)
    {
        var slots = await BagCare.ReadSlotsAsync(includeArmoury, cancellationToken).ConfigureAwait(false);
        var gearsets = await _game.ReadGearsetItemIdsAsync(cancellationToken).ConfigureAwait(false);
        _armoireItems ??= _data.GetExcelSheet<Lumina.Excel.Sheets.Cabinet>().Select(static row => row.Item.RowId).Where(static id => id != 0).ToHashSet();
        var sheet = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        var items = new List<BagCareItem>();
        foreach (var slot in slots)
        {
            if (sheet.GetRowOrDefault(slot.ItemId) is not { } row)
                continue;
            items.Add(new BagCareItem
            {
                ItemId = slot.ItemId,
                Name = row.Name.ExtractText(),
                Container = slot.Container,
                Slot = slot.Slot,
                Quantity = slot.Quantity,
                Hq = slot.Hq,
                Collectable = slot.Collectable,
                MateriaCount = slot.MateriaCount,
                Crest = slot.Crest,
                InGearset = gearsets.Contains(slot.ItemId),
                Reducible = row.AetherialReduce != 0,
                Desynthable = row.Desynth != 0,
                DesynthJob = row.ClassJobRepair.RowId,
                ItemLevel = (int)row.LevelItem.RowId,
                UniqueOrUntradable = row.IsUnique || row.IsUntradable,
                ArmoireItem = _armoireItems.Contains(slot.ItemId),
            });
        }

        return items;
    }

    // ---------------- 精选 ----------------

    private async Task<IReadOnlyList<BagCarePick>> PickReductionAsync(
        IReadOnlyCollection<uint> keepItems, IReadOnlyCollection<uint> selected, CancellationToken cancellationToken)
        => BagCarePolicy.Reduction(
            await ReadBagCareItemsAsync(false, cancellationToken).ConfigureAwait(false),
            await ReductionProtectedAsync(keepItems, cancellationToken).ConfigureAwait(false),
            selected.ToHashSet(),
            await ReadGainedAsync(cancellationToken).ConfigureAwait(false));

    public async Task<string> PreviewReductionAsync(IReadOnlyCollection<uint> keepItems, IReadOnlyCollection<uint> selected, CancellationToken cancellationToken)
    {
        var picks = await PickReductionAsync(keepItems, selected, cancellationToken).ConfigureAwait(false);
        LastReductionPreview = picks;
        var go = picks.Where(static p => p.Skip is null).ToArray();
        var skipped = picks.Where(static p => p.Skip is not null)
            .GroupBy(static p => (p.Item.Name, p.Skip)).Select(static g => $"{g.Key.Name}×{g.Count()}（{g.Key.Skip}）").ToArray();
        return (go.Length == 0 ? "没有要精选的收藏品。" : $"会精选 {go.Length} 个：" + string.Join("、", go.GroupBy(static p => p.Item.Name).Select(static g => $"{g.Key}×{g.Count()}")) + "。")
               + (skipped.Length == 0 ? string.Empty : "不精选：" + string.Join("、", skipped) + "。");
    }

    /// <param name="limit">At most this many (a test run takes one).</param>
    public async Task<string> RunReductionAsync(
        IReadOnlyCollection<uint> keepItems, IReadOnlyCollection<uint> selected, CancellationToken cancellationToken, int limit = int.MaxValue)
    {
        if (!await BagCare.CanActAsync(cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("现在不能精选（骑乘、战斗、制作或采集中）。");
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        var done = 0;
        string? problem = null;
        try
        {
            for (var round = 0; round < 200 && done < limit; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var picks = await PickReductionAsync(keepItems, selected, cancellationToken).ConfigureAwait(false);
                LastReductionPreview = picks;
                var next = picks.FirstOrDefault(static p => p.Skip is null)?.Item;
                if (next is null)
                    break;
                if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < 2)
                {
                    problem = "背包空格不够（精选至少要 2 格）";
                    break;
                }

                if (!await OpenSelectorAsync(BagCareDriver.PurifySelectorAddon, BagCareDriver.ReductionAction, cancellationToken).ConfigureAwait(false))
                    throw new ProgressionException("精选窗口没有打开（任务「生命、精选，另一个答案」做过了吗？）。");
                Report($"精选 {next.Name}（第 {done + 1} 个）");
                // The window fills its list a moment after it shows; nothing is sent until the slot is in it.
                var sent = false;
                for (var i = 0; i < 8 && !sent; i++)
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                    sent = await BagCare.ReduceAsync(next.Container, next.Slot, next.ItemId, cancellationToken).ConfigureAwait(false);
                }

                if (!sent
                    || !await WaitSlotChangedAsync(next, BagCareDriver.PurifyResultAddon).ConfigureAwait(false))
                {
                    problem = $"精选 {next.Name} 没有生效";
                    _log.Warning($"[BagCare] {problem}：{await BagCare.DescribeAsync(CancellationToken.None).ConfigureAwait(false)}");
                    break;
                }

                done++;
                _log.Information($"[BagCare] 精选了 {next.Name}（{next.Container}/{next.Slot}）。");
            }
        }
        finally
        {
            // Also after a stop: the windows ruri opened are closed.
            await CloseBagCareAsync(BagCareDriver.PurifyResultAddon, BagCareDriver.PurifySelectorAddon).ConfigureAwait(false);
        }

        var text = (done == 0 ? "没有精选任何物品。" : $"精选了 {done} 个收藏品。") + (problem is null ? string.Empty : $"停下来：{problem}。");
        Report(text);
        return text;
    }

    /// <summary>Waits out an animation already running, then closes the given windows (never cancelled).</summary>
    private async Task CloseBagCareAsync(params string[] addons)
    {
        try
        {
            for (var i = 0; i < 40 && await BagCare.IsBusyAsync(CancellationToken.None).ConfigureAwait(false); i++)
                await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
            foreach (var addon in addons)
            {
                if (await BagCare.CloseAsync(addon, CancellationToken.None).ConfigureAwait(false))
                    await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"[BagCare] 关窗口失败：{ex.Message}");
        }
    }

    // ---------------- 分解 ----------------

    public async Task<string> PreviewDesynthAsync(DesynthRules rules, CancellationToken cancellationToken)
    {
        rules = rules with { Gained = await ReadGainedAsync(cancellationToken).ConfigureAwait(false) };
        var levels = await BagCare.ReadDesynthLevelsAsync(cancellationToken).ConfigureAwait(false);
        var picks = BagCarePolicy.Desynthesis(await ReadBagCareItemsAsync(true, cancellationToken).ConfigureAwait(false), rules,
            job => levels.GetValueOrDefault(job));
        LastDesynthPreview = picks;
        var go = picks.Count(static p => p.Skip is null);
        return $"会分解 {go} 件，跳过 {picks.Count - go} 件。";
    }

    /// <param name="limit">At most this many (a test run takes one).</param>
    public async Task<string> RunDesynthAsync(DesynthRules rules, CancellationToken cancellationToken, int limit = int.MaxValue)
    {
        if (!await BagCare.CanActAsync(cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("现在不能分解（骑乘、战斗、制作或采集中）。");
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        var levels = await BagCare.ReadDesynthLevelsAsync(cancellationToken).ConfigureAwait(false);
        var refused = new HashSet<(int, int)>();
        var done = 0;
        string? problem = null;
        try
        {
            for (var round = 0; round < 300 && done < limit; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rules = rules with { Gained = await ReadGainedAsync(cancellationToken).ConfigureAwait(false) };
                var picks = BagCarePolicy.Desynthesis(await ReadBagCareItemsAsync(true, cancellationToken).ConfigureAwait(false), rules,
                    job => levels.GetValueOrDefault(job));
                LastDesynthPreview = picks;
                var next = picks.FirstOrDefault(p => p.Skip is null && !refused.Contains((p.Item.Container, p.Item.Slot)))?.Item;
                if (next is null)
                    break;
                if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < Math.Max(1, rules.MinFreeSlots))
                {
                    problem = $"背包空格少于 {Math.Max(1, rules.MinFreeSlots)}";
                    break;
                }

                if (!await OpenSelectorAsync(BagCareDriver.SalvageSelectorAddon, BagCareDriver.DesynthesisAction, cancellationToken).ConfigureAwait(false))
                    throw new ProgressionException("分解窗口没有打开（分解解锁了吗？）。");
                Report($"分解 {next.Name}（第 {done + 1} 件）");
                if (!await BagCare.SalvageAsync(next.Container, next.Slot, next.ItemId, next.Hq, cancellationToken).ConfigureAwait(false)
                    || !await SalvageAskedAsync(cancellationToken).ConfigureAwait(false))
                {
                    problem = $"分解 {next.Name}：确认窗口没有出现";
                    _log.Warning($"[BagCare] {problem}：{await BagCare.DescribeAsync(CancellationToken.None).ConfigureAwait(false)}");
                    break;
                }

                var confirmed = false;
                for (var i = 0; i < 6 && !confirmed; i++)
                {
                    // Another plugin may press it first (seen live 2026-11-24).
                    if (confirmed = await SalvageRunsAsync(cancellationToken).ConfigureAwait(false))
                        break;
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                    confirmed = await BagCare.ConfirmSalvageAsync(next.Container, next.Slot, next.ItemId, cancellationToken).ConfigureAwait(false);
                }

                if (!confirmed)
                {
                    // A warning the player must tick: never ticked by ruri.
                    _log.Information($"[BagCare] {next.Name} 的确认按钮没按：{await BagCare.DescribeAsync(cancellationToken).ConfigureAwait(false)}");
                    await BagCare.CloseAsync(BagCareDriver.SalvageDialogAddon, cancellationToken).ConfigureAwait(false);
                    refused.Add((next.Container, next.Slot));
                    Report($"分解 {next.Name}：确认按钮不能按（有警告要勾，或勾着批量分解），跳过");
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!await WaitSlotChangedAsync(next, BagCareDriver.SalvageResultAddon).ConfigureAwait(false))
                {
                    problem = $"分解 {next.Name} 没有生效";
                    _log.Warning($"[BagCare] {problem}：{await BagCare.DescribeAsync(CancellationToken.None).ConfigureAwait(false)}");
                    break;
                }

                done++;
                _log.Information($"[BagCare] 分解了 {next.Name}（{next.Container}/{next.Slot}）。");
            }
        }
        finally
        {
            await CloseBagCareAsync(BagCareDriver.SalvageDialogAddon, BagCareDriver.SalvageResultAddon, BagCareDriver.SalvageSelectorAddon).ConfigureAwait(false);
        }

        var text = (done == 0 ? "没有分解任何物品。" : $"分解了 {done} 件。") + (problem is null ? string.Empty : $"停下来：{problem}。");
        Report(text);
        return text;
    }

    /// <summary>The confirmation is there, or the desynthesis already runs.</summary>
    private async Task<bool> SalvageAskedAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 40; i++)
        {
            if (await BagCare.IsReadyAsync(BagCareDriver.SalvageDialogAddon, cancellationToken).ConfigureAwait(false)
                || await SalvageRunsAsync(cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<bool> SalvageRunsAsync(CancellationToken cancellationToken)
        => await BagCare.IsBusyAsync(cancellationToken).ConfigureAwait(false)
           || await BagCare.IsReadyAsync(BagCareDriver.SalvageResultAddon, cancellationToken).ConfigureAwait(false);

    // ---------------- shared ----------------

    private async Task<bool> OpenSelectorAsync(string addon, uint action, CancellationToken cancellationToken)
    {
        if (await BagCare.IsReadyAsync(addon, cancellationToken).ConfigureAwait(false))
            return true;
        if (!await BagCare.UseGeneralActionAsync(action, cancellationToken).ConfigureAwait(false))
            return false;
        return await _game.WaitAddonAsync(addon, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the game is done with the slot (busy flag gone, result window closed) and the
    /// slot no longer holds the same count of the item. False on timeout. Already sent: a stop waits for it too.
    /// </summary>
    private async Task<bool> WaitSlotChangedAsync(BagCareItem item, string resultAddon)
    {
        var cancellationToken = CancellationToken.None;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        var changed = false;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            if (await BagCare.IsBusyAsync(cancellationToken).ConfigureAwait(false))
                continue;
            if (await BagCare.IsReadyAsync(resultAddon, cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                await BagCare.CloseAsync(resultAddon, cancellationToken).ConfigureAwait(false);
            }

            var (id, quantity) = await BagCare.ReadSlotAsync(item.Container, item.Slot, cancellationToken).ConfigureAwait(false);
            changed = id != item.ItemId || quantity < item.Quantity;
            if (changed && !await BagCare.IsReadyAsync(resultAddon, cancellationToken).ConfigureAwait(false))
                return true;
        }

        return changed;
    }
}
