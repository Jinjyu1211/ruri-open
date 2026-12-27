using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Plugin;
using Ruri.Core.Models;
using Ruri.Infrastructure.Presets;

namespace Ruri;

internal sealed class PresetStorage
{
    private readonly PresetFileStore _store;

    public PresetStorage(IDalamudPluginInterface pluginInterface)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        var directory = new DirectoryInfo(pluginInterface.GetPluginConfigDirectory());
        directory.Create();
        _store = new PresetFileStore(Path.Combine(directory.FullName, "presets.json"));
    }

    public PresetLoadResult LastLoad { get; private set; } = new([], true, null);

    public List<PresetDocument> Load()
    {
        LastLoad = _store.Load();
        return LastLoad.Documents.Select(static document => document.DeepCopy()).ToList();
    }

    public void Save(IEnumerable<PresetDocument> presets)
        => _store.Save(presets);
}
