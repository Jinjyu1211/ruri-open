using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Interactions;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Classes, gear and gear sets.</summary>
public sealed partial class DalamudQuestGame
{
    private const int JobCrystalSlot = 13;
    private const int GearsetCount = 100;

    private static readonly TimeSpan GearLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JobLimit = TimeSpan.FromSeconds(8);

    public async Task<bool> SwitchJobAsync(uint classJob, CancellationToken ct)
    {
        if (await Run(() => CurrentJob() == classJob, ct).ConfigureAwait(false))
            return true;
        var sent = await Run(() =>
        {
            if (IsBusy() || _condition[ConditionFlag.InCombat])
                return false;
            var best = GearsetSelector.FindBest(classJob);
            // Only a crafter or gatherer may go on without its tool; a fighter would be unarmed.
            return best.Id >= 0 && (!best.Missing || classJob is >= 8 and <= 18) && GearsetSelector.Equip(best.Id);
        }, ct).ConfigureAwait(false);
        return sent && await UntilAsync(() => CurrentJob() == classJob, JobLimit, ct).ConfigureAwait(false);
    }

    public async Task<bool> RemoveJobCrystalAsync(CancellationToken ct)
    {
        var sent = await Run(() =>
        {
            unsafe
            {
                if (IsBusy() || _condition[ConditionFlag.InCombat] || WornItem(JobCrystalSlot) == 0)
                    return false;
                var inventory = InventoryManager.Instance();
                var armoury = inventory->GetInventoryContainer(InventoryType.ArmorySoulCrystal);
                if (armoury == null || !armoury->IsLoaded)
                    return false;
                for (var slot = 0; slot < armoury->Size; slot++)
                {
                    var item = armoury->GetInventorySlot(slot);
                    if (item == null || item->ItemId != 0)
                        continue;
                    inventory->MoveItemSlot(InventoryType.EquippedItems, JobCrystalSlot, InventoryType.ArmorySoulCrystal, (ushort)slot, true);
                    return true;
                }

                return false;
            }
        }, ct).ConfigureAwait(false);
        return sent && await UntilAsync(static () => WornItem(JobCrystalSlot) == 0, GearLimit, ct).ConfigureAwait(false);
    }

