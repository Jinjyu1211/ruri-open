using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using Ruri.Quests.Steps.Interactions;

namespace Ruri.Adapters.Dalamud.Quests.Combat;

/// <summary>Reads and commands the quest interaction steps need beyond the quest game. Pending Manual Validation.</summary>
public sealed class DalamudQuestInteractionGame : IQuestInteractionGame
{
    private const uint DismountGeneralAction = 23;
    private const int WornSlots = 14;

    /// <summary>First ChocoboTaxiStand row.</summary>
    private const uint FirstTaxiStand = 0x120000;

    // Occurs once in the CN client of 2026-11-03.
    private const string DiveSignature =
        "48 89 5C 24 ?? 57 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 8B 1D ?? ?? ?? ?? 48 8D 54 24";

    private readonly IFramework _framework;
    private readonly ISigScanner _scanner;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private DiveDelegate? _dive;

    public DalamudQuestInteractionGame(IFramework framework, ISigScanner scanner, IDataManager data, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate byte DiveDelegate(Control* control);

    public Task<QuestActionProgress> ActionProgressAsync(CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var actions = ActionManager.Instance();
            return actions == null
                ? default
                : new QuestActionProgress(actions->LastUsedActionSequence, actions->LastHandledActionSequence, actions->CastTimeElapsed, actions->CastTimeTotal);
        }
    }, ct);

    public Task<uint> AdjustedActionAsync(uint actionId, CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var actions = ActionManager.Instance();
            return actions == null ? actionId : actions->GetAdjustedActionId(actionId);
        }
    }, ct);

    public Task<bool> DiveAsync(CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var control = Control.Instance();
            if (control == null)
                return false;
            if (_dive is null)
            {
                if (!_scanner.TryScanText(DiveSignature, out var address))
                {
                    _log.Warning("[Quest] The dive function was not found in this client.");
                    return false;
                }

                _dive = Marshal.GetDelegateForFunctionPointer<DiveDelegate>(address);
            }

            _dive(control);
            ActionManager.Instance()->UseAction(ActionType.GeneralAction, DismountGeneralAction);
            return true;
        }
    }, ct);

    public Task<bool> IsEquippedAsync(uint itemId, CancellationToken ct) => _framework.Run(() => WornSlot(itemId) >= 0, ct);

    public Task<bool> UnequipItemAsync(uint itemId, CancellationToken ct) => _framework.Run(() =>
    {
        var slot = WornSlot(itemId);
        var category = _data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.EquipSlotCategory.RowId ?? 0;
        if (slot < 0 || QuestEquipSlots.Of(category) is not { } place || Container(place.Armoury) is not { } type)
            return false;
        unsafe
        {
            var inventory = InventoryManager.Instance();
            var armoury = inventory->GetInventoryContainer(type);
            if (armoury == null || !armoury->IsLoaded)
                return false;
            for (var free = 0; free < armoury->Size; free++)
            {
                var item = armoury->GetInventorySlot(free);
                if (item == null || item->ItemId != 0)
                    continue;
                inventory->MoveItemSlot(InventoryType.EquippedItems, (ushort)slot, type, (ushort)free, true);
                return true;
            }
        }

        return false;
    }, ct);

    private static unsafe int WornSlot(uint itemId)
    {
        var inventory = InventoryManager.Instance();
        var container = inventory == null ? null : inventory->GetInventoryContainer(InventoryType.EquippedItems);
        if (container == null || !container->IsLoaded)
            return -1;
        for (var slot = 0; slot < WornSlots; slot++)
        {
            var item = container->GetInventorySlot(slot);
            if (item != null && item->ItemId == itemId)
                return slot;
        }

        return -1;
    }

    private static InventoryType? Container(QuestArmouryPart part) => part switch
    {
        QuestArmouryPart.MainHand => InventoryType.ArmoryMainHand,
        QuestArmouryPart.OffHand => InventoryType.ArmoryOffHand,
        QuestArmouryPart.Head => InventoryType.ArmoryHead,
        QuestArmouryPart.Body => InventoryType.ArmoryBody,
        QuestArmouryPart.Hands => InventoryType.ArmoryHands,
        QuestArmouryPart.Waist => InventoryType.ArmoryWaist,
        QuestArmouryPart.Legs => InventoryType.ArmoryLegs,
        QuestArmouryPart.Feet => InventoryType.ArmoryFeets,
        QuestArmouryPart.Ears => InventoryType.ArmoryEar,
        QuestArmouryPart.Neck => InventoryType.ArmoryNeck,
        QuestArmouryPart.Wrists => InventoryType.ArmoryWrist,
        QuestArmouryPart.Rings => InventoryType.ArmoryRings,
        QuestArmouryPart.SoulCrystal => InventoryType.ArmorySoulCrystal,
        _ => null,
    };

    public Task<bool> IsTaxiStandUnlockedAsync(uint taxiStandId, CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var ui = UIState.Instance();
            return ui != null && taxiStandId >= FirstTaxiStand && ui->IsChocoboTaxiStandUnlocked(taxiStandId);
        }
    }, ct);

    public Task<bool> CanRegisterAetheryteAsync(uint aetheryteId, CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var player = PlayerState.Instance();
            if (player == null)
                return false;
            // The other free places belong to other platforms.
            foreach (var free in player->FreeAetheryteIds)
            {
                if (free == aetheryteId)
                    return false;
            }

            var place = false;
            var favourites = player->FavouriteAetherytes;
            for (var index = 0; index < Math.Min(player->FavouriteAetheryteCount, favourites.Length); index++)
            {
                if (favourites[index] == aetheryteId)
                    return false;
                place |= favourites[index] == 0;
            }

            return place || (player->IsPlayerStateFlagSet(PlayerStateFlag.IsLoginSecurityToken) && player->FreeAetheryteIds[0] == 0);
        }
    }, ct);
}
