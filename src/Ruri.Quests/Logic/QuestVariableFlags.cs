using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Quests.Model;

namespace Ruri.Quests.Logic;

/// <summary>
/// Matching of the six quest variables; entry i of a pattern belongs to variable i.
/// </summary>
public static class QuestVariableFlags
{
    /// <summary>
    /// Completion flags: every entry that is not null matches, and at least one entry says
    /// anything at all.
    /// </summary>
    public static bool Matches(ReadOnlySpan<byte> variables, IReadOnlyList<QuestVariableFlag?>? pattern)
    {
        if (pattern is not { Count: QuestVariableCount.Value } || variables.Length < pattern.Count)
            return false;
        var any = false;
        for (var index = 0; index < pattern.Count; index++)
        {
            if (pattern[index] is not { } flag)
                continue;
            if (!flag.Matches(variables[index]))
                return false;
            any |= flag.IsMeaningful;
        }
        return any;
    }

    /// <summary>Whether a step can be recognized as done by its completion flags.</summary>
    public static bool IsValid(IReadOnlyList<QuestVariableFlag?>? pattern) =>
        pattern is { Count: QuestVariableCount.Value } && pattern.Any(static flag => flag is { IsMeaningful: true });

    /// <summary>
    /// Required variables: without any accepted value the requirement is met; otherwise one
    /// accepted value in one variable is enough (the data is written for "or" across variables,
    /// Q-SS-5).
    /// </summary>
    public static bool MeetsRequirement(
        ReadOnlySpan<byte> variables, IReadOnlyList<IReadOnlyList<QuestVariableValue>?>? required)
    {
        if (required is not { Count: QuestVariableCount.Value })
            return true;
        var any = false;
        for (var index = 0; index < required.Count; index++)
        {
            foreach (var value in required[index] ?? [])
            {
                any = true;
                if (index < variables.Length && value.Matches(variables[index]))
                    return true;
            }
        }
        return !any;
    }
}
