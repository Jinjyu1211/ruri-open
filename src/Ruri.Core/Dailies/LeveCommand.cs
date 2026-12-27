using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Dailies;

/// <summary>
/// Options of the leve command on top of the saved settings: run &lt;n&gt;, free, spend=&lt;gil&gt;, field, large,
/// jobs=16,18, reserve=&lt;n&gt;. What is not given stays as set.
/// </summary>
public static class LeveCommand
{
    /// <summary>The number after "run" (0 = none).</summary>
    public static int Limit(IReadOnlyList<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        for (var i = 0; i + 1 < parts.Count; i++)
        {
            if (parts[i] == "run" && int.TryParse(parts[i + 1], out var limit) && limit > 0)
                return limit;
        }

        return 0;
    }

    public static LevePlanRequest Apply(LevePlanRequest request, IReadOnlyList<string> parts)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(parts);
        if (Limit(parts) is > 0 and var limit)
            request = request with { MaxAccepted = limit };
        foreach (var part in parts)
        {
            var cut = part.IndexOf('=');
            var value = cut < 0 ? string.Empty : part[(cut + 1)..];
            switch (cut < 0 ? part : part[..cut])
            {
                case "free":
                    request = request with { MaxSpend = 0 };
                    break;
                case "field":
                    request = request with { IncludeField = true };
                    break;
                case "large":
                    request = request with { AllowLarge = true };
                    break;
                case "spend" when int.TryParse(value, out var spend):
                    request = request with { MaxSpend = Math.Max(0, spend) };
                    break;
                case "reserve" when int.TryParse(value, out var reserve):
                    request = request with { ReserveAllowances = Math.Max(0, reserve) };
                    break;
                case "jobs":
                    var jobs = value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(static text => uint.TryParse(text, out var job) ? job : 0).Where(static job => job is >= 8 and <= 18).Distinct().ToArray();
                    // Naming miner or botanist asks for their leves.
                    if (jobs.Length > 0)
                        request = request with { Jobs = jobs, IncludeField = request.IncludeField || jobs.Any(static job => job is 16 or 17) };
                    break;
            }
        }

        return request;
    }
}
