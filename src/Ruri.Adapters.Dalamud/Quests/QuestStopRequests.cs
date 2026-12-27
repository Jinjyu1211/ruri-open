using System;
using System.Collections.Generic;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Asks TextAdvance and YesAlready to stand still by their shared list of stop requests (both check it; names seen in
/// TextAdvance 3.3.0.1 and YesAlready 1.14.14.0). Nothing of their settings changes, and the request ends with ruri.
/// Framework thread.
/// </summary>
public sealed class QuestStopRequests(IDalamudPluginInterface pluginInterface, IPluginLog log) : IDisposable
{
    private const string Requester = "ruri.quest";
    private static readonly string[] Lists = ["TextAdvance.StopRequests", "YesAlready.StopRequests"];

    private readonly Dictionary<string, HashSet<string>> _lists = [];
    private bool _stopped;

    public void Set(bool stop)
    {
        if (stop == _stopped)
            return;
        _stopped = stop;
        foreach (var name in Lists)
        {
            try
            {
                if (!_lists.TryGetValue(name, out var requests))
                {
                    if (!stop)
                        continue;
                    _lists[name] = requests = pluginInterface.GetOrCreateData<HashSet<string>>(name, static () => []);
                }

                lock (requests)
                {
                    if (stop)
                        requests.Add(Requester);
                    else
                        requests.Remove(Requester);
                }
            }
            catch (Exception ex)
            {
                log.Warning(ex, $"[QuestWindows] {name} could not be changed.");
            }
        }
    }

    public void Dispose()
    {
        Set(false);
        foreach (var name in _lists.Keys)
        {
            try
            {
                pluginInterface.RelinquishData(name);
            }
            catch (Exception ex)
            {
                log.Warning(ex, $"[QuestWindows] {name} could not be given back.");
            }
        }

        _lists.Clear();
    }
}
