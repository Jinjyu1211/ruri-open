using System;
using System.Text.RegularExpressions;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Plain Chinese wording for a solver that found no route. Solver reasons stay English
/// algorithm diagnostics for the log; anything the player sees goes through here.
/// </summary>
public static partial class SolverFailureText
{
    public static string Describe(SolverStatus status, string? reason)
    {
        var text = reason ?? string.Empty;
        if (status == SolverStatus.Unsupported || text.Contains("Solver Unsupported", StringComparison.Ordinal))
            return "暂不支持求解这个配方";
        if (QualityBound().Match(text) is { Success: true } bound)
            return $"按当前属性品质最多约 {bound.Groups[1].Value}，达不到要求";
        if (text.Contains("Progress is not reachable", StringComparison.Ordinal))
            return "作业精度或制作力不足，无法完成进展";
        if (text.Contains("exceeds the recipe maximum", StringComparison.Ordinal))
            return "要求品质超过配方上限";
        if (status == SolverStatus.TimedOut
            || text.Contains("budget", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return "求解超时，没在限定时间内找到制作方案";
        }
        if (status == SolverStatus.Cancelled)
            return "求解已取消";
        if (status == SolverStatus.Infeasible)
            return "从当前状态无法达成目标";
        return "没有找到可行的制作方案（详细原因见 dalamud.log）";
    }

    [GeneratedRegex(@"admissible upper bound (\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex QualityBound();
}
