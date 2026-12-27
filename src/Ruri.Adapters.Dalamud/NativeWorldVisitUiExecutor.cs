using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Executes the native world-visit UI chain (Lifestream's proven recipe, no IPC):
/// teleport next to an aetheryte, interact with it, pick the 拜访其他世界服务器 menu
/// entry, select the world in WorldTravelSelect, confirm the YesNo. Stage decisions
/// live in <see cref="WorldVisitUiChain"/> (offline-testable); this adapter only
/// observes and acts. All game access runs on the framework thread.
/// </summary>
public sealed class NativeWorldVisitUiExecutor : IDisposable
{
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objectTable;
    private readonly ILogger _logger;
    private readonly Func<bool> _worldReadySync;
    private readonly Func<uint, CancellationToken, Task<bool>> _teleportToAetheryte;
    private readonly Func<CancellationToken, Task<uint>> _pickCheapestAttunedAetheryte;
    private readonly TimeSpan _stageTimeout = TimeSpan.FromSeconds(45);
    private readonly TimeSpan _reactInterval = TimeSpan.FromSeconds(2);
    private readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan AutomoveStopTimeout = TimeSpan.FromSeconds(2);

    public NativeWorldVisitUiExecutor(
        IFramework framework,
        IGameGui gameGui,
        IObjectTable objectTable,
        ILogger logger,
        Func<bool> worldReadySync,
        Func<uint, CancellationToken, Task<bool>> teleportToAetheryte,
        Func<CancellationToken, Task<uint>> pickCheapestAttunedAetheryte)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _worldReadySync = worldReadySync ?? throw new ArgumentNullException(nameof(worldReadySync));
        _teleportToAetheryte = teleportToAetheryte ?? throw new ArgumentNullException(nameof(teleportToAetheryte));
        _pickCheapestAttunedAetheryte = pickCheapestAttunedAetheryte
            ?? throw new ArgumentNullException(nameof(pickCheapestAttunedAetheryte));
    }

    /// <summary>
    /// Runs the chain until the visit transition starts or a stage times out.
    /// Returns true when the world change began loading.
    /// </summary>
    public async Task<bool> RunAsync(string targetWorld, CancellationToken cancellationToken)
    {
        var stage = WorldVisitUiStage.Idle;
        var stageDeadline = MonotonicClock.UtcNow + _stageTimeout;
        var actedStage = WorldVisitUiStage.Idle;
        var actedAt = DateTime.MinValue;
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromMinutes(4);
        var automoveEnabled = false;
        var dispatched = false;
        var interacted = false;
        // Windows the player had open: not the chain's to close (until they close once by themselves).
        var openBefore = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            foreach (var name in await _framework.Run(VisibleChainWindows, cancellationToken).ConfigureAwait(false))
                openBefore.Add(name);
            while (MonotonicClock.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (openBefore.Count > 0)
                    openBefore.IntersectWith(await _framework.Run(VisibleChainWindows, cancellationToken).ConfigureAwait(false));

                var observations = await _framework.Run(
                        () => Observe(targetWorld),
                        cancellationToken)
                    .ConfigureAwait(false);
                var next = WorldVisitUiChain.Advance(stage, observations);

                if (next != stage)
                {
                    var previous = stage;
                    _logger.Information($"[Nav] World visit UI chain: {stage} -> {next}.");
                    stage = next;
                    stageDeadline = MonotonicClock.UtcNow + _stageTimeout;
                    actedStage = WorldVisitUiStage.Idle;

                    if (previous == WorldVisitUiStage.ApproachAetheryte && automoveEnabled)
                    {
                        await StopAutomoveAsync().ConfigureAwait(false);
                        automoveEnabled = false;
                    }
                }
                else if (MonotonicClock.UtcNow > stageDeadline)
                {
                    _logger.Warning($"[Nav] World visit UI chain stalled at {stage}; giving up.");
                    return false;
                }

                if (stage == WorldVisitUiStage.Dispatched)
                {
                    dispatched = true;
                    return true;
                }

                // Re-fire the stage's action every couple of seconds: a dialog click can be
                // swallowed by the UI thread; without the retry the chain would stall until
                // the stage timeout even though the observation never changes.
                if ((actedStage != stage || MonotonicClock.UtcNow - actedAt > _reactInterval)
                    && !(stage == WorldVisitUiStage.ApproachAetheryte && automoveEnabled))
                {
                    actedStage = stage;
                    actedAt = MonotonicClock.UtcNow;
                    var actionSucceeded = await ActAsync(stage, targetWorld, cancellationToken)
                        .ConfigureAwait(false);
                    if (stage == WorldVisitUiStage.ApproachAetheryte && actionSucceeded)
                        automoveEnabled = true;
                    if (stage == WorldVisitUiStage.InteractAetheryte && actionSucceeded)
                        interacted = true;
                    if (!actionSucceeded && WorldVisitUiChain.ShouldAbortAfterActionFailure(stage))
                    {
                        _logger.Warning(
                            "[Nav] World visit UI chain could not dispatch the gateway teleport; "
                            + "giving up without waiting for the stage timeout.");
                        return false;
                    }
                }

                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }

            _logger.Warning("[Nav] World visit UI chain timed out.");
            return false;
        }
        finally
        {
            if (automoveEnabled)
                await StopAutomoveAsync().ConfigureAwait(false);
            // A failed chain must not leave the aetheryte menu open: it keeps the player occupied
            // and every later step fails (2026-11-23: GC supply stuck behind the 格里达尼亚新街 menu).
            if (!dispatched)
                await CloseLeftoverWindowsAsync(targetWorld, openBefore, interacted).ConfigureAwait(false);
        }
    }

    private unsafe List<string> VisibleChainWindows()
    {
        var result = new List<string>();
        foreach (var name in new[] { WorldVisitWindows.Confirm, WorldVisitWindows.WorldList, WorldVisitWindows.Menu })
        {
            var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
            if (addon != null && addon->IsVisible)
                result.Add(name);
        }

        return result;
    }

    /// <summary>True when the open window is one of the chain's (by its text).</summary>
    private unsafe bool IsChainWindow(string name, string targetWorld)
        => name switch
        {
            WorldVisitWindows.WorldList => true,
            WorldVisitWindows.Confirm => WorldVisitWindows.IsVisitConfirm(ReadConfirmText(), targetWorld),
            WorldVisitWindows.Menu => WorldVisitWindows.IsAetheryteMenu(
                ReadMenuEntries((AddonSelectString*)_gameGui.GetAddonByName<AtkUnitBase>(name, 1))),
            _ => false,
        };

    private unsafe string? ReadConfirmText()
    {
        var addon = _gameGui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
        return addon == null || !addon->AtkUnitBase.IsVisible || addon->PromptText == null
            ? null
            : global::Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)addon->PromptText->NodeText.StringPtr.Value).TextValue;
    }

    private static unsafe List<string> ReadMenuEntries(AddonSelectString* addon)
    {
        var result = new List<string>();
        if (addon == null || !addon->AtkUnitBase.IsVisible)
            return result;
        for (var i = 0; i < addon->PopupMenu.EntryCount; i++)
        {
            var name = addon->PopupMenu.EntryNames[i];
            result.Add(name.Value is null
                ? string.Empty
                : global::Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)name.Value).TextValue);
        }

        return result;
    }

    /// <summary>Closes what the failed chain itself opened; the player's own menus and prompts stay.</summary>
    private async Task CloseLeftoverWindowsAsync(string targetWorld, IReadOnlySet<string> openBefore, bool interacted)
    {
        if (!interacted)
            return;
        try
        {
            await _framework.Run(() =>
            {
                unsafe
                {
                    foreach (var name in VisibleChainWindows())
                    {
                        if (!WorldVisitWindows.ShouldClose(openBefore.Contains(name), IsChainWindow(name, targetWorld), interacted))
                        {
                            _logger.Information($"[Nav] Leaving {name} open: not opened by the world visit attempt.");
                            continue;
                        }

                        var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
                        if (addon != null && addon->IsVisible)
                        {
                            _logger.Information($"[Nav] Closing {name} left open by the world visit attempt.");
                            addon->Close(true);
                        }
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Nav] Could not close the world visit windows: {ex.Message}");
        }
    }

    private unsafe WorldVisitUiObservations Observe(string targetWorld)
    {
        var transitionStarted = !_worldReadySync();
        var (menuOpen, visitEntryAvailable, worldSelectOpen, confirmOpen, hasTarget) =
            ReadDialogs(targetWorld);
        var aetheryte = FindNearbyAetheryte();

        return new WorldVisitUiObservations(
            TransitionStarted: transitionStarted,
            AetheryteNearby: aetheryte is not null,
            AetheryteInInteractRange: aetheryte?.Proximity.InInteractRange == true,
            PlayerReady: !transitionStarted,
            AetheryteMenuOpen: menuOpen,
            WorldSelectOpen: worldSelectOpen,
            ConfirmOpen: confirmOpen,
            WorldSelectHasTarget: hasTarget,
            VisitEntryAvailable: visitEntryAvailable);
    }

    private unsafe (
        bool MenuOpen,
        bool VisitEntryAvailable,
        bool WorldSelectOpen,
        bool ConfirmOpen,
        bool HasTarget)
        ReadDialogs(string targetWorld)
    {
        var menu = _gameGui.GetAddonByName<AtkUnitBase>("SelectString", 1);
        var menuOpen = menu is not null && menu->IsVisible && menu->IsReady;
        var visitEntryAvailable = menuOpen
            && FindVisitEntryIndex((AddonSelectString*)menu) is not null;

        var worldSelect = _gameGui.GetAddonByName<AtkUnitBase>("WorldTravelSelect", 1);
        var worldSelectOpen = worldSelect is not null && worldSelect->IsVisible && worldSelect->IsReady;
        var hasTarget = false;
        if (worldSelectOpen)
        {
            var worlds = ReadVisitableWorlds();
            hasTarget = worlds.FindIndex(w =>
                w.Contains(targetWorld, StringComparison.OrdinalIgnoreCase)) >= 0;
        }

        var confirm = _gameGui.GetAddonByName<AtkUnitBase>("SelectYesno", 1);
        // Only the visit's own confirmation; any other yes/no window is not the chain's to answer.
        var confirmOpen = confirm is not null && confirm->IsVisible && confirm->IsReady
            && WorldVisitWindows.IsVisitConfirm(ReadConfirmText(), targetWorld);

        return (menuOpen, visitEntryAvailable, worldSelectOpen, confirmOpen, hasTarget);
    }

    private async Task<bool> ActAsync(
        WorldVisitUiStage stage,
        string targetWorld,
        CancellationToken cancellationToken)
    {
        switch (stage)
        {
            case WorldVisitUiStage.TeleportToAetheryte:
            {
                var aetheryteId = await _pickCheapestAttunedAetheryte(cancellationToken).ConfigureAwait(false);
                if (aetheryteId == 0)
                {
                    _logger.Warning(
                        "[Nav] World visit chain: no attuned aetheryte found to teleport to.");
                    return false;
                }
                _logger.Information(
                    $"[Nav] World visit chain: teleporting to aetheryte {aetheryteId} to start the visit.");
                return await _teleportToAetheryte(aetheryteId, cancellationToken).ConfigureAwait(false);
            }

            case WorldVisitUiStage.WaitForAetheryteArrival:
                return await _framework.Run(() =>
                {
                    var nearby = FindNearbyAetheryte();
                    if (nearby is null)
                    {
                        _logger.Information(
                            $"[Nav] World visit arrival wait: playerReady={_worldReadySync()}, "
                            + "no targetable aetheryte within 30y.");
                    }
                    else
                    {
                        _logger.Information(
                            $"[Nav] World visit arrival wait: playerReady={_worldReadySync()}, "
                            + $"aetheryte baseId={nearby.Value.Object.BaseId}, "
                            + $"distance={nearby.Value.Proximity.Distance3D:F1}y, "
                            + $"interactRange={nearby.Value.Proximity.InInteractRange}.");
                    }
                    return true;
                }, cancellationToken).ConfigureAwait(false);

            case WorldVisitUiStage.ApproachAetheryte:
                return await _framework.Run(() =>
                {
                    unsafe
                    {
                        var nearby = FindNearbyAetheryte();
                        if (nearby is null)
                            return false;

                        var targetSystem = TargetSystem.Instance();
                        if (targetSystem == null)
                            return false;

                        targetSystem->Target = (GameObject*)nearby.Value.Object.Address;
                        if (!ExecuteGameCommand("/lockon")
                            || !ExecuteGameCommand("/automove on"))
                            return false;

                        _logger.Information(
                            "[Nav] World visit chain: approaching aetheryte "
                            + $"baseId={nearby.Value.Object.BaseId} from "
                            + $"{nearby.Value.Proximity.Distance3D:F1}y.");
                        return true;
                    }
                }, cancellationToken).ConfigureAwait(false);

            case WorldVisitUiStage.InteractAetheryte:
                return await _framework.Run(() =>
                {
                    unsafe
                    {
                        var aetheryte = FindNearbyAetheryte();
                        if (aetheryte is null || !aetheryte.Value.Proximity.InInteractRange)
                            return false;
                        var targetSystem = TargetSystem.Instance();
                        targetSystem->InteractWithObject(
                            (GameObject*)aetheryte.Value.Object.Address,
                            false);
                        _logger.Information(
                            "[Nav] World visit chain: interacted with the aetheryte at "
                            + $"{aetheryte.Value.Proximity.Distance3D:F1}y.");
                        return true;
                    }
                }, cancellationToken).ConfigureAwait(false);

            case WorldVisitUiStage.SelectVisitEntry:
                return await _framework.Run(() =>
                {
                    unsafe
                    {
                    var addon = _gameGui.GetAddonByName<AtkUnitBase>("SelectString", 1);
                    if (addon is null || !addon->IsVisible || !addon->IsReady)
                        return false;
                    var entry = FindVisitEntryIndex((AddonSelectString*)addon);
                    if (entry is null)
                        return false;
                    FireCallback(addon, [entry.Value]);
                    _logger.Information($"[Nav] World visit chain: selected menu entry {entry.Value}.");
                    return true;
                    }
                }, cancellationToken).ConfigureAwait(false);

            case WorldVisitUiStage.CloseInvalidAetheryteMenu:
                return await _framework.Run(() =>
                {
                    unsafe
                    {
                    var addon = _gameGui.GetAddonByName<AtkUnitBase>("SelectString", 1);
                    if (addon is null || !addon->IsVisible || !addon->IsReady)
                        return true;
                    if (!WorldVisitWindows.IsAetheryteMenu(ReadMenuEntries((AddonSelectString*)addon)))
                    {
                        _logger.Warning("[Nav] World visit chain: the open menu is not an aetheryte's; leaving it alone.");
                        return false;
                    }

                    FireCallback(addon, [-1]);
                    _logger.Warning(
                        "[Nav] World visit chain: nearby crystal has no world-visit entry; "
                        + "closing its menu and moving to a starting-city gateway.");
                    return true;
                    }
                }, cancellationToken).ConfigureAwait(false);

            case WorldVisitUiStage.SelectWorld:
                return await _framework.Run(() =>
                {
                    unsafe
                    {
                    var addon = _gameGui.GetAddonByName<AtkUnitBase>("WorldTravelSelect", 1);
                    if (addon is null || !addon->IsVisible || !addon->IsReady)
                        return false;
                    var worlds = ReadVisitableWorlds();
                    var index = worlds.FindIndex(w =>
                        w.Contains(targetWorld, StringComparison.OrdinalIgnoreCase));
                    if (index < 0)
                        return false;
                    var value = WorldVisitUiChain.WorldSelectCallbackValue(index);
                    FireCallback(addon, [0, value]);
                    _logger.Information(
                        $"[Nav] World visit chain: selected '{worlds[index]}' (slot {value}).");
                    return true;
                    }
                }, cancellationToken).ConfigureAwait(false);

            case WorldVisitUiStage.ConfirmVisit:
                return await _framework.Run(() =>
                {
                    unsafe
                    {
                    var addon = _gameGui.GetAddonByName<AtkUnitBase>("SelectYesno", 1);
                    if (addon is null || !addon->IsVisible || !addon->IsReady
                        || !WorldVisitWindows.IsVisitConfirm(ReadConfirmText(), targetWorld))
                        return false;
                    FireCallback(addon, [0]);
                    _logger.Information("[Nav] World visit chain: confirmed the world visit.");
                    return true;
                    }
                }, cancellationToken).ConfigureAwait(false);

            default:
                return true;
        }
    }

    private readonly record struct NearbyAetheryte(
        IGameObject Object,
        WorldVisitAetheryteProximity Proximity);

    private NearbyAetheryte? FindNearbyAetheryte()
    {
        var player = _objectTable.LocalPlayer;
        if (player is null)
            return null;

        NearbyAetheryte? nearest = null;
        foreach (var obj in _objectTable)
        {
            if (obj.ObjectKind != ObjectKind.Aetheryte || !obj.IsTargetable)
                continue;

            var delta = obj.Position - player.Position;
            var horizontalDistance = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
            var proximity = WorldVisitAetheryteProximityPolicy.Classify(
                horizontalDistance,
                delta.Y);
            if (!proximity.Nearby)
                continue;

            if (nearest is null
                || proximity.Distance3D < nearest.Value.Proximity.Distance3D)
                nearest = new NearbyAetheryte(obj, proximity);
        }

        return nearest;
    }

    private async Task StopAutomoveAsync()
    {
        // Runs from finally blocks, including after a stop; one framework callback is
        // enough, and the bound keeps unload or a stalled framework from holding the stop.
        using var bounded = new CancellationTokenSource(AutomoveStopTimeout);
        try
        {
            await _framework.Run(
                    () =>
                    {
                        unsafe
                        {
                            return ExecuteGameCommand("/automove off");
                        }
                    },
                    bounded.Token)
                .WaitAsync(bounded.Token)
                .ConfigureAwait(false);
            _logger.Information("[Nav] World visit chain: automatic approach stopped.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Nav] Failed to stop world-visit automatic approach.");
        }
    }

    private static unsafe bool ExecuteGameCommand(string command)
    {
        var uiModule = UIModule.Instance();
        if (uiModule == null)
            return false;

        var commandString = Utf8String.FromString(command);
        if (commandString == null)
            return false;

        try
        {
            uiModule->ProcessChatBoxEntry(commandString);
            return true;
        }
        finally
        {
            commandString->Dtor();
            IMemorySpace.Free(commandString);
        }
    }

    /// <summary>
    /// Finds the "visit another world server" entry in the aetheryte SelectString menu.
    /// CN clients name it 拜访其他世界服务器; match by keyword so sheet lookups stay
    /// unnecessary (Lifestream resolves the same text through QuestDialogueText).
    /// </summary>
    private static unsafe int? FindVisitEntryIndex(AddonSelectString* addon)
    {
        var entryCount = addon->PopupMenu.EntryCount;
        for (var i = 0; i < entryCount; i++)
        {
            var namePtr = addon->PopupMenu.EntryNames[i];
            if (namePtr.Value is null)
                continue;
            var text = global::Dalamud.Memory.MemoryHelper
                .ReadSeStringNullTerminated((nint)namePtr.Value)
                .TextValue;
            if (text.Contains("拜访", StringComparison.Ordinal)
                || text.Contains("其他世界", StringComparison.Ordinal)
                || text.Contains("其他服务器", StringComparison.Ordinal)
                || text.Contains("Visit Another World", StringComparison.Ordinal))
                return i;
        }

        return null;
    }

    /// <summary>
    /// Reads the visitable world list from the client's world-translate string array
    /// (indices 3..10), exactly like Lifestream's GetAvailableWorldDestinations.
    /// </summary>
    private static unsafe List<string> ReadVisitableWorlds()
    {
        var result = new List<string>();
        var arrays = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkModule
            .Instance()->AtkArrayDataHolder.StringArrays;
        var worldArray = arrays != null
            ? arrays[(int)StringArrayType.WorldTranslate]
            : null;
        if (worldArray == null)
            return result;

        for (var i = 3; i <= 10; i++)
        {
            var str = worldArray->StringArray[i];
            if (str.Value is null)
                continue;
            var worldName = global::Dalamud.Memory.MemoryHelper
                .ReadSeStringNullTerminated((nint)str.Value)
                .TextValue
                .Trim();
            if (string.IsNullOrEmpty(worldName))
                break;
            result.Add(worldName);
        }

        return result;
    }

    private static unsafe void FireCallback(AtkUnitBase* addon, int[] values)
    {
        Span<AtkValue> atkValues = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            atkValues[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
        }

        fixed (AtkValue* ptr = atkValues)
        {
            addon->FireCallback((uint)values.Length, ptr, true);
        }
    }

    public void Dispose()
    {
    }
}
