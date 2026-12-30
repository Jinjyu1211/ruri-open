using System;
using System.Threading;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Player;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>Builds fail-closed safety snapshots from current API 15 services.</summary>
public sealed class DalamudGameStateProvider : IGameStateProvider
{
    private readonly IClientState _clientState;
    private readonly IObjectTable _objectTable;
    private readonly IPlayerState _playerState;
    private readonly ICondition _condition;
    private readonly IDataManager _dataManager;
    private readonly IFramework _framework;
    private readonly DalamudInventoryProvider _inventoryProvider;
    private readonly IPluginLog _log;

    public DalamudGameStateProvider(
        IClientState clientState,
        IObjectTable objectTable,
        IPlayerState playerState,
        ICondition condition,
        IDataManager dataManager,
        IFramework framework,
        DalamudInventoryProvider inventoryProvider,
        IPluginLog log)
    {
        _clientState = clientState;
        _objectTable = objectTable;
        _playerState = playerState;
        _condition = condition;
        _dataManager = dataManager;
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _inventoryProvider = inventoryProvider;
        _log = log;
    }

    /// <summary>
    /// Builds the safety snapshot. Object-table, player-state, and equipment reads are
    /// marshaled to the framework update thread; when that thread cannot service the
    /// read the state fails closed as logged-out/blocked so SecurityGuard rejects it.
    /// </summary>
    public GameState GetState()
        => FrameworkThreadGate.Read(_framework, GetStateOnFrameworkThread, FailClosed);

    private GameState FailClosed(string reason)
    {
        _log.Warning($"[GameState] {reason}; failing closed.");
        return new GameState
        {
            IsLoggedIn = false,
            IsDead = true,
            FreeInventorySlots = -1,
            GearDurabilityPercent = -1,
        };
    }

    private GameState GetStateOnFrameworkThread()
    {
        var localPlayer = _objectTable.LocalPlayer;
        var inventory = _inventoryProvider.GetSnapshot();
        var playerDataAvailable = _clientState.IsLoggedIn && _playerState.IsLoaded && localPlayer is not null;
        var isPreparingToCraft = _condition[ConditionFlag.PreparingToCraft];
        if (playerDataAvailable)
            LogSpecialistUnavailableOnce();
        var buffsResolved = TryReadCraftingBuffs(playerDataAvailable, out var craftingBonuses);
        var durability = GetMinimumEquippedDurabilityPercent(out var mainHand);

        return new GameState
        {
            IsLoggedIn = playerDataAvailable,
            IsInCombat = _condition[ConditionFlag.InCombat],
            IsInCutscene = _condition[ConditionFlag.OccupiedInCutSceneEvent]
                         || _condition[ConditionFlag.WatchingCutscene],
            IsInDuty = _condition[ConditionFlag.BoundByDuty],
            IsInCrafting = _condition[ConditionFlag.Crafting] && !isPreparingToCraft,
            IsPreparingToCraft = isPreparingToCraft,
            IsBetweenAreas = _condition[ConditionFlag.BetweenAreas]
                           || _condition[ConditionFlag.BetweenAreas51],
            IsDead = localPlayer?.IsDead ?? true,
            CharacterId = playerDataAvailable ? _playerState.ContentId : 0,
            CurrentClassJobId = playerDataAvailable ? _playerState.ClassJob.RowId : 0,
            CurrentLevel = playerDataAvailable ? _playerState.Level : 0,
            Craftsmanship = playerDataAvailable
                ? checked((int)_playerState.GetAttribute(PlayerAttribute.Craftsmanship))
                : 0,
            Control = playerDataAvailable
                ? checked((int)_playerState.GetAttribute(PlayerAttribute.Control))
                : 0,
            MaxCraftingPoints = playerDataAvailable
                ? checked((int)_playerState.GetAttribute(PlayerAttribute.CraftingPoints))
                : 0,
            TerritoryId = _clientState.TerritoryType,
            TerritoryName = GetTerritoryName(_clientState.TerritoryType),
            FreeInventorySlots = inventory.IsAvailable ? inventory.EmptySlots : -1,
            GearDurabilityPercent = durability,
            HasEnhancedGoodCondition = playerDataAvailable && HasEnhancedGood(mainHand),
            IsGathering = _condition[ConditionFlag.Gathering],
            IsOccupied = OccupiedConditions.IsAny(_condition),
            OccupiedDetail = OccupiedConditions.Describe(_condition),
            // Manipulation is a level-65 crafting trait, always granted once reached.
            UnlockedManipulation = playerDataAvailable && _playerState.Level >= 65,
            // The current client exposes no specialist flag; assume non-specialist
            // (fail-closed: specialist-only actions are never planned for a non-specialist).
            Specialist = false,
            ActiveCraftingBonuses = craftingBonuses,
            CraftingBuffsResolved = buffsResolved,
        };
    }

