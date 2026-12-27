using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Ruri.Core.Timing;
using Ruri.Quests;
using Ruri.Quests.Engine;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Teleports, city aethernet and where the crystals stand.</summary>
public sealed partial class DalamudQuestGame
{
    private const uint TeleportAction = 5;
    private const ushort FirmamentQuest = 3672;
    private const float ShardReach = 20f;
    private const float MovedDistance = 5f;
    private const string TelepotTown = "TelepotTown";
    private const string SelectString = "SelectString";

    // Addon 2720 and the entry of the Foundation aetheryte (CN client 2026-11-23).
    private const string AethernetEntry = "都市传送网";
    private const string FirmamentEntry = "天穹街";

    private static readonly TimeSpan CastStart = TimeSpan.FromSeconds(3);

    // The game may ask first whether to use a ticket; the quest windows answer it.
    private static readonly TimeSpan TicketLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WindowLimit = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan DepartLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LifestreamLimit = TimeSpan.FromSeconds(20);

    // Crystals are in the first two files, those of the Firmament in the third.
    private static readonly string[] LevelFiles = ["planevent", "planmap", "planlive"];

    private readonly ConcurrentDictionary<uint, IReadOnlyDictionary<uint, Vector3>> _positions = new();

    public Task<QuestAetheryte?> AetheryteAsync(uint aetheryteId, CancellationToken ct)
        => Task.FromResult(_names.IsFirmament(aetheryteId)
            ? new QuestAetheryte(aetheryteId, QuestNameTable.FirmamentTerritory, true)
            : _sheets.Value.Aetherytes.GetValueOrDefault(aetheryteId));

    public Task<bool> IsAetheryteAttunedAsync(uint aetheryteId, CancellationToken ct)
        => Run(() =>
        {
            RequireLogin();
            return IsAttuned(aetheryteId);
        }, ct);

    public Task<bool> IsAetherCurrentUnlockedAsync(uint aetherCurrentId, CancellationToken ct)
        => Run(() =>
        {
            unsafe
            {
                RequireLogin();
                var player = PlayerState.Instance();
                return player != null && player->IsAetherCurrentUnlocked(aetherCurrentId);
            }
        }, ct);

    /// <summary>The Firmament's crystals are open once the district is.</summary>
    private unsafe bool IsAttuned(uint aetheryteId)
    {
        if (_names.IsFirmament(aetheryteId))
            return QuestManager.IsQuestComplete(FirmamentQuest);
        var ui = UIState.Instance();
        return ui != null && ui->IsAetheryteUnlocked(aetheryteId);
    }

