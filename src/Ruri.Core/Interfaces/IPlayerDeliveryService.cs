using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;

namespace Ruri.Core.Interfaces;

public interface IPlayerDeliveryService : IDisposable
{
    IReadOnlyList<NearbyPlayer> GetNearbyPlayers(float maxDistance = 30f);

    DeliveryStatusSnapshot GetStatus();

    Task<DeliveryResult> DeliverAsync(
        PresetDocument preset,
        NearbyPlayer target,
        CancellationToken cancellationToken = default);

    void Cancel();
}
