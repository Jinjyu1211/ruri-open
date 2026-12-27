using System;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Ruri.Fishing;

/// <summary>
/// Reads fishing state straight from client memory and sends fishing actions. Framework
/// thread only. One snapshot read touches a handful of pointers and the player's status
/// array; nothing is allocated.
/// </summary>
internal sealed unsafe class FishingGame : IFishingGame
{
    // The tug byte lives in a static the bite UI reads; same address AutoHook resolves.
    private const string TugSignature = "48 8D 35 ?? ?? ?? ?? 4C 8B CE";

    // ExecuteCommand 701 is the fishing command; sub-command 4 equips a bait item.
    private const int FishingCommand = 701;
    private const int FishingChangeBait = 4;
    private const ushort ItemExtraParam = 65535;
    private const uint HqOffset = 1_000_000;

    private const string YesNoAddon = "SelectYesno";

    private readonly nint _tugAddress;
    private readonly IGameGui? _gameGui;

    public FishingGame(ISigScanner sigScanner, IGameGui? gameGui = null)
    {
        ArgumentNullException.ThrowIfNull(sigScanner);
        _gameGui = gameGui;
        _tugAddress = sigScanner.TryGetStaticAddressFromSig(TugSignature, out var address) ? address : 0;
    }

    /// <summary>False when the tug signature did not resolve on this client build.</summary>
    public bool CanReadTug => _tugAddress != 0;

    public bool TryRead(out FishingSnapshot snapshot)
    {
        snapshot = default;
        var player = (BattleChara*)Control.GetLocalPlayer();
        var playerState = PlayerState.Instance();
        if (player == null || playerState == null)
            return false;

        snapshot.State = ReadLineState();
        snapshot.Tug = _tugAddress == 0 ? FishTug.Unknown : ToTug(*(byte*)_tugAddress);
        snapshot.Gp = player->GatheringPoints;
        snapshot.MaxGp = player->MaxGatheringPoints;
        snapshot.Level = player->Level;
        snapshot.CurrentBait = playerState->FishingBait;
        ReadOcean(ref snapshot);
        ReadWeather(ref snapshot);
        ReadStatuses(player, ref snapshot);
        return true;
    }

    // GetActionStatus already reports a running recast (582) and anything else that blocks the
    // action; it is the check AutoHook and GatherBuddyReborn use. IsActionOffCooldown was also
    // required here and kept Cast "not ready" at the water (2026-10-22: the fisher never cast
    // while the arrival check, which used GetActionStatus alone, said Cast was usable).
    public bool IsActionReady(uint actionId)
        => ActionStatus(actionId) == 0;

    /// <summary>The game's answer to "can I use this action now": 0 = yes, otherwise a LogMessage id explaining why not; uint.MaxValue when unreadable.</summary>
    public uint ActionStatus(uint actionId)
    {
        var manager = ActionManager.Instance();
        return manager == null ? uint.MaxValue : manager->GetActionStatus(ActionType.Action, actionId);
    }

    public bool IsItemReady(uint itemId)
    {
        var manager = ActionManager.Instance();
        return manager != null && manager->GetActionStatus(ActionType.Item, itemId) == 0;
    }

