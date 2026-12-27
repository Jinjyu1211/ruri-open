using System;
using System.IO;
using System.Text.Json;

namespace Ruri.Core.Models;

/// <summary>Built-in gathering settings, stored in their own file next to Ruri's config.</summary>
public sealed class GatheringSettings
{
    public const string FileName = "ruri-gathering.json";

    private static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true };

    /// <summary>Mount to use; 0 = mount roulette.</summary>
    public uint MountId { get; set; }

    /// <summary>Fly when the zone's aether currents are complete.</summary>
    public bool UseFlight { get; set; } = true;

    /// <summary>Mount up when the destination is at least this far (yalms).</summary>
    public float MountDistance { get; set; } = 25f;

    public string MinerGearset    { get; set; } = string.Empty;
    public string BotanistGearset { get; set; } = string.Empty;

    public RotationSettings Rotation { get; set; } = new();

    /// <summary>Food item to keep up while gathering (0 = off); HQ is tried first.</summary>
    public uint FoodItemId { get; set; }

    /// <summary>Medicine/tea to keep up (0 = off).</summary>
    public uint MedicineItemId { get; set; }

    /// <summary>Cordial used between nodes when GP is below <see cref="CordialBelowGp"/> (0 = off).</summary>
    public uint CordialItemId { get; set; }
    public int  CordialBelowGp { get; set; } = 400;

    /// <summary>Self-repair with dark matter when gear condition drops below this percent (0 = off).</summary>
    public int RepairBelowPercent { get; set; }

    /// <summary>Seconds before a timed node opens to start travelling there.</summary>
    public int TimedNodeLeadSeconds { get; set; } = 60;

    /// <summary>Gather items that only grow in the Diadem (enters through the Firmament).</summary>
    public bool AllowDiadem { get; set; } = true;

    /// <summary>In the Diadem, fire the aethercannon at nearby enemies when the gauge is full.</summary>
    public bool DiademAetherCannon { get; set; } = true;

    /// <summary>In the Diadem, take a windmire when it halves the travel distance.</summary>
    public bool DiademWindmireJumps { get; set; } = true;

    /// <summary>
    /// Aetherial reduction of collectables when free bag slots drop below
    /// <see cref="ReduceBelowFreeSlots"/>. Off by default: reduction consumes collectables,
    /// and it is skipped while any collectable of the current target is in the bag.
    /// </summary>
    public bool ReduceCollectables   { get; set; }
    public int  ReduceBelowFreeSlots { get; set; } = 10;

    /// <summary>Extract materia from gear at 100% spiritbond between nodes.</summary>
    public bool ExtractMateria { get; set; }

    /// <summary>
    /// Pause gathering for AutoRetainer multi-mode when ventures are due, then log back into
    /// this character through Lifestream and continue.
    /// </summary>
    public bool RetainerBreaks          { get; set; }
    public int  RetainerBreakLeadSeconds { get; set; } = 300;

    public static GatheringSettings Load(DirectoryInfo? directory)
    {
        if (directory == null)
            return new GatheringSettings();
        var path = Path.Combine(directory.FullName, FileName);
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<GatheringSettings>(File.ReadAllText(path)) ?? new GatheringSettings();
        }
        catch (Exception)
        {
            // Unreadable settings fall back to defaults; the file is rewritten on next save.
        }

        return new GatheringSettings();
    }

    public void Save(DirectoryInfo? directory)
    {
        if (directory == null)
            return;
        var path = Path.Combine(directory.FullName, FileName);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, SaveOptions));
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>Per-preset switches (all on by default).</summary>
public sealed record RotationSettings
{
    public bool UseYieldSkills     { get; init; } = true;
    public bool UseBountiful       { get; init; } = true;
    public bool UseSolidReason     { get; init; } = true;
    public bool UseCrystalSkills   { get; init; } = true;
    public bool UseLuck            { get; init; } = true;
    public bool UseScrutiny        { get; init; } = true;

    /// <summary>GP kept back for a collectable rotation or the next node.</summary>
    public int GpReserve { get; init; }
}
