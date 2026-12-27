using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Adapters.Dalamud;

/// <summary>Closes the gathering window after a gather run.</summary>
public interface IGatheringUiCloser
{
    Task<(bool Success, string Detail)> CloseAsync(CancellationToken cancellationToken);
}
