using Ruri.Core.Crafting;

namespace Ruri.Core.Crafting;

/// <summary>
/// Pure, testable decisions for the local per-action automation loop: when a finished craft
/// still needs an explicit completion confirmation, which failures are retryable, and when a
/// retry budget is exhausted. The Dalamud adapter only executes the primitives; the policy
/// decides.
/// </summary>
public static class LiveAutomationDecisions
{
    /// <summary>
    /// A finished craft needs a completion confirmation when the synthesis UI is still visible
    /// after the session ended. When the game already closed the UI (auto-close setting) no
    /// confirmation is needed.
    /// </summary>
    public static bool NeedsCompletionConfirmation(CraftSnapshot snapshot, bool synthesisUiVisible)
        => (snapshot.IsComplete || snapshot.IsFailed) && synthesisUiVisible;

    /// <summary>Whether a failed single-craft result is worth retrying (not a hard abort).</summary>
    public static bool IsRetryable(bool success, CraftResult result)
        => !success
            && result is CraftResult.FailedDurability or CraftResult.Unsolvable;

    /// <summary>Whether the retry budget allows another attempt.</summary>
    public static bool MayRetry(int completedAttempts, int maxAttempts)
        => completedAttempts < maxAttempts && maxAttempts > 0;

    /// <summary>Whether a live session that never became craftable should stop instead of retrying.</summary>
    public static bool IsNonRetryableSetupFailure(string? errorMessage)
        => errorMessage != null
            && (errorMessage.Contains("unavailable", System.StringComparison.OrdinalIgnoreCase)
                || errorMessage.Contains("executable", System.StringComparison.OrdinalIgnoreCase)
                || errorMessage.Contains("session", System.StringComparison.OrdinalIgnoreCase)
                || errorMessage.Contains("读不到", System.StringComparison.Ordinal)
                || errorMessage.Contains("不可用", System.StringComparison.Ordinal)
                || errorMessage.Contains("不能执行", System.StringComparison.Ordinal)
                || errorMessage.Contains("会话", System.StringComparison.Ordinal));
}
