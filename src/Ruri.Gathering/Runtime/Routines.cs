using System;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Ruri.Gathering.Data;
using Ruri.Gathering.Game;

namespace Ruri.Gathering.Runtime;

internal enum RoutineState
{
    Running,
    Done,
    Failed,
}

/// <summary>
/// A short UI or travel procedure the controller runs between nodes. Each tick does at most
/// one game command; every routine has an overall deadline.
/// </summary>
internal abstract class Routine
{
    private readonly long _deadline;
    protected long NextAt;

    protected Routine(GameClient client, long timeoutMs, string status)
    {
        Client    = client;
        Status    = status;
        _deadline = Environment.TickCount64 + timeoutMs;
    }

    protected GameClient Client { get; }

    public string  Status { get; protected set; }
    public string? Error  { get; protected set; }

    public RoutineState Tick(long now)
    {
        if (now > _deadline)
        {
            Error ??= $"{Status}超时。";
            return RoutineState.Failed;
        }

        if (now < NextAt)
            return RoutineState.Running;
        return Step(now);
    }

    protected abstract RoutineState Step(long now);

    protected RoutineState Wait(long now, long ms)
    {
        NextAt = now + ms;
        return RoutineState.Running;
    }

    protected RoutineState Fail(string reason)
    {
        Error = reason;
        return RoutineState.Failed;
    }
}

/// <summary>Self-repair with dark matter: open the window, repair all, confirm, close.</summary>
internal sealed unsafe class RepairRoutine(GameClient client, int belowPercent) : Routine(client, 20_000, "修理装备")
{
    private int _step;

    protected override RoutineState Step(long now)
    {
        var repair = Client.Addon("Repair");
        switch (_step)
        {
            case 0:
                if (repair == null)
                {
                    if (Client.CanAct)
                        Client.UseGeneralAction(6);
                    return Wait(now, 800);
                }

                GameClient.FireCallback(repair, true, 0);
                _step = 1;
                return Wait(now, 500);
            case 1:
                var yesNo = Client.Addon("SelectYesno");
                if (yesNo == null)
                    return Wait(now, 200);
                GameClient.FireCallback(yesNo, true, 0);
                _step = 2;
                return Wait(now, 1500);
            default:
                if (Client[ConditionFlag.Occupied39])
                    return Wait(now, 200);
                if (repair != null)
                {
                    GameClient.FireCallback(repair, true, -1);
                    return Wait(now, 500);
                }

                return Client.LowestGearConditionPercent() < belowPercent
                    ? Fail("修理后耐久仍然不足（需要对应生产职业等级和暗物质）。")
                    : RoutineState.Done;
        }
    }
}

/// <summary>
/// Aetherial reduction one item at a time through the reduction list (the client reduces the
/// first eligible collectable), until no reducible collectable remains.
/// </summary>
internal sealed unsafe class ReductionRoutine(GameClient client, Func<bool> hasReducible) : Routine(client, 240_000, "精选收藏品")
{
    private int _step;
    private int _count;

    protected override RoutineState Step(long now)
    {
        var selector = Client.Addon("PurifyItemSelector");
        var result   = Client.Addon("PurifyResult");
        switch (_step)
        {
            case 0:
                if (result != null)
                {
                    GameClient.FireCallback(result, true, -1);
                    return Wait(now, 400);
                }

                if (!hasReducible() || _count >= 140)
                {
                    if (selector != null)
                    {
                        GameClient.FireCallback(selector, true, -1);
                        return Wait(now, 500);
                    }

                    return RoutineState.Done;
                }

                if (selector == null)
                {
                    if (Client.CanAct)
                        Client.UseGeneralAction(21);
                    return Wait(now, 800);
                }

                GameClient.FireCallback(selector, true, 12, 0);
                _step = 1;
                _count++;
                Status = $"精选收藏品（{_count}）";
                return Wait(now, 600);
            default:
                if (Client[ConditionFlag.Occupied39])
                    return Wait(now, 200);
                _step = 0;
                return Wait(now, 300);
        }
    }
}

