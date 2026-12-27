using System;
using System.Collections.Generic;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace Ruri.Gathering.Game;

/// <summary>Lifestream IPC: travel commands and character switching. Fails soft.</summary>
internal sealed class LifestreamBridge
{
    private readonly IDalamudPluginInterface _pi;
    private readonly ICallGateSubscriber<string, object> _executeCommand;
    private readonly ICallGateSubscriber<bool> _isBusy;
    private readonly ICallGateSubscriber<string, string, int> _changeCharacter;

    public LifestreamBridge(IDalamudPluginInterface pi)
    {
        _pi              = pi;
        _executeCommand  = pi.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand");
        _isBusy          = pi.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        _changeCharacter = pi.GetIpcSubscriber<string, string, int>("Lifestream.ChangeCharacter");
    }

    public bool IsLoaded
        => PluginPresence.IsLoaded(_pi, "Lifestream");

    public bool IsBusy
    {
        get
        {
            try { return _isBusy.InvokeFunc(); }
            catch { return false; }
        }
    }

    public bool Execute(string command)
    {
        try
        {
            _executeCommand.InvokeAction(command);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Logs into another character; returns Lifestream's error code (0 = accepted) or -1.</summary>
    public int ChangeCharacter(string name, string world)
    {
        try { return _changeCharacter.InvokeFunc(name, world); }
        catch { return -1; }
    }
}

/// <summary>AutoRetainer IPC: venture timers and multi-mode control. Fails soft.</summary>
internal sealed class AutoRetainerBridge
{
    public sealed class RetainerInfo
    {
        public string Name          { get; set; } = string.Empty;
        public uint   VentureEndsAt { get; set; }
        public bool   HasVenture    { get; set; }
    }

    public sealed class CharacterInfo
    {
        public ulong  CID     { get; set; }
        public string Name    { get; set; } = string.Empty;
        public string World   { get; set; } = string.Empty;
        public bool   Enabled { get; set; }
        public List<RetainerInfo> RetainerData { get; set; } = [];
    }

    private const string Prefix = "AutoRetainer.PluginState.";

    private readonly IDalamudPluginInterface _pi;
    private readonly ICallGateSubscriber<bool> _isBusy;
    private readonly ICallGateSubscriber<Dictionary<ulong, HashSet<string>>> _enabledRetainers;
    private readonly ICallGateSubscriber<ulong, CharacterInfo> _character;
    private readonly ICallGateSubscriber<object> _enableMultiMode;
    private readonly ICallGateSubscriber<object> _disableAll;
    private readonly ICallGateSubscriber<object> _abortAll;

    public AutoRetainerBridge(IDalamudPluginInterface pi)
    {
        _pi               = pi;
        _isBusy           = pi.GetIpcSubscriber<bool>(Prefix + "IsBusy");
        _enabledRetainers = pi.GetIpcSubscriber<Dictionary<ulong, HashSet<string>>>(Prefix + "GetEnabledRetainers");
        _character        = pi.GetIpcSubscriber<ulong, CharacterInfo>("AutoRetainer.GetOfflineCharacterData");
        _enableMultiMode  = pi.GetIpcSubscriber<object>(Prefix + "EnableMultiMode");
        _disableAll       = pi.GetIpcSubscriber<object>(Prefix + "DisableAllFunctions");
        _abortAll         = pi.GetIpcSubscriber<object>(Prefix + "AbortAllTasks");
    }

    public bool IsLoaded
        => PluginPresence.IsLoaded(_pi, "AutoRetainer");

    public bool IsBusy
    {
        get
        {
            try { return _isBusy.InvokeFunc(); }
            catch { return false; }
        }
    }

    /// <summary>Seconds until the first enabled venture finishes (≤ 0 = ready now), or null if none.</summary>
    public long? SecondsUntilNextVenture(DateTimeOffset now)
    {
        try
        {
            long? best = null;
            var unix = now.ToUnixTimeSeconds();
            foreach (var (cid, names) in _enabledRetainers.InvokeFunc())
            {
                if (names.Count == 0)
                    continue;
                var character = _character.InvokeFunc(cid);
                if (character is not { Enabled: true })
                    continue;
                foreach (var retainer in character.RetainerData)
                {
                    if (!retainer.HasVenture || !names.Contains(retainer.Name))
                        continue;
                    var remaining = retainer.VentureEndsAt - unix;
                    if (best == null || remaining < best)
                        best = remaining;
                }
            }

            return best;
        }
        catch
        {
            return null;
        }
    }

    public bool EnableMultiMode() => Invoke(_enableMultiMode);

    public bool Disable()
        => Invoke(_abortAll) & Invoke(_disableAll);

    private static bool Invoke(ICallGateSubscriber<object> gate)
    {
        try
        {
            gate.InvokeAction();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
