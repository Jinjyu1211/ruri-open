namespace Ruri.Core.Models;

/// <summary>Framework-independent world position used by return preflight checks.</summary>
public readonly record struct ReturnLocationPoint(float X, float Y, float Z)
{
    public bool IsFinite
        => float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z);

    public float DistanceSquaredTo(ReturnLocationPoint other)
    {
        var dx = X - other.X;
        var dy = Y - other.Y;
        var dz = Z - other.Z;
        return (dx * dx) + (dy * dy) + (dz * dz);
    }
}

/// <summary>Stable identity fields for an FFXIV housing plot.</summary>
public readonly record struct ReturnHouseLocation(
    ushort TerritoryId,
    ushort WorldId,
    byte Ward,
    byte Plot,
    ulong Id)
{
    public bool SamePlot(ReturnHouseLocation other)
        => TerritoryId == other.TerritoryId
           && WorldId == other.WorldId
           && Ward == other.Ward
           && Plot == other.Plot;
}

/// <summary>
/// Framework-thread snapshot used to decide whether a Lifestream return request is redundant.
/// Unknown data is deliberately represented explicitly so callers can fail open and dispatch one
/// validated request instead of silently skipping a required return.
/// </summary>
public readonly record struct LifestreamReturnLocationSnapshot(
    bool IsKnown,
    uint CurrentTerritoryId,
    ushort CurrentWorldId,
    bool HasCurrentResidentialPlot,
    byte CurrentWard,
    byte CurrentPlot,
    bool IsInsideHouse,
    bool IsInsideInn,
    ReturnHouseLocation? CurrentHouse,
    ReturnHouseLocation? PrivateEstate)
{
    public ReturnLocationPoint? CurrentPosition { get; init; }

    /// <summary>
    /// The raw ward reader collapses to 0 while standing on a district road (plot == -1)
    /// even though the player IS in the estate's ward — that false negative made native
    /// returns fire spurious ward switches. Prefer the raw ward; fall back to the current
    /// house id's ward when it belongs to the same estate district. Ward 0 doubles as
    /// "unknown" (existing policy convention).
    /// </summary>
    public byte WardFor(ReturnHouseLocation estate)
        => HasCurrentResidentialPlot
            ? CurrentWard
            : CurrentHouse is { } house
              && house.TerritoryId == estate.TerritoryId
              && house.WorldId == estate.WorldId
                ? house.Ward
                : (byte)0;


    public static LifestreamReturnLocationSnapshot Unknown => new(
        IsKnown: false,
        CurrentTerritoryId: 0,
        CurrentWorldId: 0,
        HasCurrentResidentialPlot: false,
        CurrentWard: 0,
        CurrentPlot: 0,
        IsInsideHouse: false,
        IsInsideInn: false,
        CurrentHouse: null,
        PrivateEstate: null);

    public static LifestreamReturnLocationSnapshot Known(
        ReturnHouseLocation? current,
        ReturnHouseLocation? owned,
        bool isInsideHouse,
        bool isInsideInn)
    {
        var currentValue = current.GetValueOrDefault();
        return new(
            IsKnown: true,
            CurrentTerritoryId: currentValue.TerritoryId,
            CurrentWorldId: currentValue.WorldId,
            HasCurrentResidentialPlot: current.HasValue,
            CurrentWard: currentValue.Ward,
            CurrentPlot: currentValue.Plot,
            IsInsideHouse: isInsideHouse,
            IsInsideInn: isInsideInn,
            CurrentHouse: current,
            PrivateEstate: owned);
    }

    /// <summary>
    /// True only when the current world/plot matches the registered personal estate, or when
    /// the native current indoor house id exactly matches it. Being somewhere in a residential
    /// district is intentionally insufficient.
    /// </summary>
    public bool IsAtPrivateEstate
    {
        get
        {
            if (!IsKnown || !PrivateEstate.HasValue)
                return false;

            var target = PrivateEstate.Value;
            if (CurrentHouse is { } currentHouse
                && currentHouse.Id != 0
                && target.Id != 0
                && currentHouse.Id == target.Id)
                return true;

            if (CurrentHouse is { } currentPlot
                && currentPlot.SamePlot(target))
                return true;

            return HasCurrentResidentialPlot
                && CurrentWorldId == target.WorldId
                && CurrentTerritoryId == target.TerritoryId
                && CurrentWard == target.Ward
                && CurrentPlot == target.Plot;
        }
    }
}

