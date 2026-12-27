namespace Ruri.Core.Models;

// 无人岛 settings (无人岛 page).
public sealed partial class PluginConfiguration
{
    /// <summary>允许操作无人岛: off = the page only reads and plans.</summary>
    public bool IslandActions { get; set; }

    public bool IslandSchedule { get; set; } = true;

    /// <summary>How many of the coming working days are scheduled (demand of later days is known better later).</summary>
    public int IslandScheduleDays { get; set; } = 1;

    public bool IslandCollectGranary { get; set; } = true;

    public bool IslandCollectPasture { get; set; } = true;

    /// <summary>Collects what the mammets harvested.</summary>
    public bool IslandCollectFarm { get; set; } = true;

    /// <summary>Harvest and sow by hand (plots without care).</summary>
    public bool IslandManualFarm { get; set; }

    /// <summary>Anything that costs 青船币 (expeditions, mammet care) is off unless this is on.</summary>
    public bool IslandSpendCowries { get; set; }

    /// <summary>青船币 that always stay.</summary>
    public int IslandCowryReserve { get; set; } = 1000;

    /// <summary>Send the granaries out (50 青船币 a day each).</summary>
    public bool IslandExpeditions { get; set; }

    /// <summary>Hand empty plots to the mammets (5 青船币 a day each).</summary>
    public bool IslandFarmCare { get; set; }

    public bool IslandExport { get; set; }

    /// <summary>How many of each material always stay.</summary>
    public int IslandExportReserve { get; set; } = 500;

    public bool IslandExportProduce { get; set; }

    public bool IslandExportLeavings { get; set; }
}