/// <summary>Extracts materia from every fully spiritbound equipped piece.</summary>
internal sealed unsafe class MateriaRoutine(GameClient client) : Routine(client, 120_000, "精制魔晶石")
{
    private int _step;

    protected override RoutineState Step(long now)
    {
        var window = Client.Addon("Materialize");
        switch (_step)
        {
            case 0:
                if (Client.FullySpiritboundPieces() == 0)
                {
                    if (window != null)
                    {
                        GameClient.FireCallback(window, true, -1);
                        return Wait(now, 500);
                    }

                    return RoutineState.Done;
                }

                if (window == null)
                {
                    if (Client.CanAct)
                        Client.UseGeneralAction(14);
                    return Wait(now, 800);
                }

                GameClient.FireCallback(window, true, 2, 0);
                _step = 1;
                return Wait(now, 500);
            case 1:
                var dialog = Client.Addon("MaterializeDialog");
                if (dialog != null)
                {
                    GameClient.FireCallback(dialog, true, 0);
                    _step = 2;
                    return Wait(now, 800);
                }

                _step = 2;
                return Wait(now, 200);
            default:
                if (Client[ConditionFlag.Occupied39])
                    return Wait(now, 200);
                _step = 0;
                return Wait(now, 400);
        }
    }
}

/// <summary>
/// Gets into the Diadem: Lifestream to the Firmament, walk to the Aurvael, talk through the
/// dialogue and accept the duty.
/// </summary>
internal sealed unsafe class DiademEnterRoutine(GameClient client, Vnavmesh nav, LifestreamBridge lifestream)
    : Routine(client, 240_000, "进入云冠群岛")
{
    private const uint AurvaelBaseId = 1031694;

    /// <summary>Where the Aurvael stands (Level sheet), for when the NPC is not loaded yet.</summary>
    private static readonly System.Numerics.Vector3 AurvaelSpot = new(-18.58f, -16f, 139.02f);

    private int  _travels;
    private long _travelAt;
    private long _lastMove;

    /// <summary>The windows belong to the talk with the Aurvael only after that talk was started here.</summary>
    private bool _talked;

    protected override RoutineState Step(long now)
    {
        if (Client.TerritoryId == GatheringCatalog.DiademTerritory)
            return Client.CanAct ? RoutineState.Done : Wait(now, 300);

        if (Client.TerritoryId != GatheringCatalog.FirmamentTerritory)
        {
            if (!lifestream.IsLoaded)
                return Fail("进入云冠群岛需要 Lifestream。");
            if (Client.CanAct && !Client.BetweenAreas && (_travels == 0 || now - _travelAt > 30_000 && !lifestream.IsBusy))
            {
                if (_travels >= 3)
                    return Fail("Lifestream 没能到天穹街（firmament）。");
                if (lifestream.Execute("firmament"))
                {
                    _travels++;
                    _travelAt = now;
                }

                Status = "前往天穹街";
            }

            return Wait(now, 1000);
        }

        if (_talked)
        {
            if (Client.Addon("ContentsFinderConfirm") is var confirm && confirm != null)
            {
                GameClient.FireCallback(confirm, true, 8);
                return Wait(now, 2000);
            }

            if (Client.Addon("SelectYesno") is var yesNo && yesNo != null)
            {
                GameClient.FireCallback(yesNo, true, 0);
                return Wait(now, 1000);
            }

            if (Client.Addon("SelectString") is var select && select != null)
            {
                GameClient.FireCallback(select, true, 0);
                return Wait(now, 800);
            }

            if (Client.DismissTalk())
                return Wait(now, 500);
        }

        if (Client[ConditionFlag.OccupiedInQuestEvent] || Client[ConditionFlag.BoundByDuty] || Client.BetweenAreas)
            return Wait(now, 500);

        var npc = Client.Objects.FirstOrDefault(o => o.BaseId == AurvaelBaseId && o.ObjectKind == ObjectKind.EventNpc);
        var spot = npc?.Position ?? AurvaelSpot;
        if (npc == null || System.Numerics.Vector3.Distance(Client.Position, spot) > 3.5f)
        {
            if (!nav.IsBusy && now - _lastMove > 2000)
            {
                var point = nav.NearestPoint(spot, 5, 5) ?? spot;
                nav.MoveTo(point, false);
                _lastMove = now;
            }

            Status = "走向云冠群岛入口 NPC";
            return Wait(now, 300);
        }

        nav.Stop();
        if (!Client.CanAct)
            return Wait(now, 300);
        Client.Interact(npc);
        _talked = true;
        Status = "申请进入云冠群岛";
        return Wait(now, 1500);
    }
}

