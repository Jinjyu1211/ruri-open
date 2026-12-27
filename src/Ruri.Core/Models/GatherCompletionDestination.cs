namespace Ruri.Core.Models;

/// <summary>Optional Lifestream destination used after a gather request is inventory-confirmed.</summary>
public enum GatherCompletionDestination
{
    None = 0,
    Auto = 1,
    PrivateEstate = 2,
    FreeCompanyEstate = 3,
    Apartment = 4,
    Inn = 5,
}
