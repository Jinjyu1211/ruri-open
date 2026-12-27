using System.Collections.Generic;

namespace Ruri.Core.Models;

// 天穹街 / 云冠群岛 settings (肝武 page card).
public sealed partial class PluginConfiguration
{
    /// <summary>Jobs the 天穹街 mode runs: crafters hand in, miners / botanists go to the Diadem.</summary>
    public List<uint> FirmamentJobs { get; set; } = [8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>Level each job is taken to (0 = no level target; use the count).</summary>
    public int FirmamentTargetLevel { get; set; }

    /// <summary>Turn-ins (crafters) or raw materials (gatherers) per job when there is no level target.</summary>
    public int FirmamentCountPerJob { get; set; } = 10;

    /// <summary>Level 80+: make the 特供 (expert) turn-in instead of the normal one.</summary>
    public bool FirmamentSpecial { get; set; }

    /// <summary>Spend full kupo vouchers at 莉兹贝丝.</summary>
    public bool FirmamentLottery { get; set; } = true;

    /// <summary>Inspect Diadem materials at 弗洛帕桑 after gathering.</summary>
    public bool FirmamentInspect { get; set; } = true;

    /// <summary>练级: do the 70–100 trade quests as soon as the level allows (big experience).</summary>
    public bool DohDolTradeQuests { get; set; } = true;
}
