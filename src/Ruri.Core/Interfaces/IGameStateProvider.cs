using Ruri.Core.Models;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Provides read-only game state snapshots.
/// Implemented by the adapter layer using Dalamud services.
/// </summary>
public interface IGameStateProvider
{
    GameState GetState();
}
