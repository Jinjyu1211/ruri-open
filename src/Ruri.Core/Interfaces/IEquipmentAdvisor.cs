using System.Threading.Tasks;
namespace Ruri.Core.Interfaces;

/// <summary>
/// Equipment optimization interface.
/// Default: simple rule-based (Deferred).
/// Alternative: Lisbeth remote equipment service (Needs Authorized Service).
/// </summary>
public interface IEquipmentAdvisor
{
    /// <summary>Equip optimal gear for the current job.</summary>
    Task EquipOptimalGearAsync();

    /// <summary>Optimize equipment across all jobs.</summary>
    Task OptimizeEquipmentAsync();
}
