using System;
using System.Text.RegularExpressions;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;

namespace Ruri.Planning;

/// <summary>
/// Chinese plan-check reason for a failed craft simulation. The solver's English reason stays
/// in the log; the step shows what failed, the numbers it failed on and what can be changed.
/// </summary>
internal static partial class DryRunFailureText
{
    public static string Describe(
        CraftExecutionResult result,
        CraftState craft,
        int startingQuality,
        DryRunProfile profile)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(craft);
        ArgumentNullException.ThrowIfNull(profile);

        var target = craft.RequiredQuality > 0 ? craft.RequiredQuality : craft.CraftQualityMax;
        var goal = craft.IsCollectable ? "收藏价值要求" : craft.RequireHq ? "HQ" : "品质要求";
        var error = result.ErrorMessage ?? string.Empty;
        var reason = result.Result switch
        {
            CraftResult.FailedMinQuality =>
                $"模拟制作最高只做到品质 {result.FinalStep.Quality}/{target}，达不到{goal}",
            CraftResult.FailedDurability => "模拟制作耐久耗尽，无法完成",
            CraftResult.Cancelled => "模拟已取消",
            _ => DescribeSolverFailure(error, target, goal),
        };

        var qualityShort = result.Result == CraftResult.FailedMinQuality
            || error.Contains("Quality target", StringComparison.Ordinal);
        var stats = $"作业精度 {craft.StatCraftsmanship} / 加工精度 {craft.StatControl} / 制作力 {craft.StatCP}";
        var consumables = profile.Consumables is { } names ? $"，{names}" : string.Empty;
        var detail = $"（按 {stats}{consumables}，初始品质 {startingQuality}）";
        return qualityShort
            ? $"{reason}{detail}。可提高加工精度或制作力、使用食物/药水，或准备 HQ 素材"
            : $"{reason}{detail}";
    }

    private static string DescribeSolverFailure(string error, int target, string goal)
    {
        if (QualityBound().Match(error) is { Success: true } bound)
        {
            return $"按这些属性品质最多约 {bound.Groups[1].Value}，达不到{goal}所需的 {target}";
        }

        if (error.Contains("Progress is not reachable", StringComparison.Ordinal))
            return "作业精度或制作力不足，无法完成进展";
        if (error.Contains("exceeds the recipe maximum", StringComparison.Ordinal))
            return $"要求品质超过配方上限 {target}";
        if (error.Contains("Solver Unsupported", StringComparison.Ordinal))
            return "暂不支持模拟这个配方";
        if (error.Contains("TimedOut", StringComparison.Ordinal)
            || error.Contains("budget", StringComparison.OrdinalIgnoreCase)
            || error.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || error.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return "求解超时，没有在限定时间内找到制作方案（可再检查一次）";
        }

        // Anything else (an unusable action, a plan that ends early) is a solver defect; the
        // English detail is in the log.
        return "没有找到可行的制作方案（详细原因见 dalamud.log）";
    }

    [GeneratedRegex(@"admissible upper bound (\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex QualityBound();
}
