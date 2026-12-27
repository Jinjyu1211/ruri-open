using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Common.Lua;
using Ruri.Quests.Steps.Interactions;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Lets the script function "Snipe" of a quest scene answer 1 (hit) at once instead of starting the minigame. The hook
/// exists only while a step has it armed. Checked offline in the CN client of 2026-11-24: the signature occurs once and
/// the scene's script function "Snipe" jumps to it. Pending Manual Validation.
/// </summary>
public sealed class SnipeHook : IQuestSnipe
{
    private const string Signature =
        "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 50 48 8B F9 48 8D 4C 24 20 E8 ?? ?? ?? ?? 48 8B 4C 24 28 BA 02 00 00 00";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly ISigScanner _scanner;
    private readonly IPluginLog _log;
    private Task<(nint Address, IGameInteropProvider? Interop)>? _found;

    public SnipeHook(IDalamudPluginInterface pluginInterface, IFramework framework, ISigScanner scanner, IPluginLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    private unsafe delegate ulong SnipeDelegate(EventSceneModuleImplBase* scene, lua_State* state);

    public async Task<IDisposable?> ArmAsync(CancellationToken ct)
    {
        try
        {
            // Scanning takes a while, and creating services waits for the game thread; both off it, and once.
            var (address, interop) = await (_found ??= Task.Run(Find, CancellationToken.None)).WaitAsync(ct).ConfigureAwait(false);
            return interop is null ? null : await _framework.Run(() => Arm(address, interop), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "[Quest] The sniping function could not be hooked.");
            return null;
        }
    }

    private (nint Address, IGameInteropProvider? Interop) Find()
    {
        var found = _scanner.ScanAllText(Signature);
        if (found.Length == 1)
            return (found[0], _pluginInterface.Create<Services>()?.Interop);
        _log.Warning($"[Quest] The sniping function was found {found.Length} times in this client; not used.");
        return (0, null);
    }

    private unsafe Armed? Arm(nint address, IGameInteropProvider interop)
    {
        if (lua_State.MemberFunctionPointers.lua_pushnumber == null)
        {
            _log.Warning("[Quest] lua_pushnumber is not known in this client; sniping is left to the player.");
            return null;
        }

        return new Armed(interop, address, _framework, _log);
    }

    // Constructor injection (see BuiltInFishingService.Production.cs).
    private sealed class Services(IGameInteropProvider interop)
    {
        public IGameInteropProvider Interop { get; } = interop;
    }

    private sealed unsafe class Armed : IDisposable
    {
        private readonly IFramework _framework;
        private readonly IPluginLog _log;
        private readonly Hook<SnipeDelegate> _hook;
        private int _disposed;

        public Armed(IGameInteropProvider interop, nint address, IFramework framework, IPluginLog log)
        {
            _framework = framework;
            _log = log;
            _hook = interop.HookFromAddress<SnipeDelegate>(address, Hit);
            _hook.Enable();
            log.Information("[Quest] Sniping hook on.");
        }

        public void Dispose()
        {
            // From here on the detour passes everything through. Dalamud removes what is left when the plugin unloads.
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (_framework.IsFrameworkUnloading)
                _hook.Dispose();
            else
                _ = _framework.RunOnFrameworkThread(_hook.Dispose);
            _log.Information("[Quest] Sniping hook off.");
        }

        private ulong Hit(EventSceneModuleImplBase* scene, lua_State* state)
        {
            if (state == null || Volatile.Read(ref _disposed) != 0)
                return _hook.Original(scene, state);
            state->lua_pushnumber(1);
            _log.Information("[Quest] Sniping answered.");
            return 1;
        }
    }
}
