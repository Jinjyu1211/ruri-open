namespace Ruri.Core.Interfaces;

/// <summary>
/// Reads an item count directly from the live game inventory when a snapshot can be stale or incomplete.
/// </summary>
public interface ILiveInventoryItemCounter
{
    bool TryGetLiveItemCount(uint itemId, out (int Total, int Hq) count);
}
