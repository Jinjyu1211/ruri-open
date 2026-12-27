using System;
using System.Linq;
using Ruri.Core.Inventory;
using Ruri.Core.Models;

namespace Ruri
{
    public sealed partial class RuriPlugin
    {
        internal DesynthRules DesynthRules() => Ruri.ProgressionRuns.BagCareSettings.Desynth(_configuration);
    }
}

namespace Ruri.ProgressionRuns
{
    /// <summary>Saved 精选 / 分解 settings → rules (page and commands share it).</summary>
    internal static class BagCareSettings
    {
        public static DesynthRules Desynth(PluginConfiguration configuration) => new()
        {
            Whitelist = configuration.DesynthWhitelist.ToArray(),
            MaxItemLevel = Math.Max(0, configuration.DesynthMaxItemLevel),
            MaxLevelGap = configuration.DesynthMaxLevelGap,
            AllowHq = configuration.DesynthAllowHq,
            KeepItems = configuration.DesynthKeepItems.ToArray(),
            MinFreeSlots = Math.Clamp(configuration.DesynthMinFreeSlots, 1, 100),
        };
    }
}
