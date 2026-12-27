using System.Collections.Generic;
using System.Numerics;

namespace Ruri.Gathering.Data;

public enum GatherJob : byte
{
    Miner    = 16,
    Botanist = 17,
}

public enum NodeKind : byte
{
    Regular,
    Ephemeral,
    Unspoiled,
    Legendary,

    /// <summary>Diadem umbral node, only up under its umbral weather.</summary>
    Clouded,
}

public sealed class AetheryteInfo
{
    public required uint   Id          { get; init; }
    public required string Name        { get; init; }
    public required uint   TerritoryId { get; init; }

    /// <summary>Map coordinates ×100 (the in-game map numbers), 0 when unknown.</summary>
    public required Vector2 MapPosition { get; init; }

    /// <summary>World X/Z of the aetheryte, null when its map marker is unknown.</summary>
    public Vector2? WorldPosition { get; init; }
}

public sealed class TerritoryInfo
{
    public required uint   Id                { get; init; }
    public required string Name              { get; init; }
    public required uint   MapId             { get; init; }
    public required float  SizeFactor        { get; init; }
    public required short  MapOffsetX        { get; init; }
    public required short  MapOffsetY        { get; init; }
    public required uint   AetherCurrentSet  { get; init; }
    public required uint   WeatherRateId     { get; init; }
    public List<AetheryteInfo> Aetherytes    { get; } = [];

    /// <summary>
    /// Exported gathering coordinates to the same map-space scale used for aetheryte markers
    /// (used only to compare distances within one territory).
    /// </summary>
    public Vector2 WorldToMap(Vector2 world)
        => new(2f * world.X + 2048f / SizeFactor + 100f, 2f * world.Y + 2048f / SizeFactor + 100f);
}

public sealed class NodeInfo
{
    public required uint          BaseId    { get; init; }
    public required GatherJob     Job       { get; init; }
    public required int           Level     { get; init; }
    public required NodeKind      Kind      { get; init; }
    public required HourMask      Uptime    { get; init; }
    public required TerritoryInfo Territory { get; init; }
    public required string        PlaceName { get; init; }

    /// <summary>GatheringPoint row ids; game objects of this node report one of them as BaseId.</summary>
    public required uint[] PointIds { get; init; }

    /// <summary>Approximate world X/Z centre from the client's exported coordinates (Y unknown).</summary>
    public required Vector2? Center { get; init; }

    public required float Radius { get; init; }

    /// <summary>Diadem umbral weather id for clouded nodes, otherwise 0.</summary>
    public uint UmbralWeather { get; init; }

    public List<GatherItemInfo> Items { get; } = [];

    public AetheryteInfo? ClosestAetheryte { get; internal set; }

    public bool IsTimed
        => Kind is NodeKind.Ephemeral or NodeKind.Unspoiled or NodeKind.Legendary;

    /// <summary>The Diadem (territory 939) needs its own entry flow.</summary>
    public bool InDiadem
        => Territory.Id == 939;
}

public sealed class GatherItemInfo
{
    public required uint   ItemId          { get; init; }
    public required uint   GatheringItemId { get; init; }
    public required string Name            { get; init; }
    public required int    Level           { get; init; }
    public required bool   Hidden          { get; init; }
    public required bool   Collectable     { get; init; }
    public required bool   Crystal         { get; init; }
    public required bool   TreasureMap     { get; init; }

    public List<NodeInfo> Nodes { get; } = [];
}
