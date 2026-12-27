using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace Ruri.Adapters.Dalamud;

/// <summary>Line tests against the loaded terrain. Framework thread only.</summary>
public static class FlightRay
{
    private const float StepHeight = 0.7f;

    /// <summary>Clear at the knees and the head, with floor under every yalm of the way.</summary>
    public static bool IsWalkable(Vector3 from, Vector3 to)
    {
        if (!IsOpen(from + new Vector3(0, StepHeight, 0), to + new Vector3(0, StepHeight, 0))
            || !IsOpen(from + new Vector3(0, 1.6f, 0), to + new Vector3(0, 1.6f, 0)))
            return false;
        var steps = (int)MathF.Ceiling(Vector3.Distance(from, to));
        var height = from.Y;
        for (var i = 1; i <= steps; i++)
        {
            var at = Vector3.Lerp(from, to, (float)i / steps) with { Y = height + StepHeight };
            if (!BGCollisionModule.RaycastMaterialFilter(at, -Vector3.UnitY, out var floor, StepHeight * 2.5f))
                return false;
            height = floor.Point.Y;
        }

        return MathF.Abs(height - to.Y) < 1.5f;
    }

    private const float BodyRadius = 0.4f;

    /// <summary>Where a short step ends: room for the body, and floor no more than a stair away. Null otherwise.</summary>
    public static Vector3? StepEnd(Vector3 from, Vector3 to)
    {
        var flat = new Vector3(to.X - from.X, 0, to.Z - from.Z);
        if (flat.Length() < 0.1f)
            return null;
        if (!BGCollisionModule.RaycastMaterialFilter(to with { Y = from.Y + 1.2f }, -Vector3.UnitY, out var floor, 2.4f))
            return null;
        var end = floor.Point;
        if (MathF.Abs(end.Y - from.Y) > 1f)
            return null;
        var side = Vector3.Normalize(new Vector3(-flat.Z, 0, flat.X)) * BodyRadius;
        var knee = new Vector3(0, StepHeight, 0);
        var head = new Vector3(0, 1.5f, 0);
        return IsOpen(from + knee, end + knee) && IsOpen(from + knee + side, end + knee + side) && IsOpen(from + knee - side, end + knee - side)
            && IsOpen(from + head, end + head)
            ? end
            : null;
    }

    /// <summary>Nothing at chest height across the first yalms of a way.</summary>
    public static bool IsFree(IReadOnlyList<Vector3> way, float length)
    {
        var chest = new Vector3(0, 1.3f, 0);
        for (var i = 1; i < way.Count && length > 0; i++)
        {
            if (!IsOpen(way[i - 1] + chest, way[i] + chest))
                return false;
            length -= Vector3.Distance(way[i - 1], way[i]);
        }

        return true;
    }

    private static unsafe string Kind(RaycastHit hit)
        => hit.Object is null ? "-" : $"{hit.Object->GetColliderType()} {hit.Object->LayoutObjectId:x} vis {hit.Object->VisibilityFlags:x}";

    /// <summary>Clear, closed doors aside: they open when one walks up to them.</summary>
    private static bool IsOpen(Vector3 from, Vector3 to)
    {
        for (var doors = 0; doors <= 4; doors++)
        {
            var way = to - from;
            var distance = way.Length();
            if (distance < 0.1f || !BGCollisionModule.RaycastMaterialFilter(from, way / distance, out var hit, distance))
                return true;
            if (!IsDoor(hit))
                return false;
            from = hit.Point + way / distance * DoorDepth;
            if (Vector3.Dot(to - from, way) <= 0)
                return true;
        }

        return false;
    }

    private const float DoorDepth = 0.8f;

    /// <summary>A box of a shared group without a floor sound (door of 金库灵柩亭: material 7400).</summary>
    private static unsafe bool IsDoor(RaycastHit hit)
        => hit.Object is not null && hit.Object->GetColliderType() == ColliderType.Box
            && hit.Object->LayoutObjectId >> 32 != 0 && (hit.Material & 0xFF) == 0;

    /// <summary>For the debug verb.</summary>
    public static string Describe(Vector3 from, Vector3 to)
    {
        var text = $"{from:0.0} -> {to:0.0}: walk {IsWalkable(from, to)}";
        foreach (var height in (float[])[0.3f, 0.7f, 1.3f, 1.6f, 3f])
        {
            var a = from + new Vector3(0, height, 0);
            var b = to + new Vector3(0, height, 0);
            var way = b - a;
            text += BGCollisionModule.RaycastMaterialFilter(a, Vector3.Normalize(way), out var hit, way.Length()) ? $"; {height:0.0} hit {hit.Point:0.0} mat {hit.Material:x} {Kind(hit)}" : $"; {height:0.0} clear";
        }

        text += BGCollisionModule.RaycastMaterialFilter(from + new Vector3(0, 1.5f, 0), Vector3.UnitY, out var roof, 60f) ? $"; roof {roof.Point.Y:0.0}" : "; sky";
        return text;
    }

    public static bool IsClear(Vector3 from, Vector3 to)
    {
        var way = to - from;
        var distance = way.Length();
        return distance < 0.1f || !BGCollisionModule.RaycastMaterialFilter(from, way / distance, out _, distance);
    }
}
