using System;
using System.Collections.Generic;
using Ruri.Core.Integrations;
using Ruri.Ui.Lumin;

namespace Ruri.Ui.Policy;

/// <summary>What the tiles know about the plugin, read at most twice a second.</summary>
/// <param name="Running">Feature the running operation belongs to; null when idle or for a one-off operation.</param>
/// <param name="Missing">Needs that are not there now, with the text a tile shows for them.</param>
/// <param name="CompletedQuests">Null while not known (not logged in, not read yet).</param>
/// <param name="Details">Feature id → one short fact shown instead of 可用.</param>
internal sealed record FeatureContext(
    Feature? Running,
    bool CosmicRunning,
    IReadOnlyDictionary<FeatureNeed, string> Missing,
    IReadOnlySet<uint>? CompletedQuests,
    IReadOnlyDictionary<string, string> Details);

internal readonly record struct FeatureStatus(string Text, LuminTone Tone, bool Running = false);

internal static class FeatureStatusPolicy
{
    public static FeatureStatus Describe(Feature feature, FeatureContext context)
    {
        if (IsRunning(feature, context))
            return new("运行中", LuminTone.Info, true);
        foreach (var need in feature.NeedList)
        {
            if (context.Missing.TryGetValue(need, out var text))
                return new(text, LuminTone.Warn);
        }

        if (feature.Quest != 0 && context.CompletedQuests is { } done && !done.Contains(feature.Quest))
            return new($"缺任务「{FeatureCatalog.QuestName(feature.Quest)}」", LuminTone.Warn);
        if (context.Details.TryGetValue(feature.Id, out var detail))
            return new(detail, LuminTone.Neutral);
        // A view has nothing that could be missing: say where it is instead.
        return feature is { NeedList.Count: 0, OperationNames.Count: 0 }
            ? new(NavCatalog.Label(feature.Target.Page), LuminTone.Neutral)
            : new("可用", LuminTone.Good);
    }

    public static bool IsRunning(Feature feature, FeatureContext context)
        => (feature.Id == "cosmic" && context.CosmicRunning)
           || ReferenceEquals(context.Running, feature);

    /// <summary>Text for a need that an external plugin covers; null when the plugin is there.</summary>
    public static string? MissingPlugin(IntegrationStatus status)
        => status.IsAvailable ? null : $"缺 {status.IntegrationName}";
}