    /// <summary>Puts on the best copy from the armoury or the bags; true once it is worn.</summary>
    public async Task<bool> EquipItemAsync(uint itemId, CancellationToken ct)
    {
        var category = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId)?.EquipSlotCategory.RowId ?? 0;
        if (QuestEquipSlots.Of(category) is not { } place)
            return false;
        bool Worn() => place.Slots.Any(slot => WornItem(slot) == itemId);
        if (await Run(Worn, ct).ConfigureAwait(false))
            return true;
        var sent = await Run(() =>
        {
            unsafe
            {
                if (IsBusy() || _condition[ConditionFlag.InCombat])
                    return false;
                RequireBags();
                if (FindGear(itemId) is not { } source)
                    return false;
                var target = place.Slots.FirstOrDefault(slot => WornItem(slot) == 0, place.Slots[0]);
                InventoryManager.Instance()->MoveItemSlot(source.Type, (ushort)source.Slot, InventoryType.EquippedItems, (ushort)target, true);
                return true;
            }
        }, ct).ConfigureAwait(false);
        return sent && await UntilAsync(Worn, GearLimit, ct).ConfigureAwait(false);
    }

    /// <summary>The high quality copy with most materia.</summary>
    private static unsafe (InventoryType Type, int Slot)? FindGear(uint itemId)
    {
        (InventoryType Type, int Slot)? best = null;
        var bestScore = -1;
        foreach (var type in Armoury.Concat(Bags))
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;
            for (var slot = 0; slot < container->Size; slot++)
            {
                var item = container->GetInventorySlot(slot);
                if (item == null || item->ItemId != itemId || item->Quantity == 0)
                    continue;
                var score = (item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) ? 100 : 0) + item->GetMateriaCount();
                if (score <= bestScore)
                    continue;
                best = (type, slot);
                bestScore = score;
            }
        }

        return best;
    }

    public async Task<bool> EquipRecommendedAsync(CancellationToken ct)
    {
        var started = await Run(() =>
        {
            unsafe
            {
                var module = RecommendEquipModule.Instance();
                var job = CurrentJob();
                return module != null && job != 0 && !IsBusy() && !_condition[ConditionFlag.InCombat] && module->SetupForClassJob((byte)job);
            }
        }, ct).ConfigureAwait(false);
        if (!started || !await UntilAsync(IsRecommendationReady, GearLimit, ct).ConfigureAwait(false))
            return false;
        if (await Run(WearsRecommended, ct).ConfigureAwait(false))
            return true;
        await Run(() =>
        {
            unsafe
            {
                var module = RecommendEquipModule.Instance();
                if (module == null || IsBusy() || _condition[ConditionFlag.InCombat])
                    return false;
                module->EquipRecommendedGear();
                return true;
            }
        }, ct).ConfigureAwait(false);
        return await UntilAsync(WearsRecommended, GearLimit, ct).ConfigureAwait(false);
    }

    private static unsafe bool IsRecommendationReady()
    {
        var module = RecommendEquipModule.Instance();
        return module != null && !module->IsUpdating;
    }

    private static unsafe bool WearsRecommended()
    {
        var worn = new HashSet<uint>();
        for (var slot = 0; slot <= JobCrystalSlot; slot++)
            worn.Add(WornItem(slot));
        var module = RecommendEquipModule.Instance();
        if (module == null)
            return false;
        foreach (var pointer in module->RecommendedItems)
        {
            var item = pointer.Value;
            if (item != null && item->ItemId != 0 && !worn.Contains(item->ItemId))
                return false;
        }

        return true;
    }

    /// <summary>Saves what is worn as a new set, or into the current set when that is of the current class.</summary>
    public Task<bool> SaveGearsetAsync(bool createNew, CancellationToken ct)
        => Run(() =>
        {
            unsafe
            {
                var module = RaptureGearsetModule.Instance();
                if (module == null || IsBusy() || _condition[ConditionFlag.InCombat])
                    return false;
                if (createNew)
                {
                    // A class that has a set already needs no second one (2026-11-24: a spare miner set was made).
                    for (var id = 0; id < GearsetCount; id++)
                    {
                        var set = module->IsValidGearset(id) ? module->GetGearset(id) : null;
                        if (set != null && set->ClassJob == CurrentJob())
                            return true;
                    }

                    return module->CreateGearset() >= 0;
                }

                var current = module->CurrentGearsetIndex;
                if (current < 0 || !module->IsValidGearset(current))
                    return false;
                var entry = module->GetGearset(current);
                if (entry == null || entry->ClassJob != CurrentJob())
                {
                    _log.Warning($"[Quest] Gear set {current + 1} not saved: it is not of the current class.");
                    return true;
                }

                return module->UpdateGearset(current) >= 0;
            }
        }, ct);

    public Task<IReadOnlyList<uint>?> AcceptJobsAsync(QuestElementId quest, CancellationToken ct)
    {
        if (quest.Kind != QuestElementKind.Quest || _sheets.Value.Offer(quest.Value) is not { } sheet)
            return Task.FromResult<IReadOnlyList<uint>?>(null);
        var offer = _offers.Value.Complete(sheet);
        return Run<IReadOnlyList<uint>?>(() =>
        {
            unsafe
            {
                var player = PlayerState.Instance();
                var module = RaptureGearsetModule.Instance();
                if (player == null || module == null)
                    return null;
                if (offer.Classes.Count == 0 && offer.Level <= player->GetClassJobLevel(-1, false))
                    return null;
                var sets = new HashSet<uint>();
                for (var id = 0; id < GearsetCount; id++)
                {
                    if (!module->IsValidGearset(id))
                        continue;
                    var entry = module->GetGearset(id);
                    if (entry != null)
                        sets.Add(entry->ClassJob);
                }

                if (sets.Count == 0)
                    return offer.Classes.Count == 0 ? null : offer.Classes;
                // A quest for every class whose level the present class does not have: any set that has it.
                IEnumerable<uint> wanted = offer.Classes.Count == 0 ? sets : offer.Classes;
                return wanted.Where(job => sets.Contains(job) && player->GetClassJobLevel((int)job, false) >= offer.Level).ToArray();
            }
        }, ct);
    }

    private static unsafe uint CurrentJob()
    {
        var player = PlayerState.Instance();
        return player == null ? 0u : player->CurrentClassJobId;
    }

    private static unsafe uint WornItem(int slot)
    {
        var inventory = InventoryManager.Instance();
        var container = inventory == null ? null : inventory->GetInventoryContainer(InventoryType.EquippedItems);
        var item = container == null || !container->IsLoaded ? null : container->GetInventorySlot(slot);
        return item == null ? 0u : item->ItemId;
    }
}
