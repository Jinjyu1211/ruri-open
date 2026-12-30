using System;
using System.Collections.Generic;

namespace Ruri.Core.Models;

/// <summary>Local, exportable crafting macro entry produced by the offline solver preview.</summary>
public sealed record SolverMacroEntry(
    string Id,
    string Name,
    uint ItemId,
    uint RecipeId,
    string Algorithm,
    string MacroText,
    DateTimeOffset SavedUtc)
{
    public int StepCount
    {
        get
        {
            var count = 0;
            using var reader = new System.IO.StringReader(MacroText ?? string.Empty);
            while (reader.ReadLine() is { } line)
                if (line.TrimStart().StartsWith("/ac ", StringComparison.OrdinalIgnoreCase)
                    || line.TrimStart().StartsWith("/action ", StringComparison.OrdinalIgnoreCase))
                    count++;
            return count;
        }
    }
}