    public int ItemCount(uint itemId)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return 0;
        return itemId >= HqOffset
            ? inventory->GetInventoryItemCount(itemId - HqOffset, true)
            : inventory->GetInventoryItemCount(itemId) + CosmopouchCount(inventory, itemId);
    }

    // Cosmic exploration mission bait lives in the cosmo pouch (InventoryType 5000/5001), not the bags.
    private static readonly InventoryType[] Cosmopouches = [InventoryType.Cosmopouch1, InventoryType.Cosmopouch2];

    private static int CosmopouchCount(InventoryManager* inventory, uint itemId)
    {
        var total = 0;
        foreach (var type in Cosmopouches)
        {
            var container = inventory->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId)
                    total += slot->Quantity;
            }
        }

        return total;
    }

    public bool UseAction(uint actionId)
    {
        var manager = ActionManager.Instance();
        return manager != null && manager->UseAction(ActionType.Action, actionId);
    }

    public bool UseItem(uint itemId)
    {
        var manager = ActionManager.Instance();
        return manager != null && manager->UseAction(ActionType.Item, itemId, extraParam: ItemExtraParam);
    }

    public bool ChangeBait(uint baitId)
        => baitId != 0 && GameMain.ExecuteCommand(FishingCommand, FishingChangeBait, (int)baitId, 0, 0);

    public int? ReadCollectablePrompt()
    {
        var addon = Prompt();
        return addon == null || addon->PromptText == null ? null : CollectablePrompt.Parse(addon->PromptText->NodeText.ToString());
    }

    public bool AnswerCollectablePrompt(bool keep)
    {
        var addon = Prompt();
        if (addon == null)
            return false;
        var value = new AtkValue { Type = AtkValueType.Int, Int = keep ? 0 : 1 };
        addon->AtkUnitBase.FireCallback(1, &value, true);
        return true;
    }

    private AddonSelectYesno* Prompt()
    {
        if (_gameGui == null)
            return null;
        var addon = _gameGui.GetAddonByName<AddonSelectYesno>(YesNoAddon, 1);
        return addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady ? null : addon;
    }

    private static LineState ReadLineState()
    {
        var framework = EventFramework.Instance();
        if (framework == null)
            return LineState.Off;
        var handler = framework->EventHandlerModule.FishingEventHandler;
        if (handler == null)
            return LineState.Off;

        return handler->State switch
        {
            FishingState.None => LineState.Off,
            FishingState.PoleReady => LineState.Ready,
            FishingState.LineInWater or FishingState.AmbitiousLure or FishingState.ModestLure => LineState.Waiting,
            FishingState.Bite => LineState.Bite,
            _ => LineState.Busy,
        };
    }

    private static void ReadWeather(ref FishingSnapshot snapshot)
    {
        var weather = WeatherManager.Instance();
        if (weather == null)
            return;
        snapshot.Weather = weather->GetCurrentWeather();
        var game = GameMain.Instance();
        var territory = game == null ? 0u : game->CurrentTerritoryTypeId;
        // Weather periods are 8 Eorzean hours; -8 is the period before the current one.
        if (territory != 0)
            snapshot.PreviousWeather = weather->GetWeatherForHour((ushort)territory, -8);
    }

    private static void ReadOcean(ref FishingSnapshot snapshot)
    {
        var framework = EventFramework.Instance();
        if (framework == null)
            return;
        var ocean = framework->GetInstanceContentOceanFishing();
        if (ocean == null)
            return;
        snapshot.InOceanFishing = true;
        snapshot.SpectralCurrent = ocean->SpectralCurrentActive;
    }

    private static FishTug ToTug(byte value)
        => value switch
        {
            (byte)FishTug.Weak => FishTug.Weak,
            (byte)FishTug.Strong => FishTug.Strong,
            (byte)FishTug.Legendary => FishTug.Legendary,
            _ => FishTug.Unknown,
        };

    private static void ReadStatuses(BattleChara* player, ref FishingSnapshot snapshot)
    {
        var statuses = player->GetStatusManager();
        if (statuses == null)
            return;

        var buffs = FishingBuffs.None;
        foreach (ref readonly var status in statuses->Status)
        {
            switch (status.StatusId)
            {
                case 0:
                    break;
                case (ushort)FishingStatuses.FishersIntuition: buffs |= FishingBuffs.Intuition; break;
                case (ushort)FishingStatuses.AnglersFortune: buffs |= FishingBuffs.Patience; break;
                case (ushort)FishingStatuses.Chum: buffs |= FishingBuffs.Chum; break;
                case (ushort)FishingStatuses.CollectorsGlove: buffs |= FishingBuffs.CollectorsGlove; break;
                case (ushort)FishingStatuses.IdenticalCast: buffs |= FishingBuffs.IdenticalCast; break;
                case (ushort)FishingStatuses.SurfaceSlap: buffs |= FishingBuffs.SurfaceSlap; break;
                case (ushort)FishingStatuses.PrizeCatch: buffs |= FishingBuffs.PrizeCatch; break;
                case (ushort)FishingStatuses.MakeshiftBait: buffs |= FishingBuffs.MakeshiftBait; break;
                case (ushort)FishingStatuses.NaturesBounty: buffs |= FishingBuffs.NaturesBounty; break;
                case (ushort)FishingStatuses.VitalSight: buffs |= FishingBuffs.VitalSight; break;
                case (ushort)FishingStatuses.FishEyes: buffs |= FishingBuffs.FishEyes; break;
                case (ushort)FishingStatuses.Snagging: buffs |= FishingBuffs.Snagging; break;
                case (ushort)FishingStatuses.AnglersArt: snapshot.AnglersArt = status.Param; break;
                case (ushort)FishingStatuses.AmbitiousLure:
                case (ushort)FishingStatuses.ModestLure:
                    snapshot.LureStacks = Math.Max(snapshot.LureStacks, (int)status.Param);
                    break;
            }
        }

        snapshot.Buffs = buffs;
    }
}
