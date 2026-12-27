using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Modes;

namespace Ruri.Modes;

public sealed class OrdersModeRunner(
    Func<string, CancellationToken, Task<OperationModeResult>> executeAsync) : IOperationModeRunner
{
    private readonly Func<string, CancellationToken, Task<OperationModeResult>> _executeAsync
        = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));

    public OperationMode Mode => OperationMode.Orders;

    public Task<OperationModeResult> RunAsync(
        OperationModeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var immutableSnapshot = request.OrderJson ?? string.Empty;
        return _executeAsync(immutableSnapshot, cancellationToken);
    }
}
