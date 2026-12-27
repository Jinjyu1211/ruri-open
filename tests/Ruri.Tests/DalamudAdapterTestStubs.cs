using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc;

namespace Dalamud.Plugin
{
    public sealed class InstalledPluginState
    {
        public required string InternalName { get; init; }
        public required Version Version { get; init; }
        public bool IsLoaded { get; init; }
        public bool IsOutdated { get; init; }
    }

    public interface IDalamudPluginInterface
    {
        IReadOnlyList<InstalledPluginState> InstalledPlugins { get; }

        ICallGateSubscriber<TResult> GetIpcSubscriber<TResult>(string name);

        ICallGateSubscriber<T1, TResult> GetIpcSubscriber<T1, TResult>(string name);

        ICallGateSubscriber<T1, T2, TResult> GetIpcSubscriber<T1, T2, TResult>(string name);

        ICallGateSubscriber<T1, T2, T3, TResult> GetIpcSubscriber<T1, T2, T3, TResult>(string name);

        ICallGateSubscriber<T1, T2, T3, T4, TResult> GetIpcSubscriber<T1, T2, T3, T4, TResult>(string name);

    }
}

namespace Dalamud.Plugin.Ipc
{
    public interface ICallGateSubscriber<TResult>
    {
        bool HasFunction { get; }

        TResult InvokeFunc();

        void InvokeAction();
    }

    public interface ICallGateSubscriber<T1, TResult>
    {
        bool HasFunction { get; }

        TResult InvokeFunc(T1 argument1);

        void InvokeAction(T1 argument1);
    }

    public interface ICallGateSubscriber<T1, T2, TResult>
    {
        bool HasFunction { get; }

        TResult InvokeFunc(T1 argument1, T2 argument2);

        void InvokeAction(T1 argument1, T2 argument2);
    }

    public interface ICallGateSubscriber<T1, T2, T3, TResult>
    {
        bool HasFunction { get; }

        TResult InvokeFunc(T1 argument1, T2 argument2, T3 argument3);
    }

    public interface ICallGateSubscriber<T1, T2, T3, T4, TResult>
    {
        bool HasFunction { get; }

        TResult InvokeFunc(T1 argument1, T2 argument2, T3 argument3, T4 argument4);
    }

}

namespace Dalamud.Plugin.Services
{
    public interface ICommandManager
    {
        bool ProcessCommand(string content);
    }

    public interface IFramework
    {
        bool IsInFrameworkUpdateThread { get; }

        Task<TResult> Run<TResult>(
            Func<TResult> function,
            CancellationToken cancellationToken = default);


        Task Run(Action action, CancellationToken cancellationToken = default);

        // Default keeps older test frameworks compiling; FrameworkThreadGate tests override it.
        Task<TResult> RunOnFrameworkThread<TResult>(Func<TResult> function)
            => Task.FromResult(function());
    }

    public interface IObjectTable
    {
        ObjectTablePlayer? LocalPlayer { get; }
    }

    public sealed class ObjectTablePlayer
    {
        public Vector3 Position { get; init; }
    }

    public interface IPluginLog
    {
        void Information(string message);

        void Warning(string message);

        void Warning(Exception exception, string message);

        void Error(Exception exception, string message);
    }

    /// <summary>
    /// Minimal test stub: navigation tests never resolve aetheryte sheets, so the
    /// Lumina surface is intentionally empty. Only the type must compile.
    /// </summary>
    public interface IDataManager
    {
    }
}

namespace Ruri.Adapters.Dalamud
{
    /// <summary>
    /// Offline test stubs for the native teleport / world-travel dispatchers.
    /// The real implementations use unsafe FFXIVClientStructs and Lumina sheets
    /// that are unavailable in the test build; these stubs provide the symbols
    /// so LifestreamIpcNavigator compiles. They are never called in tests.
    /// </summary>
    internal static class NativeTelepo
    {
        internal static Func<uint, byte, bool>? TeleportHandler;

