using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Contract for the new dynamic solvers. Implementations must be stateless (no mutable
/// globals), deterministic for identical inputs, and safe to run concurrently. The sync
/// entry is only for short computations; UI callers use the async entry through the router.
/// </summary>
public interface IDynamicCraftSolver
{
    string Name { get; }

    bool CanSolve(CraftContext context);

    SolverResult Solve(CraftContext context, StepState state, SolverOptions options);

    /// <summary>Cancellable sync solve; implementations must check the token regularly.</summary>
    SolverResult Solve(CraftContext context, StepState state, SolverOptions options, CancellationToken cancellationToken);

    Task<SolverResult> SolveAsync(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken);
}
