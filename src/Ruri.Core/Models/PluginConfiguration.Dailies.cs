using System.Collections.Generic;

namespace Ruri.Core.Models;

// 军队筹备 / 专家筹备 / 理符 settings (票据 page).
public sealed partial class PluginConfiguration
{
    // ---- Grand company supply / provisioning ----

    /// <summary>Jobs whose daily supply / provisioning mission is done (all eleven by default).</summary>
    public List<uint> GcSupplyJobs { get; set; } = [8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18];

    /// <summary>Craft supply items HQ (double seals and exp).</summary>
    public bool GcSupplyCraftHq { get; set; } = true;

    /// <summary>After the daily missions, hand in spare gear on the expert delivery tab (off by default).</summary>
    public bool GcExpertDelivery { get; set; }

    public bool GcExpertAllowHq { get; set; }

    public bool GcExpertAllowMateria { get; set; }

    /// <summary>Highest rarity handed in on expert delivery: 2 = green only, 3 = blue too.</summary>
    public int GcExpertMaxRarity { get; set; } = 2;

    public List<uint> GcExpertKeepItems { get; set; } = [];

    /// <summary>Game day (reset 20:00 UTC) of <see cref="GcSupplyDoneJobs"/>.</summary>
    public string GcSupplyDoneDay { get; set; } = string.Empty;

    /// <summary>Jobs whose mission ruri handed in on <see cref="GcSupplyDoneDay"/>.</summary>
    public List<uint> GcSupplyDoneJobs { get; set; } = [];

    // ---- Levequests ----

    /// <summary>Jobs whose crafting / fishing leves are done.</summary>
    public List<uint> LeveJobs { get; set; } = [8, 9, 10, 11, 12, 13, 14, 15, 18];

    /// <summary>0 = experience, 1 = gil.</summary>
    public int LeveGoal { get; set; }

    public int LeveReserveAllowances { get; set; }

    public bool LeveHq { get; set; } = true;

    /// <summary>Also take the 大规模 leves (10 allowances each; off by default).</summary>
    public bool LeveLarge { get; set; }

    /// <summary>Most gil the missing materials of one leve may cost (0 = only leves that cost nothing).</summary>
    public int LeveMaxSpend { get; set; } = 3000;

    /// <summary>When the run is stopped, give up the leves this run accepted and did not finish.</summary>
    public bool LeveAbandonOnStop { get; set; }

    /// <summary>Leves in the journal that ruri accepted ("character|leve"): only those are ever given up.</summary>
    public List<string> LeveAccepted { get; set; } = [];

    /// <summary>Also run mining / botany field leves (experimental, off by default).</summary>
    public bool LeveField { get; set; }

    /// <summary>Rounds of accept → make → hand in per run (each round up to 16 leves).</summary>
    public int LeveRounds { get; set; } = 1;
}
