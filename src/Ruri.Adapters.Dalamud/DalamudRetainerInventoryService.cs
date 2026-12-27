using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Ruri.Core.Inventory;
using Ruri.Core.Progression;

namespace Ruri.Adapters.Dalamud;

/// <summary>Outcome of one retainer organize / withdraw run (message in Chinese).</summary>
public sealed record RetainerRunResult(
    bool Success,
    string Message,
    int Entrusted,
    int Withdrawn,
    IReadOnlyList<string> Notes,
    IReadOnlyList<RetainerMaterialNeed> Shortfall)
{
    public static RetainerRunResult Fail(string message, IReadOnlyList<string>? notes = null)
        => new(false, message, 0, 0, notes ?? [], []);
}

/// <summary>
/// Retainer inventory work (整理 / 存入 / 取出 / 订单前取材料). The core primitive is moving one
/// slot between the player bag and the open retainer through the retainer context-menu
/// callback (<c>AgentRetainer.InventoryContextEvent.HandleCallback</c>, param 1 = entrust,
/// 0 = retrieve; FFXIVClientStructs MIT docs), re-checking the slot right before sending and
/// waiting for the slot to change afterwards. 合并同类 is done
/// stack by stack (the game's own button would also take protected items); sorting uses the native
/// /itemsort text command. Nothing here depends on DailyRoutines or AutoRetainer; while one of them
/// drives the retainers the run waits.
/// </summary>
public sealed class DalamudRetainerInventoryService
{
    private const uint CrystalCategory = 59;
    private const uint MateriaCategory = 58;
    private const uint MedicineCategory = 44;
    private const uint MealCategory = 46;

