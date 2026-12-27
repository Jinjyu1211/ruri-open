using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Modes;

namespace Ruri.Modes;

public sealed class UnavailableOperationModeRunner : IOperationModeRunner
{
    private readonly string _reason;

    public UnavailableOperationModeRunner(OperationMode mode, string reason)
    {
        Mode = mode;
        _reason = string.IsNullOrWhiteSpace(reason)
            ? throw new ArgumentException("An unavailable mode requires a concrete reason.", nameof(reason))
            : reason;
    }

    public OperationMode Mode { get; }

    public Task<OperationModeResult> RunAsync(
        OperationModeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(OperationModeResult.Failed(_reason));
    }
}
