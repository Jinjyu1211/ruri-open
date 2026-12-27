using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.MJI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Ruri.Core.Island;
using IslandState = Ruri.Core.Island.IslandState;

namespace Ruri.Adapters.Dalamud.Island;

/// <summary>
/// Reads 无人岛 state from MJIManager and the island agents. Only memory reads: it opens nothing, requests
/// nothing and calls no game function that changes or fetches anything. Every part is checked by itself and
/// left out (with a reason) when it is missing or out of range.
/// </summary>
public sealed class IslandObserver
{
    public const uint Territory = 1055;

    private readonly IFramework _framework;
    private readonly IDataManager _data;
    private readonly IObjectTable _objects;
    private readonly Lazy<IslandCatalog> _catalog;

    public IslandObserver(IFramework framework, IDataManager data, IObjectTable objects)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _objects = objects ?? throw new ArgumentNullException(nameof(objects));
        _catalog = new Lazy<IslandCatalog>(() => IslandCatalogBuilder.Build(_data.Excel));
    }

    public IslandCatalog Catalog => _catalog.Value;

    public async Task<IslandState> ReadAsync(CancellationToken cancellationToken)
    {
        // Sheets first, off the game thread.
        var catalog = Catalog;
        return await _framework.Run(() => Read(catalog), cancellationToken).ConfigureAwait(false);
    }

    private unsafe IslandState Read(IslandCatalog catalog)
    {
        var manager = MJIManager.Instance();
        if (manager == null)
            return IslandState.Unavailable("MJIManager 没有载入。");
        var problems = new List<string>();
        ref var island = ref manager->IslandState;
        if (island.CurrentRank is 0 or > 20)
            return IslandState.Unavailable($"岛屿数据没有载入（等级 {island.CurrentRank}，地图 {manager->TerritoryId}，在岛上 {manager->IsPlayerInSanctuary}）。");

        var landmarks = 0;
        for (var i = 0; i < island.LandmarkIds.Length; i++)
        {
            if (island.LandmarkIds[i] != 0 && island.LandmarkUnderConstruction[i] == 0)
                landmarks++;
        }

        var workshops = Buildings(manager, granaries: false, problems);
        var granaries = Buildings(manager, granaries: true, problems);

        // Demand and popularity belong together.
        IReadOnlyDictionary<int, (IslandSupply, IslandDemandShift)>? board = null;
        int? day = null;
        int? popularity = null;
        int? next = null;
        if (manager->DemandDirty)
        {
            problems.Add("供需数据还没有更新（DemandDirty）。");
        }
        else
        {
            board = IslandStateChecks.Board(manager->SupplyAndDemandShifts, catalog.Products.Select(static p => p.Id));
            if (board is null)
                problems.Add("供需表没有载入，或者数值超出范围。");
            else if (manager->CurrentPopularity >= catalog.Popularity.Count || manager->NextPopularity >= catalog.Popularity.Count)
                problems.Add($"需求表编号超出范围：{manager->CurrentPopularity}/{manager->NextPopularity}。");
            else
                (popularity, next) = (manager->CurrentPopularity, manager->NextPopularity);
        }

        // Day, groove and rest days come together with the workshop window (one answer of the server); before
        // that the rest days are all zero and the day is an old one.
        int? groove = null;
        var rest = IslandStateChecks.RestDays(manager->CraftworksRestDays);
        var clockDay = IslandDemandLog.DayOf(DateTimeOffset.UtcNow);
        if (rest is null)
        {
            problems.Add("工房数据没有载入（打开一次开拓工房的面板才有）。");
        }
        else if (manager->CurrentCycleDay != clockDay)
        {
            problems.Add($"工房数据是旧的（第 {manager->CurrentCycleDay + 1} 天，现在是第 {clockDay + 1} 天），要重新打开开拓工房的面板。");
            rest = null;
        }
        else
        {
            if (board is not null)
                day = clockDay;
            var value = Groove(manager);
            if (value > (uint)catalog.Rates.GrooveCaps.DefaultIfEmpty(0).Max())
                problems.Add($"干劲超出范围：{value}。");
            else
                groove = (int)value;
        }

        var pouch = Pouch(catalog, problems);
        var position = manager->TerritoryId == Territory && _objects.LocalPlayer is { } player
            ? (player.Position.X, player.Position.Z)
            : ((float, float)?)null;
        return new IslandState(
            manager->IsPlayerInSanctuary,
            island.CurrentRank,
            island.CurrentXP,
            island.CurrentProgress,
            island.VillageDevelopmentLevel,
            landmarks,
            workshops,
            granaries,
            day,
            groove,
            rest,
            popularity,
            next,
            board,
            pouch,
            island.Farm.Level,
            island.Pasture.Level,
            IslandCatalogBuilder.Slots(_data.Excel, pasture: false, island.Farm.Level),
            IslandCatalogBuilder.Slots(_data.Excel, pasture: true, island.Pasture.Level),
            Farm(manager, catalog, IslandCatalogBuilder.Slots(_data.Excel, pasture: false, island.Farm.Level), problems),
            Animals(manager, catalog, problems),
            GranaryRuns(manager, catalog, problems),
            position,
            problems)
        {
            Today = Today(catalog, problems),
        };
    }

    /// <summary>The groove the client fills from the server's answer (+0x410); the generated CurrentGroove lies elsewhere.</summary>
    internal static unsafe uint Groove(MJIManager* manager) => *(uint*)((byte*)manager + 0x410);

    /// <summary>
    /// Workshops (+0xD0) and granaries (+0xF0). Both begin with a virtual table, which the generated types leave out
    /// (their fields read it as places); after it come place, glamour, hours, level and construction, one byte a building.
    /// </summary>
    internal static unsafe IslandBuilding Building(MJIManager* manager, bool granary, int slot)
    {
        var count = granary ? 2 : 4;
        var data = (byte*)manager + (granary ? 0xF0 : 0xD0) + 8;
        byte At(int field) => data[(field * count) + slot];
        return IslandBuilding.FromClient(slot, At(0), At(3), At(4) != 0, At(2));
    }

    private static unsafe List<IslandBuilding> Buildings(MJIManager* manager, bool granaries, List<string> problems)
    {
        var result = new List<IslandBuilding>();
        for (var i = 0; i < (granaries ? 2 : 4); i++)
        {
            var building = Building(manager, granaries, i);
            // Six building places, five levels.
            if (building.PlaceId > 6 || building.Level > 5)
            {
                problems.Add($"{(granaries ? "仓库" : "工房")}{i + 1} 的数值超出范围（位置 {building.PlaceId}，等级 {building.Level}）。");
                building = new IslandBuilding(i, 0, 0, false, 0);
            }

            result.Add(building);
        }

        return result;
    }

    private static unsafe IReadOnlyDictionary<int, int>? Pouch(IslandCatalog catalog, List<string> problems)
    {
        Dictionary<int, int>? fromAgent = null;
        var agent = AgentMJIPouch.Instance();
        if (agent != null && agent->InventoryData != null)
        {
            var inventory = agent->InventoryData->Inventory;
            if (inventory.First != null && inventory.LongCount is > 0 and <= 256)
            {
                fromAgent = new Dictionary<int, int>();
                for (var i = 0; i < inventory.LongCount; i++)
                {
                    ref var entry = ref inventory.First[i];
                    // The same row ids are used by key items; the item id tells them apart.
                    if (catalog.Pouch.TryGetValue((int)entry.RowId, out var item) && item.ItemId == entry.ItemId && entry.StackSize is >= 0 and <= 999)
                        fromAgent[item.Id] = entry.StackSize;
                }
            }
        }

        Dictionary<int, int>? fromBag = null;
        // Island items are counted by the currency manager (what the client itself asks for seeds and crops).
        var bag = CurrencyManager.Instance();
        if (bag != null)
            fromBag = catalog.Pouch.Values.ToDictionary(static p => p.Id, p => (int)Math.Min(999, bag->GetItemCount(p.ItemId)));
        // Seeds, feed and traps are only counted there (the pouch window shows 0 for them).
        if (fromBag?.Values.Any(static v => v > 0) == true)
            return fromBag;
        if (fromAgent is { Count: > 0 })
            return fromAgent;

        problems.Add("背包没有读到：打开一次开拓包。");
        return null;
    }

    private static unsafe IReadOnlyList<IslandFarmSlot>? Farm(MJIManager* manager, IslandCatalog catalog, int? slots, List<string> problems)
    {
        var farm = manager->FarmState;
        if (farm == null || slots is not (> 0 and <= 20))
        {
            problems.Add($"耕地没有载入（格数 {slots?.ToString() ?? "?"}）。");
            return null;
        }

        var seeds = farm->SeedItemIds;
        var seedCount = seeds.First == null ? 0 : seeds.LongCount is >= 0 and <= 64 ? (int)seeds.LongCount : 0;
        var pouchOfItem = catalog.Pouch.Values.GroupBy(static p => p.ItemId).ToDictionary(static g => g.Key, static g => g.First());
        var result = new List<IslandFarmSlot>();
        for (var i = 0; i < slots; i++)
        {
            var type = farm->SeedType[i];
            var seed = 0;
            if (type != 0)
            {
                // SeedType is the MJICropSeed row, and SeedItemIds is indexed by it (entry 0 is empty).
                if (type < seedCount && pouchOfItem.TryGetValue(seeds.First[type], out var item) && item.Category == IslandPouchCategory.Seed)
                {
                    seed = item.Id;
                }
                else
                {
                    problems.Add($"耕地 {i} 的种子编号 {type} 认不出（种子表 {seedCount} 项）。");
                    return null;
                }
            }

            var flags = farm->FarmSlotFlags[i];
            result.Add(new IslandFarmSlot(
                i, seed, farm->GrowthLevel[i], farm->WaterLevel[i], farm->GardenerYield[i],
                flags.HasFlag(FarmSlotFlags.UnderCare)));
        }

        return result;
    }

    private static unsafe IReadOnlyList<IslandAnimalState>? Animals(MJIManager* manager, IslandCatalog catalog, List<string> problems)
    {
        var handler = manager->PastureHandler;
        if (handler == null)
        {
            problems.Add("牧场没有载入。");
            return null;
        }

        var kinds = catalog.Animals.Select(static a => a.Id).ToHashSet();
        var result = new List<IslandAnimalState>();
        foreach (ref var animal in handler->MJIAnimals)
        {
            if (animal.AnimalType == 0)
                continue;
            if (!kinds.Contains(animal.AnimalType))
            {
                problems.Add($"牧场动物编号 {animal.AnimalType} 不在表里。");
                return null;
            }

            result.Add(new IslandAnimalState(
                animal.SlotId, animal.AnimalType, animal.FoodLevel, animal.Mood, animal.UnderCare,
                animal.AutoAvailableLeavings1, animal.AutoAvailableLeavings2, animal.ManualLeavingsAvailable));
        }

        return result;
    }

    private static unsafe IReadOnlyList<IslandGranaryState>? GranaryRuns(MJIManager* manager, IslandCatalog catalog, List<string> problems)
    {
        var state = manager->GranariesState;
        if (state == null)
        {
            problems.Add("仓库探索没有载入。");
            return null;
        }

        var result = new List<IslandGranaryState>();
        for (var i = 0; i < state->Granary.Length; i++)
        {
            ref var run = ref state->Granary[i];
            if (run.RemainingDays > 7 || run.RareResourceCount is < 0 or > 999)
            {
                problems.Add($"仓库 {i + 1} 数值超出范围（剩 {run.RemainingDays} 天，稀有 {run.RareResourceCount}）。");
                return null;
            }

            var normal = new Dictionary<int, int>();
            // The client keeps 20 16-bit counts at 0x1A; the generated type says bytes.
            var counts = NormalCounts(ref run);
            for (var k = 0; k < run.NormalResourcePouchIds.Length; k++)
            {
                var id = run.NormalResourcePouchIds[k];
                if (counts[k] > 0 && catalog.Pouch.ContainsKey(id))
                    normal[id] = normal.GetValueOrDefault(id) + counts[k];
            }

            result.Add(new IslandGranaryState(i, run.ActiveExpeditionId, run.RemainingDays, run.RareResourcePouchId, run.RareResourceCount, normal));
        }

        return result;
    }

    private static unsafe ushort[] NormalCounts(ref MJIGranaryState run)
    {
        fixed (MJIGranaryState* at = &run)
            return new ReadOnlySpan<ushort>((byte*)at + 0x1A, 20).ToArray();
    }

    private static unsafe IslandToday? Today(IslandCatalog catalog, List<string> problems)
    {
        var agent = AgentMJICraftSchedule.Instance();
        if (agent == null || agent->Data == null)
            return null;
        var data = agent->Data;
        if ((data->Flags2 & AgentMJICraftSchedule.DataFlags2.ScheduleDataAvailable) == 0)
            return null;
        if (data->CycleDisplayed != data->CycleInProgress)
        {
            problems.Add("工房面板显示的不是今天，今天的日程没有读。");
            return null;
        }

        var products = catalog.Products.Select(static p => p.Id).ToHashSet();
        var output = new Dictionary<int, int>();
        var groove = 0;
        foreach (ref var workshop in data->WorkshopSchedules)
        {
            if (workshop.NumScheduleEntries > workshop.EntryData.Length)
                return null;
            for (var k = 0; k < workshop.NumScheduleEntries; k++)
            {
                ref var entry = ref workshop.EntryData[k];
                var id = (int)entry.CraftObjectId;
                if (!products.Contains(id))
                {
                    problems.Add($"今天的日程里有认不出的产品 {id}。");
                    return null;
                }

                output[id] = output.GetValueOrDefault(id) + (entry.Efficient ? 2 : 1);
                if (entry.Efficient && !entry.Started)
                    groove++;
            }
        }

        return new IslandToday(output, groove);
    }
}
