using Ruri.Core.Models;

namespace Ruri.Core.Interfaces;

/// <summary>Classifies non-craftable material sources from current-client data.</summary>
public interface IMaterialSourceClassifier
{
    MaterialSourceType Classify(uint itemId);

    /// <summary>
    /// Distinguishes Miner/Botanist items from fish when an imported order explicitly names
    /// a gathering profession. Automatic planning only requires <see cref="Classify"/>.
    /// </summary>
    GatheringSourceKind ClassifyGathering(uint itemId)
        => Classify(itemId) == MaterialSourceType.Gather
            ? GatheringSourceKind.Unknown
            : GatheringSourceKind.None;

    /// <summary>
    /// Returns whether the item is an always-collectable gathering result. The default is
    /// deliberately false so adapters that do not have client item metadata fail closed.
    /// </summary>
    bool IsCollectableGathering(uint itemId) => false;
}

public enum GatheringSourceKind
{
    None,
    Unknown,
    Land,
    Fisher,
}
