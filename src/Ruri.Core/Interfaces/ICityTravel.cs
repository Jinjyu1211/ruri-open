using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Travel;

namespace Ruri.Core.Interfaces;

/// <summary>Ways through cities with the city aethernet. Failures mean "go on as if there was none".</summary>
public interface ICityTravel
{
    /// <summary>The fastest way into a city's territory; null when it is none, or no known way leads there.</summary>
    /// <param name="destination">Null = anywhere in the territory.</param>
    Task<CityRoute?> PlanAsync(uint territory, Vector3? destination, CancellationToken cancellationToken);

    /// <summary>The aethernet part of a route, from the territory it starts in. True in the place it leads to.</summary>
    Task<bool> RideAsync(CityRoute route, Vector3? destination, CancellationToken cancellationToken);

    /// <summary>Takes the aethernet inside the present territory when that saves real time; true when it did.</summary>
    Task<bool> ShortenAsync(Vector3 destination, CancellationToken cancellationToken);
}
