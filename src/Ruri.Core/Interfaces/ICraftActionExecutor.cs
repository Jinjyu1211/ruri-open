using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Executes crafting actions in the game world.
/// Implemented by a version-validated adapter that owns all required framework-thread dispatch.
/// Core layer defines this interface to remain Dalamud-free.
/// </summary>
public interface ICraftActionExecutor : IClassJobSwitcher
{
    /// <summary>
    /// Whether every live prerequisite is validated: complete action-confirming observations,
    /// recipe/material start flow, per-job mapping, atomic status checks, and one-shot sending.
    /// Callers must fail closed when this is false.
    /// </summary>
    bool IsLiveExecutionAvailable { get; }

    StepState LimitMissionActions(StepState step) => step;

    /// <summary>Concrete initialization or configuration error for order preflight.</summary>
    string? LiveExecutionUnavailableReason => IsLiveExecutionAvailable
        ? null
        : "本地制作接口不可用，请检查技能映射和“启用本地制作”设置。";

    /// <summary>
    /// Runtime enable/disable of live action sending. Takes effect immediately for
    /// <see cref="IsLiveExecutionAvailable"/> and for all subsequent sends; it is a policy
    /// switch, not a permission to bypass the per-request atomic validation.
    /// </summary>
    void SetLiveExecutionEnabled(bool enabled);

    /// <summary>Fingerprint of the exact action mapping that an atomic request must bind.</summary>
    string? ActionMappingFingerprint { get; }

    /// <summary>
    /// Open the crafting UI for a given recipe.
    /// <paramref name="preferHqMaterials"/> preselects HQ (true) or NQ (false) materials in the
    /// recipe note before synthesis, so the game does not block on the material-selection
    /// dialog when both qualities are available.
    /// Returns true if the crafting session was successfully started.
    /// </summary>
    Task<bool> OpenCraftSessionAsync(
        uint recipeId,
        bool preferHqMaterials = false,
        CancellationToken ct = default);

    /// <summary>
    /// Starts another synthesis of the same recipe while the native recipe note is already
    /// in the between-craft state. Implementations must not reopen or close the recipe note;
    /// they should reuse its current selection and send only the normal synthesis callback.
    /// The default keeps compatibility with external adapters by falling back to a full open.
    /// </summary>
    Task<bool> ContinueCraftSessionAsync(
        uint recipeId,
        bool preferHqMaterials = false,
        CancellationToken ct = default)
        => OpenCraftSessionAsync(recipeId, preferHqMaterials, ct);

    /// <summary>
    /// Ensures the player is on the given class/job, equipping the first valid gearset for that
    /// job when the observed class job differs. Crafting callers use jobs 8..15; integrations
    /// such as fishing may use another gathering job. Returns true only when
    /// the observed class job matches the target after the attempt. Fails closed (false) when
    /// a craft is active, no valid gearset exists, the equip is rejected, or the switch does
    /// not complete in time; callers must not proceed on an unverified switch.
    /// </summary>
    new Task<bool> EnsureClassJobAsync(
        uint classJobId,
        CancellationToken ct = default);

    /// <summary>
    /// Atomically revalidate and attempt one action against the expected observed context.
    /// Rejected actions were not sent. Sent and indeterminate attempts must never be retried.
    /// </summary>
    Task<CraftActionAttempt> ExecuteActionAsync(
        CraftActionRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// Close the current crafting session.
    /// </summary>
    Task CloseCraftSessionAsync(CancellationToken ct = default);

    /// <summary>
    /// Whether a crafting session is currently active.
    /// </summary>
    bool IsCraftSessionActive { get; }

    /// <summary>
    /// Wait for the current crafting action animation to complete.
    /// Call between actions to avoid animation lock errors.
    /// </summary>
    Task WaitForActionCompletionAsync(CancellationToken ct = default);

    /// <summary>Read the current real crafting state without advancing a local simulator.</summary>
    CraftSnapshot GetCurrentState();

    /// <summary>
    /// Wait until the real crafting state revision advances. A timeout must return an
    /// unavailable snapshot or throw <see cref="TimeoutException"/>; it must not fabricate a
    /// changed step.
    /// </summary>
    Task<CraftSnapshot> WaitForStateChangeAsync(
        long previousRevision,
        TimeSpan timeout,
        CancellationToken ct = default);
}

public readonly record struct CraftActionRequest(
    CraftAction Action,
    uint RecipeId,
    uint ClassJobId,
    long ExpectedSessionId,
    long ExpectedRevision,
    int ExpectedStepIndex,
    CraftCondition ExpectedCondition,
    int ExpectedRemainingCP,
    CraftAction ExpectedPreviousAction,
    int PlayerClassJobLevel,
    string ExpectedActionStateFingerprint,
    string ExpectedMappingFingerprint);

public enum CraftActionDisposition
{
    Rejected,
    Sent,
    Indeterminate,

    /// <summary>
    /// The requested action was not sent because the executor itself spent a known step first
    /// (cosmic exploration's temporary actions); the caller re-plans from the fresh state.
    /// </summary>
    ReplanAfterTempAction,
}

public readonly record struct CraftActionAttempt(
    CraftActionDisposition Disposition,
    string? Reason = null)
{
    public static CraftActionAttempt Rejected(string reason)
        => new(CraftActionDisposition.Rejected, reason);

    public static CraftActionAttempt ReplanAfterTempAction(string reason)
        => new(CraftActionDisposition.ReplanAfterTempAction, reason);

    public static CraftActionAttempt Sent()
        => new(CraftActionDisposition.Sent);

    public static CraftActionAttempt Indeterminate(string reason)
        => new(CraftActionDisposition.Indeterminate, reason);
}

/// <summary>
/// Result of a single crafting action execution attempt.
/// </summary>
public sealed record CraftActionResult
{
    public bool Success { get; init; }
    public CraftAction Action { get; init; }
    public string? ErrorMessage { get; init; }
    public int AttemptNumber { get; init; }

    public static CraftActionResult Succeeded(CraftAction action, int attempt = 1) => new()
    {
        Success = true,
        Action = action,
        AttemptNumber = attempt,
    };

    public static CraftActionResult Failed(CraftAction action, string reason, int attempt = 1) => new()
    {
        Success = false,
        Action = action,
        ErrorMessage = reason,
        AttemptNumber = attempt,
    };
}
