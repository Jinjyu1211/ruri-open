using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Crafting.Solvers;
using SC = SirenCraft.Core;
using SCS = SirenCraft.Solver;

namespace Ruri.Crafting.Execution;

/// <summary>
/// Renders a recorded craft as a SirenCraft-compatible JSONL line (the same
/// <see cref="SCS.CraftRecord"/> shape its plugin and desktop app log, so their replay and
/// statistics tools can read Ruri exports unchanged) and appends it to a file in the user's
/// Downloads folder.
/// </summary>
public static class CraftOutcomeJsonl
{
    /// <summary>Downloads folder; falls back to Documents when it does not exist.</summary>
    public static string DefaultDirectory()
    {
        var downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(downloads)
            ? downloads
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    /// <summary>Appends one JSONL line per record to <c>Ruri制作记录-yyyy-MM.jsonl</c>; returns the file path.</summary>
    public static string Append(IEnumerable<CraftOutcomeRecord> records, string app, SCS.Tuning? tuning)
    {
        ArgumentNullException.ThrowIfNull(records);
        var directory = DefaultDirectory();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"Ruri制作记录-{DateTime.UtcNow:yyyy-MM}.jsonl");
        File.AppendAllLines(path, records.Select(record => JsonSerializer.Serialize(
            ToCraftRecord(record, app, tuning), SCS.SolveService.Json)));
        return path;
    }

    /// <summary>Maps a Ruri record onto SirenCraft's <see cref="SCS.CraftRecord"/> log line.</summary>
    public static SCS.CraftRecord ToCraftRecord(CraftOutcomeRecord record, string app, SCS.Tuning? tuning)
    {
        ArgumentNullException.ThrowIfNull(record);
        var setup = record.Setup;
        var steps = record.StepLog;
        var lastElapsed = 0d;
        var live = new List<SCS.LiveStep>(steps.Count);
        foreach (var step in steps)
        {
            var gap = (int)Math.Round(Math.Max(0, step.ElapsedSeconds - lastElapsed) * 1000);
            lastElapsed = step.ElapsedSeconds;
            var after = step.After;
            // Confirmed sends only; a stochastic action that gained nothing counts as a miss.
            var gained = after is not null
                && (after.Progress > step.Before.Progress || after.Quality > step.Before.Quality);
            var action = SirenCraftCraftSolver.SirenCraftActionOf(step.Action);
            live.Add(new SCS.LiveStep(
                action,
                Success: step.Action is not (Ruri.Core.Crafting.CraftAction.RapidSynthesis
                    or Ruri.Core.Crafting.CraftAction.HastyTouch)
                    || gained,
                Next: (SC.Condition)(int)(after?.Condition ?? step.Before.Condition),
                Drawn: after is not null && after.Condition != step.Before.Condition,
                Millis: gap > 0 ? gap : (int)(SC.ActionInfo.Of(action).Seconds * 1000),
                Suggested: action,
                Seen: gap,
                Chance: 0,
                Progress: after?.Progress ?? step.Before.Progress,
                Quality: after?.Quality ?? step.Before.Quality,
                Durability: after?.Durability ?? step.Before.Durability,
                Cp: after?.RemainingCP ?? step.Before.RemainingCP));
        }

        var outcome = record.Success
            ? SC.CraftOutcome.Completed
            : steps.Count > 0 && record.Progress >= record.MaxProgress && record.MaxProgress > 0
                ? SC.CraftOutcome.BelowRequirement
                : SC.CraftOutcome.Broken;
        return new SCS.CraftRecord(
            record.OccurredUtc.UtcDateTime,
            (int)record.RecipeId,
            setup?.CrafterLevel ?? 0,
            setup?.Craftsmanship ?? 0,
            setup?.Control ?? 0,
            setup?.CP ?? 0,
            setup?.Specialist ?? false,
            FromStart: (setup?.InitialState.Index ?? 1) == 1,
            outcome,
            record.Quality,
            record.MaxQuality,
            Unexplained: 0,
            DelineationsBefore: 0,
            DelineationsAfter: 0,
            Auto: record.Source == "订单自动制作",
            [.. live],
            app,
            Goal: AimOf(record),
            UseSpecialist: setup?.Specialist ?? false,
            EnhancedGood: setup?.EnhancedGood ?? false,
            Manipulation: setup?.ManipulationUnlocked ?? true,
            Notice: record.FailureReason,
            Tuning: tuning?.IsDefault() == false ? tuning : null);
    }

    private static SCS.Aim AimOf(CraftOutcomeRecord record) => record.Setup is { } setup
        ? setup.IsCollectable || setup.RequiredQuality > 0
            ? SCS.Aim.Finish
            : setup.LiveQualityTarget >= setup.CraftQualityMax && setup.RequiredQuality == 0
                ? SCS.Aim.Top
                : SCS.Aim.Best
        : SCS.Aim.Best;
}