public readonly record struct LifestreamReturnDecision(bool ShouldDispatch, string Detail)
{
    public static LifestreamReturnDecision Dispatch(string detail)
        => new(true, detail);

    public static LifestreamReturnDecision Skip(string detail)
        => new(false, detail);
}

/// <summary>
/// Resolves the personal-estate identity used for return preflight. The teleport-list entry is
/// authoritative because it is the same destination data consumed by Lifestream's home shortcut;
/// HousingManager remains a fallback for clients where that list is temporarily unavailable.
/// </summary>
public static class LifestreamPrivateEstateResolver
{
    public static ReturnHouseLocation? Resolve(
        ReturnHouseLocation? teleportListEstate,
        ReturnHouseLocation? housingManagerEstate)
        => IsUsable(teleportListEstate)
            ? teleportListEstate
            : IsUsable(housingManagerEstate)
                ? housingManagerEstate
                : null;

    private static bool IsUsable(ReturnHouseLocation? location)
        => location is { Id: not 0 };
}

public static class LifestreamReturnPolicy
{
    private const float PrivateEstateEntranceRadius = 10f;

    public static LifestreamReturnDecision Evaluate(
        GatherCompletionDestination destination,
        LifestreamReturnLocationSnapshot location,
        ReturnLocationPoint? privateEstateEntrance = null)
    {
        if (destination == GatherCompletionDestination.None)
            return LifestreamReturnDecision.Skip("采集完成后返回已关闭。");

        if (!location.IsKnown)
            return LifestreamReturnDecision.Dispatch("当前位置未知，执行一次保守的返回请求。");

        return destination switch
        {
            GatherCompletionDestination.PrivateEstate when location.IsAtPrivateEstate
                => LifestreamReturnDecision.Skip("已在私人住宅，跳过重复传送。"),
            GatherCompletionDestination.PrivateEstate
                when IsNearPrivateEstateEntrance(location, privateEstateEntrance)
                => LifestreamReturnDecision.Skip("已在私人住宅入口附近，跳过重复传送。"),
            GatherCompletionDestination.Inn when location.IsInsideInn
                => LifestreamReturnDecision.Skip("已在旅馆内部，跳过重复传送。"),
            _ => LifestreamReturnDecision.Dispatch("当前位置与目标返回位置不一致，执行返回请求。"),
        };
    }

    private static bool IsNearPrivateEstateEntrance(
        LifestreamReturnLocationSnapshot location,
        ReturnLocationPoint? entrance)
    {
        if (location.PrivateEstate is not { } target
            || location.CurrentPosition is not { } current
            || entrance is not { } targetEntrance
            || !current.IsFinite
            || !targetEntrance.IsFinite)
            return false;

        var currentWard = location.HasCurrentResidentialPlot
            ? location.CurrentWard
            : location.CurrentHouse is { } currentHouse
              && currentHouse.TerritoryId == target.TerritoryId
              && currentHouse.WorldId == target.WorldId
                ? currentHouse.Ward
                : (byte)0;

        return location.CurrentTerritoryId == target.TerritoryId
               && location.CurrentWorldId == target.WorldId
               && currentWard != 0
               && currentWard == target.Ward
               && current.DistanceSquaredTo(targetEntrance)
               <= PrivateEstateEntranceRadius * PrivateEstateEntranceRadius;
    }
}
