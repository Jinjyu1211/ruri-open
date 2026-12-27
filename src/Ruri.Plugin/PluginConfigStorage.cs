using Dalamud.Configuration;
using Ruri.Core.Models;

namespace Ruri;

/// <summary>
/// Dalamud-persisted envelope around the Core <see cref="PluginConfiguration"/>.
/// Core must stay free of Dalamud references, so only this thin adapter implements
/// <see cref="IPluginConfiguration"/>; the actual settings live in <see cref="Data"/>.
/// Dalamud serializes the concrete type (with a $type discriminator) and version-migrates
/// through <see cref="IPluginConfiguration.Version"/>.
/// </summary>
internal sealed class PluginConfigStorage : IPluginConfiguration
{
    /// <inheritdoc />
    public int Version { get; set; } = 1;

    /// <summary>The Core configuration model actually used by the plugin.</summary>
    public PluginConfiguration Data { get; set; } = new();
}
