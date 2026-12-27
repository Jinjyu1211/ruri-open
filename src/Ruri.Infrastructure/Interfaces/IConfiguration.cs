namespace Ruri.Infrastructure.Interfaces;

/// <summary>
/// Plugin configuration interface.
/// </summary>
public interface IConfiguration
{
    bool DisableCraftingAtHome { get; set; }
    bool DisableWaitingAtHome { get; set; }
    bool UseAetheryteAsHome { get; set; }
    T Get<T>(string key, T defaultValue);
    void Set<T>(string key, T value);
    void Save();
}