        public static bool Teleport(uint aetheryteId, byte subIndex = 0)
            => aetheryteId != 0
                && (TeleportHandler?.Invoke(aetheryteId, subIndex) ?? false);

        public static Task<bool> TeleportAsync(
            global::Dalamud.Plugin.Services.IFramework framework,
            uint aetheryteId,
            byte subIndex = 0,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Teleport(aetheryteId, subIndex));

        public static uint TerritoryOf(global::Dalamud.Plugin.Services.IDataManager dataManager, uint aetheryteId) => 0;

        public static uint ResolveAetheryteId(global::Dalamud.Plugin.Services.IDataManager dataManager, string areaName) => 0;
    }

    internal static partial class NativeWorldTravel
    {
        public static bool TravelTo(uint targetWorldId, ushort currentWorldId) => false;

        public static ushort GetCurrentWorldId(global::Dalamud.Plugin.Services.IObjectTable objectTable) => 0;

        public static uint ResolveWorldId(global::Dalamud.Plugin.Services.IDataManager dataManager, string worldName) => 0;
    }

    internal static partial class NativeGameCommand
    {
        public const int Teleport = 202;
        public const int RequestWorldTravel = 316;
        public const int ReturnIfNotLalafell = 214;
        public const int RequestHousingWard = 1107;

        public static bool Execute(int command, int param1 = 0, int param2 = 0, int param3 = 0, int param4 = 0) => false;

