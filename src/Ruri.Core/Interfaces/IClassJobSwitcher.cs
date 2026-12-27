using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Changes the player's class/job and returns only after the client reports the target job.
/// Implementations must fail closed when the change cannot be verified.
/// </summary>
public interface IClassJobSwitcher
{
    Task<bool> EnsureClassJobAsync(
        uint classJobId,
        CancellationToken cancellationToken = default);
}