    private Lumina.Excel.ExcelSheet<Lumina.Excel.Sheets.ItemFood>? _itemFoodSheet;

    /// <summary>Food/medicine bonuses already included in the attributes read above.</summary>
    private bool TryReadCraftingBuffs(
        bool playerDataAvailable,
        out System.Collections.Generic.List<Ruri.Core.Crafting.CraftingStatBonus> bonuses)
    {
        bonuses = [];
        if (!playerDataAvailable)
            return true;

        try
        {
            _itemFoodSheet ??= _dataManager.GetExcelSheet<Lumina.Excel.Sheets.ItemFood>();
            return DalamudCraftingConsumableService.TryReadActiveBonuses(_objectTable, _itemFoodSheet, out bonuses);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[GameState] Failed to read crafting food/medicine buffs.");
            bonuses = [];
            return false;
        }
    }

    private bool _specialistFlagLogged;

    private void LogSpecialistUnavailableOnce()
    {
        if (_specialistFlagLogged)
            return;

        _specialistFlagLogged = true;
        _log.Information(
            "[GameState] The current client does not expose the crafting specialist flag; "
            + "live solving assumes non-specialist (fail-closed).");
    }

    private sealed record TerritoryNameEntry(uint TerritoryId, string? Name);

    private TerritoryNameEntry? _territoryName;

    private string? GetTerritoryName(uint territoryId)
    {
        if (territoryId == 0)
            return null;

        var cached = Volatile.Read(ref _territoryName);
        if (cached != null && cached.TerritoryId == territoryId)
            return cached.Name;

        try
        {
            var name = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
                ?.GetRowOrDefault(territoryId)?.Name.ToString();
            Volatile.Write(ref _territoryName, new TerritoryNameEntry(territoryId, name));
            return name;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, $"[GameState] Failed to resolve territory {territoryId}.");
            return null;
        }
    }

    private readonly MainHandEffect _mainHandEffect = new();

    private bool HasEnhancedGood(uint tool) => _mainHandEffect.Resolve(tool, ReadToolDescription);

    private string? ReadToolDescription(uint tool) =>
        _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>()?.GetRowOrDefault(tool)?.Description.ToString();

    private unsafe int GetMinimumEquippedDurabilityPercent(out uint mainHand)
    {
        mainHand = 0;
        try
        {
            var manager = InventoryManager.Instance();
            var equipment = manager == null
                ? null
                : manager->GetInventoryContainer(InventoryType.EquippedItems);
            if (equipment == null)
                return -1;

            ushort minimum = ushort.MaxValue;
            var found = false;
            for (var slotIndex = 0; slotIndex < equipment->Size; slotIndex++)
            {
                var item = equipment->GetInventorySlot(slotIndex);
                if (item == null || item->ItemId == 0)
                    continue;

                if (slotIndex == 0)
                    mainHand = item->ItemId;
                found = true;
                minimum = Math.Min(minimum, item->Condition);
            }

            return found ? minimum / 300 : -1;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[GameState] Failed to read equipped-item durability; failing closed.");
            return -1;
        }
    }
}