    private static readonly InventoryType[] PlayerContainers =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4, InventoryType.Crystals];

    private static readonly InventoryType[] RetainerContainers = [.. RetainerInventoryTracker.RetainerPages, InventoryType.RetainerCrystals];

    private readonly RetainerBellSession _session;
    private readonly IFramework _framework;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly RetainerInventoryTracker _tracker;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<uint, RetainerItemFacts?> _facts = new();
    private readonly Random _random = new();
    private HashSet<uint>? _repairMaterials;
    private volatile string _status = "空闲";

    public DalamudRetainerInventoryService(
        RetainerBellSession session, IDataManager data, IPluginLog log, RetainerInventoryTracker tracker)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _framework = session.Framework;
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public string Status => _status;

    /// <summary>Sort condition passed to /itemsort (both containers).</summary>
    public string SortCondition { get; set; } = "id asc";

    /// <summary>Item facts from the Item sheet (null for unknown items: never moved).</summary>
    public RetainerItemFacts? Facts(uint itemId)
        => _facts.GetOrAdd(itemId, id =>
        {
            var row = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(id);
            if (row is not { } item || id == 0)
                return null;
            _repairMaterials ??= _data.GetExcelSheet<Lumina.Excel.Sheets.ItemRepairResource>()
                .Select(static r => r.Item.RowId).Where(static i => i != 0).ToHashSet();
            var category = item.ItemUICategory.RowId;
            return new RetainerItemFacts(
                id,
                item.Name.ExtractText() is { Length: > 0 } name ? name : $"物品 {id}",
                category,
                item.IsUntradable,
                item.IsUnique,
                category == CrystalCategory,
                category is MedicineCategory or MealCategory,
                _repairMaterials.Contains(id),
                category == MateriaCategory)
            {
                StackSize = (int)item.StackSize,
            };
        });

    /// <summary>Retainer holdings as last observed (cache), with live availability when known. Framework thread.</summary>
    public IReadOnlyList<RetainerHolding> CachedHoldings()
    {
        var view = _tracker.ReadView();
        return view.RetainerInventories
            .Select(cache =>
            {
                var summary = view.Retainers.FirstOrDefault(r => r.RetainerId == cache.RetainerId);
                return new RetainerHolding(cache.RetainerId, summary?.Name ?? cache.RetainerName, summary?.Available ?? !view.RetainersKnown, cache.Items);
            })
            .Where(h => !view.RetainersKnown || view.Retainers.Any(r => r.RetainerId == h.RetainerId))
            .ToArray();
    }

    /// <summary>Retainers of the character that were never opened (no cached inventory). Framework thread.</summary>
    public IReadOnlyList<string> UncachedRetainers()
    {
        var view = _tracker.ReadView();
        return view.Retainers.Where(r => view.RetainerInventories.All(c => c.RetainerId != r.RetainerId))
            .Select(static r => r.Name).ToArray();
    }

    /// <summary>
    /// What <see cref="OrganizeAsync"/> would do now: bag and retainer list live, retainer contents as
    /// last seen. Opens nothing.
    /// </summary>
    public Task<RetainerOrganizePlan> PlanOrganizeAsync(RetainerOrganizeSettings settings, RetainerEntrustProtection protection, CancellationToken cancellationToken)
        => _framework.Run(() => PlanNow(settings, protection, _session.ReadRetainers(), new HashSet<ulong>()), cancellationToken);

    private RetainerOrganizePlan PlanNow(
        RetainerOrganizeSettings settings, RetainerEntrustProtection protection, IReadOnlyList<RetainerEntry> retainers, IReadOnlySet<ulong> done)
    {
        var holdings = CachedHoldings();
        // Before the bell was rung once this session the game lists no retainers: the last record stands in.
        var seats = retainers.Count > 0
            ? retainers.Select(static r => new RetainerSeat(r.RetainerId, r.Name, r.Available, r.FreeSlots)).ToArray()
            : holdings.Select(static h => new RetainerSeat(h.RetainerId, h.Name, true, RetainerEntry.Slots)).ToArray();
        return RetainerOrganizePlanner.Plan(ReadStacks(PlayerContainers), settings, protection, Facts,
            seats.Where(s => !done.Contains(s.RetainerId)).ToArray(), holdings);
    }

    // ---------------- runs ----------------

    /// <summary>
    /// Opens only the retainers the plan needs: put away by rules and merge, top the bag up, sort. After
    /// every retainer the rest is planned again from what is really there. With nothing to move but
    /// sorting switched on, every retainer is opened just to sort.
    /// </summary>
    public Task<RetainerRunResult> OrganizeAsync(RetainerOrganizeSettings settings, RetainerEntrustProtection protection, CancellationToken cancellationToken)
        => RunAsync("雇员整理", async (retainers, notes, token) =>
        {
            var entrusted = 0;
            var withdrawn = 0;
            var targets = settings.WithdrawTargets.Where(static t => t.ItemId != 0 && t.Quantity > 0)
                .Select(static t => new RetainerMaterialNeed(t.ItemId, t.HqOnly, t.Quantity)).ToArray();
            var done = new HashSet<ulong>();
            var ok = true;
            for (var round = 0; ok && round < retainers.Count; round++)
            {
                var plan = await _framework.Run(() => PlanNow(settings, protection, _session.ReadRetainers(), done), token).ConfigureAwait(false);
                if (round == 0)
                    notes.AddRange(plan.Skipped);
                if (plan.Visits.Count == 0)
                    break;
                var visit = plan.Visits[0];
                var retainer = retainers.FirstOrDefault(r => r.RetainerId == visit.RetainerId);
                done.Add(visit.RetainerId);
                if (retainer.RetainerId == 0)
                    continue;
                LogVisit(visit);
                ok = await InRetainerAsync(retainer, notes, async () =>
                {
                    var (put, confirmed) = await EntrustAsync(retainer, visit.Entrust, notes, token).ConfigureAwait(false);
                    entrusted += put;
                    if (!confirmed)
                        return false;
                    if (targets.Length > 0)
                    {
                        var (taken, fine) = await WithdrawHereAsync(retainer, targets, notes, token).ConfigureAwait(false);
                        withdrawn += taken;
                        if (!fine)
                            return false;
                    }

                    if (settings.SortAfterwards)
                        await SortAsync("retainer", token).ConfigureAwait(false);
                    return true;
                }, token).ConfigureAwait(false);
            }

            if (ok && done.Count == 0 && settings.SortAfterwards)
            {
                foreach (var retainer in retainers.Where(static r => r.Available))
                {
                    ok = await InRetainerAsync(retainer, notes, async () =>
                    {
                        await SortAsync("retainer", token).ConfigureAwait(false);
                        return true;
                    }, token).ConfigureAwait(false);
                    if (!ok)
                        break;
                    done.Add(retainer.RetainerId);
                }
            }

            if (ok && settings.SortAfterwards)
                await SortAsync("inventory", token).ConfigureAwait(false);
            if (!ok)
                return new RetainerRunResult(false, notes.LastOrDefault() ?? "雇员整理没有做完。", entrusted, withdrawn, notes, []);
            var bag = await _framework.Run(() => ReadStacks(PlayerContainers), token).ConfigureAwait(false);
            var shortfall = RetainerWithdrawPlanner.Shortfall(targets, (id, hq) => Count(bag, id, hq));
            return new RetainerRunResult(true, $"整理完成：打开 {done.Count} 个雇员，存入 {entrusted} 组，取出 {withdrawn} 组。", entrusted, withdrawn, notes, shortfall);
        }, cancellationToken);

    /// <summary>Test step: puts the smallest bag stack of one item into one retainer (nothing else) and leaves.</summary>
    public Task<RetainerRunResult> EntrustOneAsync(uint itemId, string retainerName, RetainerEntrustProtection protection, CancellationToken cancellationToken)
        => RunAsync("存入一组", async (retainers, notes, token) =>
        {
            var retainer = retainers.FirstOrDefault(r => r.Available && (retainerName.Length == 0 ? r.FreeSlots > 0 : r.Name == retainerName));
            if (retainer.RetainerId == 0)
                return RetainerRunResult.Fail("没有可用的雇员。");
            if (Facts(itemId) is not { } info)
                return RetainerRunResult.Fail("没有这个物品。");
            if (RetainerEntrustPlanner.ProtectionReason(info, protection) is { } reason)
                return RetainerRunResult.Fail($"{info.Name}：{reason}，不存。");
            var stacks = (await _framework.Run(() => ReadStacks(PlayerContainers), token).ConfigureAwait(false))
                .Where(s => s.ItemId == itemId && !s.Collectable).OrderBy(static s => s.Quantity).ToArray();
            if (stacks.Length == 0)
                return RetainerRunResult.Fail($"背包里没有 {info.Name}。");
            var put = 0;
            var ok = await InRetainerAsync(retainer, notes, async () =>
            {
                var (moved, confirmed) = await EntrustAsync(retainer, [new RetainerEntrustMove(stacks[0], info.Name)], notes, token).ConfigureAwait(false);
                put = moved;
                return confirmed;
            }, token).ConfigureAwait(false);
            return ok && put == 1
                ? new RetainerRunResult(true, $"已把 {info.Name}×{stacks[0].Quantity} 存入 {retainer.Name}。", put, 0, notes, [])
                : new RetainerRunResult(false, notes.LastOrDefault() ?? "没有存入。", put, 0, notes, []);
        }, cancellationToken);

    /// <summary>Opens one retainer, logs its menu, windows and a few slots, and leaves: checks every window step without moving anything.</summary>
    public Task<RetainerRunResult> DumpAsync(string retainerName, CancellationToken cancellationToken)
        => RunAsync("查看雇员窗口", async (retainers, notes, token) =>
        {
            foreach (var r in retainers)
                notes.Add($"{r.Name}：{(r.Available ? "可用" : "不可用")}，物品 {r.ItemCount}/{RetainerEntry.Slots}，出售 {r.MarketItemCount}/20");
            var retainer = retainers.FirstOrDefault(r => r.Available && (retainerName.Length == 0 || r.Name == retainerName));
            if (retainer.RetainerId == 0)
                return RetainerRunResult.Fail("没有可用的雇员。", notes);
            if (!await _session.EnterRetainerAsync(retainer, token).ConfigureAwait(false))
                return RetainerRunResult.Fail(_session.LastFailure, notes);
            notes.Add("菜单：" + string.Join(" / ", await _framework.Run(_session.ReadMenuEntries, token).ConfigureAwait(false)));
            if (!await _session.OpenItemManagementAsync(token).ConfigureAwait(false))
                return RetainerRunResult.Fail(_session.LastFailure, notes);
            notes.Add("道具管理窗口：" + await _session.DescribeWindowsAsync(token).ConfigureAwait(false));
            var held = await _framework.Run(() => ReadStacks(RetainerContainers), token).ConfigureAwait(false);
            notes.Add($"雇员物品 {held.Count} 格：" + string.Join("、", held.Take(8).Select(s => $"{s.Container}/{s.Slot} {Facts(s.ItemId)?.Name ?? s.ItemId.ToString()}×{s.Quantity}")));
            if (!await _session.LeaveRetainerAsync(token).ConfigureAwait(false))
                return RetainerRunResult.Fail(_session.LastFailure, notes);
            return new RetainerRunResult(true, "雇员窗口每一步都对，没有动任何物品。", 0, 0, notes, []);
        }, cancellationToken);

    private void LogVisit(RetainerOrganizeVisit visit)
        => _log.Information($"[RetainerInventory] {visit.Name}：存入 {string.Join("、", visit.Entrust.Select(static m => $"{m.Name}×{m.Stack.Quantity}"))}；"
                            + $"取出 {string.Join("、", visit.Withdraw.Select(a => $"{Facts(a.ItemId)?.Name ?? a.ItemId.ToString()}×{a.Quantity}"))}");

    /// <summary>
    /// Takes the bag's shortfall of <paramref name="needs"/> out of the retainers, opening as few as
    /// the cached inventories allow (and, with <paramref name="visitUncached"/>, every retainer that
    /// was never opened). Live retainer contents win over the cache; what is still missing is
    /// returned so the caller can buy / gather it.
    /// </summary>
    public Task<RetainerRunResult> WithdrawAsync(IReadOnlyList<RetainerMaterialNeed> needs, bool visitUncached, CancellationToken cancellationToken)
        => RunAsync("从雇员取材料", async (retainers, notes, token) =>
        {
            var bag = await _framework.Run(() => ReadStacks(PlayerContainers), token).ConfigureAwait(false);
            var shortfall = RetainerWithdrawPlanner.Shortfall(needs, (id, hq) => Count(bag, id, hq));
            if (shortfall.Count == 0)
                return new RetainerRunResult(true, "背包里材料已经够了。", 0, 0, notes, []);
            var holdings = await _framework.Run(CachedHoldings, token).ConfigureAwait(false);
            var plan = RetainerWithdrawPlanner.Plan(shortfall, holdings);
            var visit = plan.Retainers.ToHashSet();
            if (visitUncached)
            {
                foreach (var retainer in retainers.Where(r => r.Available && holdings.All(h => h.RetainerId != r.RetainerId)))
                    visit.Add(retainer.RetainerId);
            }

            var withdrawn = 0;
            foreach (var retainer in retainers.Where(r => r.Available && visit.Contains(r.RetainerId)))
            {
                var done = await InRetainerAsync(retainer, notes, async () =>
                {
                    var (taken, fine) = await WithdrawHereAsync(retainer, needs, notes, token).ConfigureAwait(false);
                    withdrawn += taken;
                    return fine;
                }, token).ConfigureAwait(false);
                if (!done)
                    break;
                bag = await _framework.Run(() => ReadStacks(PlayerContainers), token).ConfigureAwait(false);
                if (RetainerWithdrawPlanner.Shortfall(needs, (id, hq) => Count(bag, id, hq)).Count == 0)
                    break;
            }

            bag = await _framework.Run(() => ReadStacks(PlayerContainers), token).ConfigureAwait(false);
            var left = RetainerWithdrawPlanner.Shortfall(needs, (id, hq) => Count(bag, id, hq));
            var message = left.Count == 0
                ? $"已从雇员取出 {withdrawn} 组，材料齐了。"
                : $"已从雇员取出 {withdrawn} 组；还缺 {string.Join("、", left.Select(n => $"{Facts(n.ItemId)?.Name ?? $"物品 {n.ItemId}"} ×{n.Quantity}"))}。";
            return new RetainerRunResult(true, message, 0, withdrawn, notes, left);
        }, cancellationToken);

    private async Task<RetainerRunResult> RunAsync(
        string name,
        Func<IReadOnlyList<RetainerEntry>, List<string>, CancellationToken, Task<RetainerRunResult>> work,
        CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return RetainerRunResult.Fail("已经有雇员整理任务在运行。");
        var notes = new List<string>();
        try
        {
            SetStatus($"{name}：返回所属服务器");
            if (!await _session.EnsureHomeWorldAsync(cancellationToken).ConfigureAwait(false))
                return RetainerRunResult.Fail("无法返回角色所属服务器，雇员只能在所属服务器使用。");
            SetStatus($"{name}：前往传唤铃");
            if (!await _session.EnsureBellOpenAsync(cancellationToken).ConfigureAwait(false))
                return RetainerRunResult.Fail($"无法打开雇员列表：{_session.LastFailure}");
            var retainers = await _session.ReadRetainersAsync(cancellationToken).ConfigureAwait(false);
            if (retainers.Count == 0)
                return RetainerRunResult.Fail("读不到雇员列表。");
            var result = await work(retainers, notes, cancellationToken).ConfigureAwait(false);
            SetStatus(result.Message);
            return result;
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{name}已停止。");
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"[RetainerInventory] {name} failed.");
            return RetainerRunResult.Fail($"{name}出错：{ex.Message}", notes);
        }
        finally
        {
            await _session.CleanupAsync().ConfigureAwait(false);
            _gate.Release();
        }
    }

    /// <summary>Enter → item management → work → leave. False (with a note) when a step failed or the work was not confirmed.</summary>
    private async Task<bool> InRetainerAsync(RetainerEntry retainer, List<string> notes, Func<Task<bool>> work, CancellationToken cancellationToken)
    {
        SetStatus($"进入雇员 {retainer.Name}");
        if (!await _session.EnterRetainerAsync(retainer, cancellationToken).ConfigureAwait(false))
        {
            notes.Add($"没能进入雇员 {retainer.Name}，已停止：{_session.LastFailure}");
            return false;
        }

        if (!await _session.OpenItemManagementAsync(cancellationToken).ConfigureAwait(false))
        {
            notes.Add($"雇员 {retainer.Name}：{_session.LastFailure}");
            return false;
        }

        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        var fine = await work().ConfigureAwait(false);
        if (!await _session.LeaveRetainerAsync(cancellationToken).ConfigureAwait(false))
        {
            notes.Add($"离开雇员 {retainer.Name} 失败，已停止：{_session.LastFailure}");
            return false;
        }

        return fine;
    }

    /// <summary>Moves the stacks that still fit. Confirmed is false as soon as one move was not observed.</summary>
    private async Task<(int Moved, bool Confirmed)> EntrustAsync(
        RetainerEntry retainer, IReadOnlyList<RetainerEntrustMove> moves, List<string> notes, CancellationToken cancellationToken)
    {
        var moved = 0;
        var full = new HashSet<(uint, bool)>();
        foreach (var move in moves)
        {
            var key = (move.Stack.ItemId, move.Stack.Hq);
            if (full.Contains(key))
                continue;
            var info = Facts(move.Stack.ItemId);
            var fits = info is not null && await _framework.Run(
                () => RetainerOrganizePlanner.Fits(move.Stack, info.StackSize, info.IsCrystal, ReadStacks(RetainerContainers), FreeRetainerSlots()),
                cancellationToken).ConfigureAwait(false);
            if (!fits)
            {
                full.Add(key);
                notes.Add($"{retainer.Name}：放不下 {move.Name}");
                continue;
            }

            SetStatus($"存入 {retainer.Name}：{move.Name} ×{move.Stack.Quantity}");
            if (!await MoveAsync(move.Stack, entrust: true, cancellationToken).ConfigureAwait(false))
            {
                notes.Add($"{retainer.Name}：存入 {move.Name} 没有确认，停止。");
                return (moved, false);
            }

            moved++;
        }

        return (moved, true);
    }

    private async Task<(int Moved, bool Confirmed)> WithdrawHereAsync(RetainerEntry retainer, IReadOnlyList<RetainerMaterialNeed> needs, List<string> notes, CancellationToken cancellationToken)
    {
        var moved = 0;
        foreach (var need in needs)
        {
            var (bag, held, freeBag) = await _framework.Run(() => (ReadStacks(PlayerContainers), ReadStacks(RetainerContainers), FreeBagSlots()), cancellationToken).ConfigureAwait(false);
            var shortfall = RetainerWithdrawPlanner.Shortfall([need], (id, hq) => Count(bag, id, hq)).FirstOrDefault();
            if (shortfall is null)
                continue;
            var left = shortfall.Quantity;
            foreach (var hq in need.HqOnly ? new[] { true } : new[] { false, true })
            {
                if (left <= 0)
                    break;
                foreach (var stack in RetainerWithdrawPlanner.PickStacks(held, need.ItemId, hq, left))
                {
                    var crystal = stack.Container == (int)InventoryType.RetainerCrystals;
                    if (!crystal && freeBag <= 0)
                    {
                        notes.Add("背包没有空格了，停止取出。");
                        return (moved, true);
                    }

                    var name = Facts(stack.ItemId)?.Name ?? $"物品 {stack.ItemId}";
                    SetStatus($"从 {retainer.Name} 取出 {name} ×{stack.Quantity}");
                    if (!await MoveAsync(stack, entrust: false, cancellationToken).ConfigureAwait(false))
                    {
                        notes.Add($"{retainer.Name}：取出 {name} 没有确认，停止。");
                        return (moved, false);
                    }

                    if (!crystal)
                        freeBag--;
                    left -= stack.Quantity;
                    moved++;
                }
            }
        }

        return (moved, true);
    }

    /// <summary>
    /// One slot between bag and open retainer. True once the slot gave the items up and both sides
    /// together still hold as many (nothing lost on the way).
    /// </summary>
    private async Task<bool> MoveAsync(BagStack stack, bool entrust, CancellationToken cancellationToken)
    {
        var (before, sent) = await _framework.Run(() =>
        {
            unsafe
            {
                var total = TotalBothSides(stack);
                var manager = InventoryManager.Instance();
                var slot = manager == null ? null : manager->GetInventorySlot((InventoryType)stack.Container, stack.Slot);
                if (slot == null || slot->GetBaseItemId() != stack.ItemId || slot->IsHighQuality() != stack.Hq
                    || slot->IsCollectable() || (int)slot->Quantity != stack.Quantity || !RetainerBellSession.RetainerPagesLoaded()
                    || _session.RetainerInventoryAddonName() is null)
                    return (total, false);
                var agent = AgentRetainer.Instance();
                if (agent == null || !agent->IsAgentActive())
                    return (total, false);
                agent->HandleCallback((uint)stack.Slot, (InventoryType)stack.Container, 0, entrust ? 1ul : 0ul);
                return (total, true);
            }
        }, cancellationToken).ConfigureAwait(false);
        if (!sent)
        {
            _log.Warning($"[RetainerInventory] {stack.Container}/{stack.Slot} 已经不是 {stack.ItemId}×{stack.Quantity}（或窗口关了），没有发送。");
            return false;
        }

        // After a cancel the move already sent is still watched to its end.
        var changed = await _session.WaitForAsync(() =>
        {
            unsafe
            {
                var manager = InventoryManager.Instance();
                var slot = manager == null ? null : manager->GetInventorySlot((InventoryType)stack.Container, stack.Slot);
                var gone = slot != null && (slot->GetBaseItemId() != stack.ItemId || (int)slot->Quantity < stack.Quantity);
                return gone && TotalBothSides(stack) == before;
            }
        }, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        var itemName = Facts(stack.ItemId)?.Name ?? stack.ItemId.ToString();
        if (changed)
        {
            _log.Information($"[RetainerInventory] {(entrust ? "存入" : "取出")} {itemName}×{stack.Quantity} 已确认。");
        }
        else
        {
            var after = await _framework.Run(() => TotalBothSides(stack), CancellationToken.None).ConfigureAwait(false);
            _log.Warning($"[RetainerInventory] {(entrust ? "存入" : "取出")} {itemName}（{stack.Container}/{stack.Slot}）没有确认，两边合计 {before} → {after}，"
                         + $"窗口 {await _session.DescribeWindowsAsync(CancellationToken.None).ConfigureAwait(false)}");
        }

        await Task.Delay(150 + _random.Next(200), cancellationToken).ConfigureAwait(false);
        return changed;
    }

    private static int TotalBothSides(BagStack stack)
        => Count(ReadStacks(PlayerContainers), stack.ItemId, stack.Hq) + Count(ReadStacks(RetainerContainers), stack.ItemId, stack.Hq);

    /// <summary>Native item sort of "retainer" or "inventory" (TextCommand 210, /itemsort).</summary>
    private async Task SortAsync(string container, CancellationToken cancellationToken)
    {
        var command = _data.GetExcelSheet<Lumina.Excel.Sheets.TextCommand>().GetRowOrDefault(210)?.Command.ExtractText();
        if (string.IsNullOrWhiteSpace(command) || !command.StartsWith('/'))
        {
            _log.Warning("[RetainerInventory] TextCommand 210 (/itemsort) not found; not sorting.");
            return;
        }

        SetStatus(container == "retainer" ? "整理雇员背包排序" : "整理背包排序");
        await _framework.Run(() =>
        {
            // Conditions pile up across calls: start from none.
            NativeChatCommand.Send($"{command} clear {container}");
            NativeChatCommand.Send($"{command} condition {container} {SortCondition}");
            NativeChatCommand.Send($"{command} execute {container}");
        }, cancellationToken).ConfigureAwait(false);
        await Task.Delay(800, cancellationToken).ConfigureAwait(false);
    }

    // ---------------- framework-thread reads ----------------

    private static unsafe IReadOnlyList<BagStack> ReadStacks(IReadOnlyList<InventoryType> containers)
    {
        var result = new List<BagStack>();
        var manager = InventoryManager.Instance();
        if (manager == null)
            return result;
        foreach (var type in containers)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0 || item->Quantity == 0)
                    continue;
                result.Add(new BagStack(item->GetBaseItemId(), (int)type, i, (int)item->Quantity, item->IsHighQuality(), item->IsCollectable()));
            }
        }

        return result;
    }

    private static unsafe int FreeRetainerSlots()
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
            return 0;
        var free = 0;
        foreach (var page in RetainerInventoryTracker.RetainerPages)
        {
            var container = manager->GetInventoryContainer(page);
            if (container == null || !container->IsLoaded)
                return 0;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item != null && item->ItemId == 0)
                    free++;
            }
        }

        return free;
    }

    private static unsafe int FreeBagSlots()
    {
        var manager = InventoryManager.Instance();
        return manager == null ? 0 : (int)manager->GetEmptySlotsInBag();
    }

    private static int Count(IReadOnlyList<BagStack> stacks, uint itemId, bool hq)
        => stacks.Where(s => s.ItemId == itemId && s.Hq == hq && !s.Collectable).Sum(static s => s.Quantity);

    private void SetStatus(string text)
    {
        _status = text;
        Ruri.Core.Execution.OperationProgress.Report($"雇员：{text}");
        _log.Information($"[RetainerInventory] {text}");
    }
}
