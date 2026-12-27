using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.IoC;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Ruri.Core.Interfaces;
using Ruri.Fishing;
using Ruri.Gathering;

namespace Ruri.Adapters.Dalamud;

/// <summary>Production wiring: the real <see cref="FishingEngine"/> and the built-in fish catalog.</summary>
public static class BuiltInFishingServiceFactory
{
    public static BuiltInFishingService Create(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IGameInteropProvider interop,
        IPluginLog log,
        ILogger logger,
        IBuiltInFishCatalog? catalog,
        Func<FishingActionSettings> settings,
        INavigator? navigator = null,
        Func<Ruri.Core.Models.GatheringSettings>? movement = null)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        var services = pluginInterface.Create<Services>()
            ?? throw new InvalidOperationException("Dalamud 没有提供钓鱼所需的服务。");
        return new(
            framework,
            logger,
            new EngineFisher(
                FishingEngine.Create(framework, interop, services.SigScanner, services.Chat, services.GameGui, services.Objects, log,
                    System.IO.Path.Combine(pluginInterface.GetPluginConfigDirectory(), "ruri-bitetimes.json")),
                services.Objects,
                services.Condition,
                services.ClientState,
                services.Data,
                services.Chat,
                services.Toast,
                new Ruri.Gathering.Game.NavigationIpc(pluginInterface)),
            catalog == null ? null : new CatalogProfileSource(catalog),
            settings,
            navigator,
            catalog == null ? null : catalog.LearnFishingStandPoint,
            movement);
    }

    // Constructor injection: Dalamud injects [PluginService] properties before running the
    // constructor, so "= null!" property initializers would wipe them back to null.
    private sealed class Services(ISigScanner sigScanner, IChatGui chat, IGameGui gameGui, IObjectTable objects, ICondition condition,
        IClientState clientState, IDataManager data, IToastGui toast)
    {
        public IToastGui Toast { get; } = toast;
        public IClientState ClientState { get; } = clientState;
        public IDataManager Data { get; } = data;
        public ICondition Condition { get; } = condition;
        public ISigScanner SigScanner { get; } = sigScanner;
        public IChatGui Chat { get; } = chat;
        public IGameGui GameGui { get; } = gameGui;
        public IObjectTable Objects { get; } = objects;
    }

    private sealed unsafe class EngineFisher(
        FishingEngine engine,
        IObjectTable objects,
        ICondition condition,
        IClientState clientState,
        IDataManager data,
        IChatGui chat,
        IToastGui toast,
        Ruri.Gathering.Game.NavigationIpc navigation) : IBuiltInFisher
    {
        private const uint DismountGeneralAction = 23;
        private const uint MountRouletteGeneralAction = 9;
        private uint _flightTerritory = uint.MaxValue;
        private uint _flightCurrentSet;

        public bool IsMountAnimating => condition[ConditionFlag.Mounting] || condition[ConditionFlag.Mounting71];

        public bool Mount(uint mountId)
        {
            var actions = ActionManager.Instance();
            if (actions == null)
                return false;
            if (mountId != 0 && actions->GetActionStatus(ActionType.Mount, mountId) == 0)
                return actions->UseAction(ActionType.Mount, mountId);
            return actions->GetActionStatus(ActionType.GeneralAction, MountRouletteGeneralAction) == 0
                && actions->UseAction(ActionType.GeneralAction, MountRouletteGeneralAction);
        }

        public bool CanFlyHere
        {
            get
            {
                var territory = clientState.TerritoryType;
                if (territory != _flightTerritory)
                {
                    _flightTerritory = territory;
                    _flightCurrentSet = data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territory)
                        ?.AetherCurrentCompFlgSet.RowId ?? 0;
                }

                var player = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
                return _flightCurrentSet != 0 && player != null && player->IsAetherCurrentZoneComplete(_flightCurrentSet);
            }
        }

        public string? UnavailableReason => engine.UnavailableReason;
        public bool IsRunning => engine.IsRunning;
        public string Status => engine.Status;
        public string? Fault => engine.Fault;
        public int TargetCatches => engine.TargetCatches;

        public bool TryStart(FishingPlan plan, out string detail) => engine.TryStart(plan, out detail);

        public void RequestStop() => engine.RequestStop();

        public bool IsSpearfishingWindowOpen => engine.IsSpearfishingWindowOpen;
        public bool IsGigging => engine.IsGigging;

        public IReadOnlyList<SpearNode> ReadSpearfishNodes() => engine.ReadSpearfishNodes();

        public string? InteractWithNode(ulong objectId, float maxDistance, SpearInteraction how)
            => engine.InteractWithNode(objectId, maxDistance, how);

        private const int MaxSpearMessages = 40;
        private readonly List<SpearMessage> _spearMessages = [];
        private bool _watchingSpear;

        public void WatchSpearMessages(bool on)
        {
            if (on == _watchingSpear)
                return;
            _watchingSpear = on;
            _spearMessages.Clear();
            if (on)
            {
                chat.LogMessage += OnLogMessage;
                toast.ErrorToast += OnErrorToast;
            }
            else
            {
                chat.LogMessage -= OnLogMessage;
                toast.ErrorToast -= OnErrorToast;
            }
        }

        public IReadOnlyList<SpearMessage> TakeSpearMessages()
        {
            var taken = _spearMessages.ToArray();
            _spearMessages.Clear();
            return taken;
        }

        private void OnLogMessage(global::Dalamud.Game.Chat.ILogMessage message)
        {
            if (_spearMessages.Count < MaxSpearMessages)
                _spearMessages.Add(new SpearMessage(message.LogMessageId, message.GameData.ValueNullable?.Text.ExtractText() ?? string.Empty));
        }

        private void OnErrorToast(ref global::Dalamud.Game.Text.SeStringHandling.SeString message, ref bool isHandled)
        {
            if (_spearMessages.Count < MaxSpearMessages)
                _spearMessages.Add(new SpearMessage(0, message.TextValue));
        }

        /// <summary>Conditions in which the client refuses an interaction.</summary>
        private static readonly ConditionFlag[] SpearBlockers =
        [
            ConditionFlag.BetweenAreas,
            ConditionFlag.BetweenAreas51,
            ConditionFlag.Casting,
            ConditionFlag.Casting87,
            ConditionFlag.Jumping,
            ConditionFlag.Jumping61,
            ConditionFlag.Mounting,
            ConditionFlag.Mounting71,
            ConditionFlag.MountOrOrnamentTransition,
            ConditionFlag.Occupied,
            ConditionFlag.Occupied30,
            ConditionFlag.Occupied33,
            ConditionFlag.Occupied38,
            ConditionFlag.Occupied39,
            ConditionFlag.OccupiedInEvent,
            ConditionFlag.OccupiedInQuestEvent,
            ConditionFlag.OccupiedInCutSceneEvent,
            ConditionFlag.ExecutingGatheringAction,
            ConditionFlag.Fishing,
        ];

        public SpearState ReadSpearState()
        {
            var player = objects.LocalPlayer;
            var (target, addons, window) = engine.ReadSpearUi();
            ConditionFlag? busy = null;
            foreach (var flag in SpearBlockers)
            {
                if (!condition[flag])
                    continue;
                busy = flag;
                break;
            }

            return new SpearState
            {
                Position = player?.Position,
                Rotation = player?.Rotation ?? 0,
                ClassJobId = player?.ClassJob.RowId ?? 0,
                Level = player?.Level ?? 0,
                OffHandItemId = OffHand(),
                SpearfishingUnlocked = QuestManager.Instance() == null || player == null
                    ? null
                    : QuestManager.IsQuestComplete(FishingQuests.Spearfishing),
                TargetId = target,
                Diving = condition[ConditionFlag.Diving],
                Gathering = condition[ConditionFlag.Gathering],
                Busy = busy?.ToString(),
                Conditions = string.Join(' ', condition.AsReadOnlySet()),
                WindowState = window,
                VisibleAddons = addons,
            };
        }

        private static uint? OffHand()
        {
            const int offHandSlot = 1;
            var manager = InventoryManager.Instance();
            var equipped = manager == null ? null : manager->GetInventoryContainer(InventoryType.EquippedItems);
            var slot = equipped == null || !equipped->IsLoaded ? null : equipped->GetInventorySlot(offHandSlot);
            return slot == null ? null : slot->ItemId;
        }

        public bool IsDiving => condition[ConditionFlag.Diving];

        public void StartGig(SpearfishTarget target, FishingActionSettings settings) => engine.StartGig(target, settings);

        public bool IsInOceanFishing => engine.IsInOceanFishing;

        public Vector3? PlayerPosition => objects.LocalPlayer?.Position;

        public float? PlayerRotation => objects.LocalPlayer?.Rotation;

        public bool IsMounted => MountGuard.IsMounted(condition);

        public void Dismount()
        {
            if (condition[ConditionFlag.Mounting] || condition[ConditionFlag.Mounting71])
                return;
            var actions = ActionManager.Instance();
            if (actions != null)
                actions->UseAction(ActionType.GeneralAction, DismountGeneralAction);
        }

        public void Face(float rotation)
        {
            if (objects.LocalPlayer is { } player)
                ((GameObject*)player.Address)->SetRotation(rotation);
        }

        public bool CanCast
        {
            get
            {
                var actions = ActionManager.Instance();
                return actions != null && actions->GetActionStatus(ActionType.Action, FishingActions.Cast) == 0;
            }
        }

        public Vector3? NearestMeshPoint(Vector3 position, float horizontal, float vertical)
        {
            try
            {
                return navigation.NearestPoint(position, horizontal, vertical);
            }
            catch
            {
                // No pathfinding plugin, or mesh not built yet.
                return null;
            }
        }

        public void Dispose()
        {
            WatchSpearMessages(false);
            engine.Dispose();
        }
    }

    /// <summary>Maps the gathering engine's fish records onto the fisher's own profile type.</summary>
    private sealed class CatalogProfileSource(IBuiltInFishCatalog catalog) : IFishProfileSource
    {
        // One order looks the same few fish up repeatedly (target, chain, predators). Misses
        // are not cached: the engine may simply not be created yet.
        private readonly Dictionary<uint, FishProfile> _cache = new();

        public bool TryGet(uint itemId, out FishProfile? profile, out string detail)
        {
            if (_cache.TryGetValue(itemId, out var cached))
            {
                profile = cached;
                detail = cached.Name;
                return true;
            }

            if (!catalog.TryGetFish(itemId, out var info, out detail) || info == null)
            {
                profile = null;
                return false;
            }

            profile = new FishProfile(info.ItemId, info.Name)
            {
                Tug = info.Bite switch
                {
                    FishBite.Weak => FishTug.Weak,
                    FishBite.Strong => FishTug.Strong,
                    FishBite.Legendary => FishTug.Legendary,
                    _ => FishTug.Unknown,
                },
                Hookset = info.HookSet switch
                {
                    FishHookSet.Precise => FishHookset.Precise,
                    FishHookSet.Powerful => FishHookset.Powerful,
                    _ => FishHookset.Unknown,
                },
                InitialBaitId = info.InitialBaitId,
                MoochChain = info.MoochChain,
                Predators = info.Predators,
                Lure = info.Lure switch
                {
                    FishLure.Ambitious => FishLureKind.Ambitious,
                    FishLure.Modest => FishLureKind.Modest,
                    _ => FishLureKind.None,
                },
                IsCollectable = info.IsCollectable,
                IsSpearfish = info.IsSpearfish,
                SpearfishSize = info.SpearfishSize,
                SpearfishSpeed = info.SpearfishSpeed,
            };
            _cache[itemId] = profile;
            return true;
        }
    }
}
