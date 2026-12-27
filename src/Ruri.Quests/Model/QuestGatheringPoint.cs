using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Quests.Model;

/// <summary>Way to a gathering point group and the positions of its nodes.</summary>
public sealed record QuestGatheringPoint
{
    public required uint Id { get; init; }

    /// <summary>English place and class suffix ("_MIN"/"_BTN") from the export (not for display).</summary>
    public required string NameEn { get; init; }

    public required string Group { get; init; }

    /// <summary>Steps that lead to the area, as in the data.</summary>
    public required IReadOnlyList<QuestStep> Steps { get; init; }

    /// <summary>
    /// <see cref="Steps"/> with the defaults of the first one filled in: the position of the
    /// first node, and flying.
    /// </summary>
    public IReadOnlyList<QuestStep> TravelSteps => Steps.Count == 0
        ? Steps
        :
        [
            Steps[0] with
            {
                Position = Steps[0].Position ?? Groups.FirstOrDefault()?.Nodes.FirstOrDefault()?.Locations.FirstOrDefault()?.Position,
                Fly = Steps[0].Fly ?? true,
            },
            .. Steps.Skip(1),
        ];

    /// <summary>Null means yes.</summary>
    public bool? FlyBetweenNodes { get; init; }

    /// <summary>Quest items listed for this point.</summary>
    public IReadOnlyList<uint> ExtraQuestItems { get; init; } = [];

    public required IReadOnlyList<QuestGatheringGroup> Groups { get; init; }
}

public sealed record QuestGatheringGroup(IReadOnlyList<QuestGatheringNode> Nodes);

/// <param name="Target">Data id of the node object.</param>
/// <param name="Fly">Overrides <see cref="QuestGatheringPoint.FlyBetweenNodes"/>.</param>
public sealed record QuestGatheringNode(uint Target, bool? Fly, IReadOnlyList<QuestGatheringLocation> Locations);

/// <summary>
/// Possible position of a node; angles (degrees) and distances limit where to stand. Angles
/// count only together; distances default to 1 and 3.
/// </summary>
public sealed record QuestGatheringLocation(
    Vector3 Position,
    int? MinimumAngle,
    int? MaximumAngle,
    float? MinimumDistance,
    float? MaximumDistance);
