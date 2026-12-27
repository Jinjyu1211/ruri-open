using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Ruri.Fishing;

/// <summary>
/// Spearfishing window and node access. Framework thread only. Lanes are read without
/// allocating; node searches walk the object table and only run between gig sessions.
/// </summary>
internal sealed unsafe class SpearfishingGame
{
    private const string AddonName = "SpearFishing";

    // Node ids of the fish shadows, one per lane in the order of the addon's fish array, and of
    // the container they swim in. Same ids as AutoHook (70b0808a, BSD-3-Clause) and
    // GatherBuddyReborn (9e2bdcd9, Apache-2.0); see THIRD_PARTY_NOTICES.md.
    private static readonly uint[] LaneNodeId = [61, 60, 59];
    private const uint LaneContainerNodeId = 43;

    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objects;

    public SpearfishingGame(IGameGui gameGui, IObjectTable objects)
    {
        _gameGui = gameGui;
        _objects = objects;
    }

    public bool IsWindowOpen => GetAddon() != null;

    /// <summary>
    /// Fills up to three lanes; returns false when the window is closed. The shadows' positions are
    /// relative to their container, whose middle is the spear's line.
    /// </summary>
    public bool TryReadLanes(Span<SpearfishLane> lanes, out float laneWidth, out int wariness, out int warinessMax)
    {
        laneWidth = 0;
        wariness = 0;
        warinessMax = 0;
        var addon = GetAddon();
        if (addon == null)
            return false;

        var scale = addon->Scale;
        var container = addon->GetNodeById(LaneContainerNodeId);
        laneWidth = container != null && container->Width > 0
            ? container->Width * container->ScaleX * scale
            : (addon->WindowNode != null ? addon->WindowNode->AtkResNode.Width : addon->RootNode->Width) * scale;
        if (addon->GaugeBar != null)
        {
            wariness = addon->GaugeBar->Values[0].ValueInt;
            warinessMax = addon->GaugeBar->MaxValue;
        }

        var fish = addon->Fish;
        for (var i = 0; i < lanes.Length && i < fish.Length && i < LaneNodeId.Length; i++)
        {
            ref var lane = ref lanes[i];
            lane = default;
            var node = addon->GetNodeById(LaneNodeId[i]);
            if (node == null)
                continue;

            var info = fish[i];
            lane.Available = info.Available;
            lane.InverseDirection = info.InverseDirection;
            lane.Size = (byte)info.Size;
            lane.Speed = (ushort)info.Speed;
            lane.X = node->X * scale;
            lane.Width = node->Width * node->ScaleX * scale;
        }

        return true;
    }

    /// <summary>Geometry of the window for the log (once per window).</summary>
    public string DescribeWindow()
    {
        var addon = GetAddon();
        if (addon == null)
            return "window closed";
        var container = addon->GetNodeById(LaneContainerNodeId);
        var window = addon->WindowNode == null ? 0 : addon->WindowNode->AtkResNode.Width;
        return $"scale {addon->Scale:0.00}, window width {window}, lanes "
            + (container == null ? "node 43 missing" : $"x={container->X:0} width={container->Width} scaleX={container->ScaleX:0.00}")
            + $", fish nodes {(addon->GetNodeById(61) == null ? "-" : "61")} {(addon->GetNodeById(60) == null ? "-" : "60")} {(addon->GetNodeById(59) == null ? "-" : "59")}"
            + $", gauge {(addon->GaugeBar == null ? "missing" : $"{addon->GaugeBar->Values[0].ValueInt}/{addon->GaugeBar->MaxValue}")}";
    }

    public bool Gig()
    {
        var manager = ActionManager.Instance();
        return manager != null
            && manager->GetActionStatus(ActionType.Action, FishingActions.Gig) == 0
            && manager->UseAction(ActionType.Action, FishingActions.Gig);
    }

    /// <summary>Every loaded gathering point (spearfishing shadow points are gathering points).</summary>
    public List<SpearNode> ReadNodes()
    {
        var nodes = new List<SpearNode>();
        foreach (var obj in _objects)
        {
            if (obj.ObjectKind == ObjectKind.GatheringPoint)
                nodes.Add(new SpearNode(obj.GameObjectId, obj.BaseId, obj.Position, obj.IsTargetable));
        }

        return nodes;
    }

    /// <summary>Selects and interacts with the point. Returns null when sent, else why not (Chinese).</summary>
    public string? Interact(ulong objectId, float maxDistance, SpearInteraction how)
    {
        var player = _objects.LocalPlayer;
        if (player == null)
            return "读不到角色位置";

        foreach (var obj in _objects)
        {
            if (obj.GameObjectId != objectId)
                continue;
            if (!obj.IsTargetable)
                return "鱼影点已经消失";
            var distance = Vector3.Distance(player.Position, obj.Position);
            if (distance > maxDistance)
                return $"离鱼影点还有 {distance:0.0} 米（高度差 {System.Math.Abs(obj.Position.Y - player.Position.Y):0.0} 米）";
            var targets = TargetSystem.Instance();
            if (targets == null)
                return "游戏目标系统不可用";
            var point = (GameObject*)obj.Address;
            targets->SetHardTarget(point);
            if (how == SpearInteraction.TargetAndOpen)
                targets->OpenObjectInteraction(point);
            else
                targets->InteractWithObject(point, false);
            return null;
        }

        return "鱼影点不在加载范围内";
    }

    /// <summary>Names of the visible addons.</summary>
    public List<string> VisibleAddons()
    {
        var names = new List<string>();
        var manager = RaptureAtkUnitManager.Instance();
        if (manager == null)
            return names;
        ref var list = ref manager->AllLoadedUnitsList;
        for (var i = 0; i < list.Count && i < list.Entries.Length; i++)
        {
            var unit = list.Entries[i].Value;
            if (unit != null && unit->IsVisible)
                names.Add(unit->NameString);
        }

        return names;
    }

    public string WindowState
    {
        get
        {
            var addon = (AddonSpearFishing*)_gameGui.GetAddonByName(AddonName, 1).Address;
            return addon == null
                ? "absent"
                : $"{(addon->IsVisible ? "visible" : "hidden")}{(addon->WindowNode == null ? " (no window node)" : string.Empty)}";
        }
    }

    /// <summary>The selected object, 0 when none.</summary>
    public static ulong TargetId
    {
        get
        {
            var targets = TargetSystem.Instance();
            var target = targets == null ? null : targets->GetHardTarget();
            return target == null ? 0 : target->GetGameObjectId();
        }
    }

    private AddonSpearFishing* GetAddon()
    {
        var addon = (AddonSpearFishing*)_gameGui.GetAddonByName(AddonName, 1).Address;
        return addon != null && addon->IsVisible && (addon->WindowNode != null || addon->RootNode != null) ? addon : null;
    }
}