/// <summary>Leaves the Diadem: the game's own leave call, then the duty menu and its confirmation when that does nothing.</summary>
internal sealed unsafe class DiademLeaveRoutine(GameClient client) : Routine(client, 90_000, "离开云冠群岛")
{
    private int _leaves;

    protected override RoutineState Step(long now)
    {
        if (Client.TerritoryId != GatheringCatalog.DiademTerritory)
            return Client.CanAct ? RoutineState.Done : Wait(now, 300);

        // An open node keeps the player busy: the game refuses to leave then.
        if (Client.Addon(GatheringWindows.GatheringAddon) is var node && node != null)
        {
            GatheringWindows.Close(node);
            return Wait(now, 1500);
        }

        if (_leaves < 3 && !Client.BetweenAreas && Client.CanAct)
        {
            _leaves++;
            if (Client.LeaveDuty())
                return Wait(now, 4000);
        }

        if (_leaves < 3)
            return Wait(now, 500);

        if (Client.Addon("SelectYesno") is var yesNo && yesNo != null)
        {
            GameClient.FireCallback(yesNo, true, 0);
            return Wait(now, 2000);
        }

        if (Client.Addon("ContentsFinderMenu") is var menu && menu != null)
        {
            GameClient.FireEmptyCallback(menu);
            return Wait(now, 800);
        }

        if (Client.BetweenAreas)
            return Wait(now, 500);
        if (Client.CanAct)
            Client.OpenDutyMenu();
        return Wait(now, 1000);
    }
}

/// <summary>
/// Hands the character to AutoRetainer multi-mode while ventures are due, then logs back in
/// through Lifestream and returns control. The engine reports Waiting meanwhile.
/// </summary>
internal sealed class RetainerBreakRoutine(GameClient client, AutoRetainerBridge retainers, LifestreamBridge lifestream, int leadSeconds)
    : Routine(client, 40 * 60_000, "处理雇员")
{
    private readonly string _name  = client.CharacterName;
    private readonly string _world = client.HomeWorldName;
    private int  _step;
    private long _idleSince;

    protected override RoutineState Step(long now)
    {
        switch (_step)
        {
            case 0:
                if (string.IsNullOrEmpty(_name) || string.IsNullOrEmpty(_world))
                    return Fail("无法读取当前角色，跳过雇员处理。");
                if (!retainers.EnableMultiMode())
                    return Fail("AutoRetainer 多角色模式无法开启。");
                _step  = 1;
                Status = "AutoRetainer 正在处理雇员";
                return Wait(now, 5000);
            case 1:
                var due = retainers.SecondsUntilNextVenture(DateTimeOffset.UtcNow);
                var idle = !retainers.IsBusy && (due == null || due > leadSeconds);
                if (!idle)
                {
                    _idleSince = 0;
                    return Wait(now, 2000);
                }

                if (_idleSince == 0)
                    _idleSince = now;
                if (now - _idleSince < 10_000)
                    return Wait(now, 1000);

                retainers.Disable();
                _step = 2;
                return Wait(now, 2000);
            case 2:
                if (Client.LoggedIn && Client.CharacterName == _name && Client.HomeWorldName == _world)
                    return Client.CanAct ? RoutineState.Done : Wait(now, 500);
                if (lifestream.IsBusy || !Client.LoggedIn)
                    return Wait(now, 1000);
                if (lifestream.ChangeCharacter(_name, _world) != 0)
                    return Fail($"无法登录回 {_name}@{_world}。");
                Status = $"登录回 {_name}@{_world}";
                return Wait(now, 5000);
            default:
                return RoutineState.Done;
        }
    }
}