        public static Task<bool> TeleportToAetheryteAsync(
            global::Dalamud.Plugin.Services.IFramework framework,
            uint aetheryteId,
            uint subId = 0,
            bool useTicket = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public static Task<bool> RequestHousingWardAsync(
            global::Dalamud.Plugin.Services.IFramework framework,
            uint territoryType,
            uint wardIndex,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    internal static partial class NativeHousingReturn
    {
        internal static Func<global::Ruri.Core.Models.ReturnHouseLocation, Task<bool>>? ReturnHandler = null;

        public static Task<bool> ReturnToEstateAsync(
            global::Dalamud.Plugin.Services.IFramework framework,
            global::Ruri.Core.Models.ReturnHouseLocation estate,
            Func<Task<global::Ruri.Core.Models.LifestreamReturnLocationSnapshot>> readLocation,
            Func<Task<bool>> worldReady,
            global::Ruri.Core.Interfaces.ILogger logger,
            CancellationToken cancellationToken = default,
            global::Dalamud.Plugin.Services.IDataManager? dataManager = null)
            => ReturnHandler?.Invoke(estate) ?? Task.FromResult(false);
    }
}

namespace Ruri.Tests
{
    internal sealed class FakePluginInterface : Dalamud.Plugin.IDalamudPluginInterface
    {
        private readonly Dictionary<string, object> _gates = new(StringComparer.Ordinal);

        public List<Dalamud.Plugin.InstalledPluginState> Plugins { get; } = [];

        public IReadOnlyList<Dalamud.Plugin.InstalledPluginState> InstalledPlugins => Plugins;

        public void Register(string name, object gate) => _gates.Add(name, gate);

        public ICallGateSubscriber<TResult> GetIpcSubscriber<TResult>(string name)
            => (ICallGateSubscriber<TResult>)_gates[name];

        public ICallGateSubscriber<T1, TResult> GetIpcSubscriber<T1, TResult>(string name)
            => (ICallGateSubscriber<T1, TResult>)_gates[name];

        public ICallGateSubscriber<T1, T2, TResult> GetIpcSubscriber<T1, T2, TResult>(string name)
            => (ICallGateSubscriber<T1, T2, TResult>)_gates[name];

        // Unregistered three-argument gates (e.g. vnavmesh.Query.Mesh.NearestPoint, which only some
        // harnesses use) behave like an IPC whose provider is not loaded: subscribing works,
        // invoking throws.
        public ICallGateSubscriber<T1, T2, T3, TResult> GetIpcSubscriber<T1, T2, T3, TResult>(string name)
            => _gates.TryGetValue(name, out var gate)
                ? (ICallGateSubscriber<T1, T2, T3, TResult>)gate
                : new TernaryCallGate<T1, T2, T3, TResult>();

        public ICallGateSubscriber<T1, T2, T3, T4, TResult> GetIpcSubscriber<T1, T2, T3, T4, TResult>(string name)
            => (ICallGateSubscriber<T1, T2, T3, T4, TResult>)_gates[name];

    }

    internal sealed class FuncCallGate<TResult>(
        Func<TResult>? function = null,
        Action? action = null)
        : ICallGateSubscriber<TResult>
    {
        public bool HasFunction => function != null;

        public TResult InvokeFunc()
            => function != null
                ? function()
                : throw new InvalidOperationException("This IPC gate has no function delegate.");

        public void InvokeAction()
        {
            if (action == null)
                throw new InvalidOperationException("This IPC gate has no action delegate.");
            action();
        }
    }

    internal sealed class UnaryCallGate<T1, TResult>(
        Func<T1, TResult>? function = null,
        Action<T1>? action = null)
        : ICallGateSubscriber<T1, TResult>
    {
        public bool HasFunction => function != null;

        public TResult InvokeFunc(T1 argument1)
            => function != null
                ? function(argument1)
                : throw new InvalidOperationException("This IPC gate has no function delegate.");

        public void InvokeAction(T1 argument1)
        {
            if (action == null)
                throw new InvalidOperationException("This IPC gate has no action delegate.");
            action(argument1);
        }
    }

    internal sealed class BinaryCallGate<T1, T2, TResult>(
        Func<T1, T2, TResult>? function = null,
        Action<T1, T2>? action = null)
        : ICallGateSubscriber<T1, T2, TResult>
    {
        public bool HasFunction => function != null;

        public TResult InvokeFunc(T1 argument1, T2 argument2)
            => function != null
                ? function(argument1, argument2)
                : throw new InvalidOperationException("This IPC gate has no function delegate.");

        public void InvokeAction(T1 argument1, T2 argument2)
        {
            if (action == null)
                throw new InvalidOperationException("This IPC gate has no action delegate.");
            action(argument1, argument2);
        }
    }

    internal sealed class TernaryCallGate<T1, T2, T3, TResult>(
        Func<T1, T2, T3, TResult>? function = null,
        Action<T1, T2, T3>? action = null)
        : ICallGateSubscriber<T1, T2, T3, TResult>
    {
        public bool HasFunction => function != null;

        public TResult InvokeFunc(T1 argument1, T2 argument2, T3 argument3)
            => function != null
                ? function(argument1, argument2, argument3)
                : throw new InvalidOperationException("This IPC gate has no function delegate.");

        public void InvokeAction(T1 argument1, T2 argument2, T3 argument3)
        {
            if (action == null)
                throw new InvalidOperationException("This IPC gate has no action delegate.");
            action(argument1, argument2, argument3);
        }
    }

    internal sealed class FakeFramework : Dalamud.Plugin.Services.IFramework
    {
        private readonly object _sync = new();
        private readonly Queue<RunInterceptor> _interceptors = new();

        public bool IsInFrameworkUpdateThread { get; set; } = true;

        public RunPause PauseNextRun()
        {
            var pause = new RunPause();
            Enqueue(async (invoke, cancellationToken) =>
            {
                pause.Entered.TrySetResult();
                await pause.Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return invoke();
            });
            return pause;
        }

        public RunPause PauseRunAfterIgnoringCancellation(int passThroughRunCount)
        {
            if (passThroughRunCount < 0)
                throw new ArgumentOutOfRangeException(nameof(passThroughRunCount));

            for (var index = 0; index < passThroughRunCount; index++)
            {
                Enqueue((invoke, _) => Task.FromResult(invoke()));
            }

            var pause = new RunPause();
            Enqueue(async (invoke, _) =>
            {
                pause.Entered.TrySetResult();
                await pause.Release.Task.ConfigureAwait(false);
                return invoke();
            });
            return pause;
        }

        public RunPause PauseAfterRunInvocation(int passThroughRunCount)
        {
            if (passThroughRunCount < 0)
                throw new ArgumentOutOfRangeException(nameof(passThroughRunCount));

            for (var index = 0; index < passThroughRunCount; index++)
                Enqueue((invoke, _) => Task.FromResult(invoke()));

            var pause = new RunPause();
            Enqueue(async (invoke, cancellationToken) =>
            {
                var result = invoke();
                pause.Entered.TrySetResult();
                await pause.Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            });
            return pause;
        }

        public TaskCompletionSource BlockNextRunUntilCancelled()
        {
            var entered = NewSignal();
            Enqueue(async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("An infinite cancellation wait completed unexpectedly.");
            });
            return entered;
        }

        public TaskCompletionSource PauseNextRunCancellation(SynchronousCallPause cancellationPause)
        {
            ArgumentNullException.ThrowIfNull(cancellationPause);
            var armed = NewSignal();
            Enqueue((_, cancellationToken) =>
            {
                var completion = new TaskCompletionSource<object?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var registration = cancellationToken.Register(() =>
                {
                    try
                    {
                        cancellationPause.Block();
                        completion.TrySetCanceled(cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        completion.TrySetException(ex);
                    }
                });
                armed.TrySetResult();
                return AwaitCancellationAsync(completion.Task, registration);
            });
            return armed;
        }

        public Task<TResult> Run<TResult>(
            Func<TResult> function,
            CancellationToken cancellationToken = default)
        {
            RunInterceptor? interceptor = null;
            lock (_sync)
            {
                if (_interceptors.Count > 0)
                    interceptor = _interceptors.Dequeue();
            }

            if (interceptor == null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(function());
            }

            return RunInterceptedAsync<TResult>(interceptor, () => function(), cancellationToken);
        }

        public Task<TResult> RunOnFrameworkThread<TResult>(Func<TResult> function)
            => Task.FromResult(function());

        public async Task Run(Action action, CancellationToken cancellationToken = default)
            => await Run(
                    () =>
                    {
                        action();
                        return true;
                    },
                    cancellationToken)
                .ConfigureAwait(false);

        private void Enqueue(RunInterceptor interceptor)
        {
            lock (_sync)
                _interceptors.Enqueue(interceptor);
        }

        private static async Task<TResult> RunInterceptedAsync<TResult>(
            RunInterceptor interceptor,
            Func<object?> invoke,
            CancellationToken cancellationToken)
            => (TResult)(await interceptor(invoke, cancellationToken).ConfigureAwait(false))!;

        private static async Task<object?> AwaitCancellationAsync(
            Task<object?> completion,
            CancellationTokenRegistration registration)
        {
            try
            {
                return await completion.ConfigureAwait(false);
            }
            finally
            {
                registration.Dispose();
            }
        }

        internal sealed class RunPause
        {
            public TaskCompletionSource Entered { get; } = NewSignal();
            public TaskCompletionSource Release { get; } = NewSignal();
        }

        private delegate Task<object?> RunInterceptor(
            Func<object?> invoke,
            CancellationToken cancellationToken);

        private static TaskCompletionSource NewSignal()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class NullPluginLog : Dalamud.Plugin.Services.IPluginLog
    {
        public void Information(string message)
        {
        }

        public void Warning(string message)
        {
        }

        public void Warning(Exception exception, string message)
        {
        }

        public void Error(Exception exception, string message)
        {
        }
    }

    internal sealed class SynchronousCallPause : IDisposable
    {
        private readonly ManualResetEventSlim _release = new(false);

        public TaskCompletionSource Entered { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public void Block()
        {
            Entered.TrySetResult();
            if (!_release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Timed out waiting to release a paused fake provider call.");
        }

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();
    }
}