    public Task<uint> MainAetheryteAsync(uint territory, CancellationToken ct)
    {
        var aetherytes = _sheets.Value.Aetherytes;
        var named = _data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territory)?.Aetheryte.RowId ?? 0;
        return Task.FromResult(aetherytes.TryGetValue(named, out var main) && main.Territory == territory && !main.IsShard
            ? named
            : aetherytes.Values.Where(entry => entry.Territory == territory && !entry.IsShard).Select(static entry => entry.Id).DefaultIfEmpty().Min());
    }

    public Task<IReadOnlyDictionary<uint, Vector3>> AetherytePositionsAsync(uint territory, CancellationToken ct)
        => _positions.TryGetValue(territory, out var known)
            ? Task.FromResult(known)
            // Reads level files of the client; off the game thread.
            : Task.Run(() => _positions.GetOrAdd(territory, ReadPositions), ct);

    private IReadOnlyDictionary<uint, Vector3> ReadPositions(uint territory)
    {
        var result = new Dictionary<uint, Vector3>();
        foreach (var (id, position) in CrystalsInLevel(territory))
            result.TryAdd(id, position);
        foreach (var row in _data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>().Where(row => row.Territory.RowId == territory))
        {
            // City gates have no crystal; their rows name where one arrives.
            foreach (var level in row.Level)
            {
                if (level.ValueNullable is { } place && place.RowId != 0 && place.Territory.RowId == territory)
                    result.TryAdd(row.RowId, new Vector3(place.X, place.Y, place.Z));
            }
        }

        foreach (var (id, arrival) in _names.Arrivals)
        {
            if (arrival.Territory == territory)
                result.TryAdd(id, arrival.Position);
        }

        return result;
    }

    private IEnumerable<(uint Id, Vector3 Position)> CrystalsInLevel(uint territory)
    {
        var background = _data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territory)?.Bg.ExtractText() ?? string.Empty;
        var end = background.IndexOf("/level/", StringComparison.Ordinal);
        if (end < 0)
            yield break;
        foreach (var name in LevelFiles)
        {
            LgbFile? file = null;
            try
            {
                file = _data.GetFile<LgbFile>($"bg/{background[..end]}/level/{name}.lgb");
            }
            catch (Exception ex)
            {
                _log.Warning($"[Quest] Level file {name} of territory {territory} could not be read: {ex.Message}");
            }

            if (file is null)
                continue;
            foreach (var entry in file.Layers.SelectMany(static layer => layer.InstanceObjects))
            {
                uint? id = entry.Object switch
                {
                    LayerCommon.AetheryteInstanceObject aetheryte => aetheryte.ParentData.BaseId,
                    LayerCommon.EventInstanceObject thing when _names.FirmamentPlaces.ContainsKey(thing.ParentData.BaseId) => thing.ParentData.BaseId,
                    _ => null,
                };
                if (id is { } found)
                    yield return (found, new Vector3(entry.Transform.Translation.X, entry.Transform.Translation.Y, entry.Transform.Translation.Z));
            }
        }
    }

    /// <summary>Starts the teleport; true once the cast (or the loading screen) is seen.</summary>
    public async Task<bool> TeleportAsync(uint aetheryteId, CancellationToken ct)
    {
        if (_names.IsFirmament(aetheryteId) || _sheets.Value.Aetherytes.GetValueOrDefault(aetheryteId) is not { IsShard: false })
            return false;
        var sent = await Run(() =>
        {
            unsafe
            {
                var actions = ActionManager.Instance();
                return actions != null && !IsBusy() && !_condition[ConditionFlag.InCombat] && IsAttuned(aetheryteId)
                    && actions->GetActionStatus(ActionType.Action, TeleportAction) == 0
                    && NativeTelepo.Teleport(aetheryteId);
            }
        }, ct).ConfigureAwait(false);
        if (!sent)
            return false;
        var asked = false;
        var started = await UntilAsync(() =>
        {
            asked |= IsReady("SelectYesno");
            return IsCastingOrLoading() || asked;
        }, CastStart, ct).ConfigureAwait(false);
        return started && (!asked || await UntilAsync(IsCastingOrLoading, TicketLimit, ct).ConfigureAwait(false));
    }

    private bool IsCastingOrLoading()
        => _condition[ConditionFlag.Casting] || _condition[ConditionFlag.Casting87] || IsLoading();

    private bool IsLoading() => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];

    /// <summary>
    /// Opens the aethernet at the crystal and picks the destination by its row in the game's own list; Lifestream does
    /// it when the window cannot be used. True once the player is on the way.
    /// </summary>
    public async Task<bool> AethernetAsync(uint fromShard, uint toShard, CancellationToken ct)
    {
        if (fromShard == toShard)
            return false;
        var start = await PositionAsync(ct).ConfigureAwait(false);
        var territory = await TerritoryAsync(ct).ConfigureAwait(false);
        if (start is not { } from || await FindObjectAsync(fromShard, ct).ConfigureAwait(false) is not { } crystal
            || Vector3.Distance(crystal.Position, from) > ShardReach)
            return false;

        bool Left() => IsLoading() || _clientState.TerritoryType != territory
            || (_objects.LocalPlayer is { } player && Vector3.Distance(player.Position, from) > MovedDistance);

        if (await OpenAndPickAsync(crystal, fromShard, toShard, Left, ct).ConfigureAwait(false))
            return await UntilAsync(Left, DepartLimit, ct).ConfigureAwait(false);
        await CloseAethernetAsync(ct).ConfigureAwait(false);
        // The game may have started all the same.
        if (await Run(Left, ct).ConfigureAwait(false))
            return true;
        return await Run(() => CallLifestream(toShard), ct).ConfigureAwait(false)
            && await UntilAsync(Left, LifestreamLimit, ct).ConfigureAwait(false);
    }

    private static readonly TimeSpan ListSettle = TimeSpan.FromSeconds(2.5);

    private enum AethernetStep
    {
        Closed,
        Waiting,
        Sent,
        Failed,
    }

    private async Task<bool> OpenAndPickAsync(QuestObject crystal, uint fromShard, uint toShard, Func<bool> left, CancellationToken ct)
    {
        var deadline = MonotonicClock.UtcNow + WindowLimit;
        var nextInteract = DateTime.MinValue;
        var nextMenu = DateTime.MinValue;
        DateTime? listSince = null;
        while (MonotonicClock.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var step = await Run(() =>
            {
                if (left())
                    return AethernetStep.Sent;
                if (IsReady(TelepotTown))
                {
                    listSince ??= MonotonicClock.UtcNow;
                    return PickDestination(fromShard, toShard, MonotonicClock.UtcNow - listSince < ListSettle);
                }
                if (!IsReady(SelectString))
                    return IsBusy() ? AethernetStep.Waiting : AethernetStep.Closed;
                if (MonotonicClock.UtcNow < nextMenu)
                    return AethernetStep.Waiting;
                nextMenu = MonotonicClock.UtcNow + TimeSpan.FromSeconds(1);
                var entrance = toShard == QuestNameTable.FirmamentEntrance;
                if (!PickMenu(entrance ? FirmamentEntry : AethernetEntry))
                    return AethernetStep.Failed;
                return entrance ? AethernetStep.Sent : AethernetStep.Waiting;
            }, ct).ConfigureAwait(false);
            if (step is AethernetStep.Sent or AethernetStep.Failed)
                return step == AethernetStep.Sent;
            if (step == AethernetStep.Closed && MonotonicClock.UtcNow >= nextInteract)
            {
                nextInteract = MonotonicClock.UtcNow + TimeSpan.FromSeconds(3);
                await InteractAsync(crystal, ct).ConfigureAwait(false);
            }

            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        return false;
    }

    private unsafe AethernetStep PickDestination(uint fromShard, uint toShard, bool mayBeOld)
    {
        var agent = AgentTelepotTown.Instance();
        if (agent == null || agent->Data == null || agent->Data->AetheryteCount == 0)
            return AethernetStep.Waiting;
        var place = _names.FirmamentPlaces.GetValueOrDefault(toShard);
        var entries = agent->Data->Entries;
        var count = Math.Min(agent->Data->AetheryteCount, entries.Length);
        // Right after the window opens the list is still the one of the last crystal (seen live 2026-11-24).
        for (var index = 0; mayBeOld && index < count; index++)
        {
            if (entries[index].IsCurrent && entries[index].AetheryteId != fromShard)
                return AethernetStep.Waiting;
        }

        for (var index = 0; index < count; index++)
        {
            ref var entry = ref entries[index];
            var matches = place == 0 ? entry.AetheryteId == toShard : entry.PlaceNameId == place || entry.PlaceNameId2 == place;
            if (!matches)
                continue;
            if (entry.IsLocked || entry.IsUnusable || entry.IsCurrent)
            {
                var all = new System.Text.StringBuilder();
                for (var i = 0; i < count; i++)
                    all.Append($" {i}:{entries[i].AetheryteId}/{entries[i].PlaceNameId}/{(entries[i].IsLocked ? "L" : "")}{(entries[i].IsUnusable ? "U" : "")}{(entries[i].IsCurrent ? "C" : "")}");
                _log.Information($"[Quest] Aethernet list:{all}");
                _log.Warning($"[Quest] Aethernet destination {toShard} is not usable (locked {entry.IsLocked}, unusable {entry.IsUnusable}, current {entry.IsCurrent}).");
                return AethernetStep.Failed;
            }

            agent->TeleportToAetheryte((byte)index);
            return AethernetStep.Sent;
        }

        _log.Warning($"[Quest] The aethernet list has no entry for {toShard}.");
        return AethernetStep.Failed;
    }

    private unsafe bool PickMenu(string text)
    {
        var addon = _gameGui.GetAddonByName<AddonSelectString>(SelectString, 1);
        if (addon == null)
            return false;
        var names = addon->PopupMenu.PopupMenu.EntryNames;
        var count = addon->PopupMenu.PopupMenu.EntryCount;
        for (var index = 0; names != null && index < count; index++)
        {
            if (names[index].Value == null
                || !MemoryHelper.ReadSeStringNullTerminated((nint)names[index].Value).TextValue.Contains(text, StringComparison.Ordinal))
                continue;
            var value = new AtkValue { Type = AtkValueType.Int, Int = index };
            addon->AtkUnitBase.FireCallback(1, &value, true);
            return true;
        }

        return false;
    }

    /// <summary>An open list or menu keeps the player from moving.</summary>
    private Task CloseAethernetAsync(CancellationToken ct)
        => Run(() =>
        {
            unsafe
            {
                foreach (var name in new[] { TelepotTown, SelectString })
                {
                    if (!IsReady(name))
                        continue;
                    var value = new AtkValue { Type = AtkValueType.Int, Int = -1 };
                    _gameGui.GetAddonByName<AtkUnitBase>(name, 1)->FireCallback(1, &value, true);
                }

                return true;
            }
        }, ct);

    private bool CallLifestream(uint toShard)
    {
        try
        {
            if (_lifestreamBusy.InvokeFunc())
                return false;
            if (toShard == QuestNameTable.FirmamentEntrance)
                return _lifestreamFirmament.InvokeFunc();
            return _names.FirmamentPlaces.TryGetValue(toShard, out var place)
                ? _lifestreamAethernetByPlace.InvokeFunc(place)
                : _lifestreamAethernet.InvokeFunc(toShard);
        }
        catch (Exception ex)
        {
            _log.Warning($"[Quest] Lifestream did not take the aethernet trip to {toShard}: {ex.Message}");
            return false;
        }
    }
}
