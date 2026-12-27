namespace Ruri.Core.Models;

/// <summary>Location selected for the first craft in an order execution.</summary>
public enum CraftingLocation
{
    /// <summary>Begin crafting at the player's current location.</summary>
    Current,

    /// <summary>Travel to the configured private estate through Lifestream before crafting.</summary>
    PrivateEstate,
}
