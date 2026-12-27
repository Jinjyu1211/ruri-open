using System.Collections.Generic;
using System.Text.Json;

namespace Ruri.Quests.Combat;

/// <summary>
/// Rotation presets handed to BossMod in its own format. Modules and tracks that a BossMod version does not
/// have are left out by it. The names are ruri's own, so that presets of other plugins are never touched.
/// </summary>
public static class BossModPresets
{
    /// <summary>Attacks the player's target.</summary>
    public const string Fight = "Ruri Quest Fight";

    /// <summary>Chooses targets as well, for solo duties.</summary>
    public const string Battle = "Ruri Quest Battle";

    /// <summary>Only moves and chooses targets.</summary>
    public const string Movement = "Ruri Quest Movement";

    public static readonly IReadOnlyList<string> Names = [Fight, Battle, Movement];

    private const string Rotation = "BossMod.Autorotation.";

    private static readonly string[] Jobs =
    [
        "DNC", "MCH", "MNK", "PCT", "PLD", "SAM", "SGE", "VPR", "NIN", "GNB", "SMN", "DRK", "RPR", "WHM", "AST", "BRD", "SCH", "BLM", "RDM", "DRG",
    ];

    /// <summary>These have no common track for cooldowns.</summary>
    private static readonly HashSet<string> WithoutBuffs = ["MNK", "SGE", "BLM"];

    public static string Build(string name)
    {
        var modules = new Dictionary<string, object>();
        if (name != Fight)
            modules[Rotation + "MiscAI.AutoTarget"] = new[] { Set("QuestBattle", "Enabled"), Set("Retarget", "Always") };
        if (name != Movement)
        {
            foreach (var job in Jobs)
            {
                var tracks = new List<object>();
                if (!WithoutBuffs.Contains(job))
                    tracks.Add(Set("Buffs", "Automatic"));
                tracks.Add(Set("AOE", "AOE"));
                tracks.Add(Set("Targeting", "Manual"));
                if (job == "PCT")
                    tracks.Add(Set("Motifs", "Downtime"));
                if (job == "BLM" && name == Battle)
                    tracks.Add(Set("LL", "Force"));
                modules[$"{Rotation}xan.{job}"] = tracks;
            }

            modules[Rotation + "VeynWAR"] = new[] { Set("AOE", "AutoFinishCombo") };
            foreach (var role in new[] { "MeleeAI", "TankAI", "RangedAI" })
                modules[$"{Rotation}xan.{role}"] = System.Array.Empty<object>();
        }

        modules[Rotation + "xan.HealerAI"] = new[] { Set("Esuna2", "HintOnly") };
        modules[Rotation + "MiscAI.NormalMovement"] = new[] { Set("Destination", "Pathfind") };
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["Name"] = name, ["Modules"] = modules });
    }

    private static Dictionary<string, string> Set(string track, string option) => new() { ["Track"] = track, ["Option"] = option };
}
