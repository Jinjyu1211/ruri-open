using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Modes;

namespace Ruri.Modes;

public sealed class DeveloperModeRunner(
    Func<CancellationToken, Task<string>> probeAsync) : IOperationModeRunner
{
    private readonly Func<CancellationToken, Task<string>> _probeAsync
        = probeAsync ?? throw new ArgumentNullException(nameof(probeAsync));

    public OperationMode Mode => OperationMode.Developer;

    public async Task<OperationModeResult> RunAsync(
        OperationModeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var detail = await _probeAsync(cancellationToken).ConfigureAwait(false);
        return OperationModeResult.Completed(detail);
    }
}
