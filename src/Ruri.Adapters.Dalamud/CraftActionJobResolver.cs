using System;
using Ruri.Core.Crafting;

namespace Ruri.Adapters.Dalamud;

/// <summary>Resolves the job from current-client CraftAction metadata, without guessing IDs.</summary>
internal static class CraftActionJobResolver
{
    public static uint Resolve(uint rowId, uint declaredJobId, ReadOnlySpan<uint> jobActionIds)
    {
        if (declaredJobId is >= CraftActionMap.FirstCraftingJobId and <= CraftActionMap.LastCraftingJobId)
            return declaredJobId;

        // CN Daring Touch rows declare ClassJob=0, but their CRP..CUL columns identify
        // each job's row explicitly. Only accept one unique self-reference in those columns.
        if (rowId == 0 || declaredJobId != 0 || jobActionIds.Length != 8)
            return 0;

        uint resolvedJobId = 0;
        for (var index = 0; index < jobActionIds.Length; index++)
        {
            if (jobActionIds[index] != rowId)
                continue;
            if (resolvedJobId != 0)
                return 0;
            resolvedJobId = CraftActionMap.FirstCraftingJobId + (uint)index;
        }

        return resolvedJobId;
    }
}
