using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Validated reflection contract for DailyRoutines AutoRetainerWork (2.1.6.1 and 2.2.8.0).
/// It deliberately exposes only readiness, busy state, and a scoped listing-count
/// override; Ruri never invokes DailyRoutines' private task methods.
/// </summary>
/// <remarks>
/// Release builds since 2.2.x are obfuscated: the module and worker types, the module's private
/// fields ("workers", "config") and the worker methods get new names in every build. A member is
/// taken by its old name when that still exists, otherwise by what the obfuscator keeps: the
/// array of an abstract class nested in the module, the one abstract parameterless bool method of
/// that class, the Hook over the game's MoveToRetainerMarket delegate, the saved configuration
/// members, and OmenTools' public TaskHelper. Each must match exactly once or the contract fails.
/// </remarks>
public sealed class DailyRoutinesRetainerContract
{
    private const string MoveHookField = "MoveToRetainerMarketHook";
    private const string MoveDelegate = "MoveToRetainerMarket";
    private const BindingFlags InstanceMembers =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags DeclaredMembers = InstanceMembers | BindingFlags.DeclaredOnly;

    private readonly WorkerProbe[] _workers;
    private readonly IDictionary _itemConfigs;
    private readonly object _sync = new();

    private DailyRoutinesRetainerContract(WorkerProbe[] workers, IDictionary itemConfigs)
    {
        _workers = workers;
        _itemConfigs = itemConfigs;
    }

    /// <summary>Fails closed unless automatic new-listing pricing and its native hook are active.</summary>
    public static bool TryCreate(
        object? module,
        out DailyRoutinesRetainerContract? contract,
        out string error,
        string? version = null)
    {
        contract = null;
        if (module is null)
        {
            error = "DailyRoutines 自动雇员模块实例不可用。";
            return false;
        }

        try
        {
            var workers = ReadWorkers(module);
            var (priceWorker, hookField) = FindPriceWorker(workers);
            var probes = workers.Select(worker => CreateProbe(worker, ReferenceEquals(worker, priceWorker))).ToArray();

            var config = ReadConfig(module);
            if (!ReadBoolean(config, "AutoPriceAdjustWhenNewOnSale"))
            {
                error = "DailyRoutines 的“上架时自动修改价格”尚未启用。";
                return false;
            }

            if (ReadMember(config, "ItemConfigs") is not IDictionary itemConfigs)
                throw new ContractMismatchException("找不到物品配置表（ItemConfigs）");
            foreach (var key in new[] { "0_NQ", "0_HQ" })
            {
                if (!itemConfigs.Contains(key) || itemConfigs[key] is not { } itemConfig)
                    throw new ContractMismatchException($"物品配置表里没有通用配置 {key}");
                _ = RequireWritableIntMember(itemConfig.GetType(), "UpshelfCount");
            }

            var hook = hookField.GetValue(priceWorker);
            if (hook is null || !ReadBoolean(hook, "IsEnabled"))
            {
                error = "DailyRoutines 的 MoveToRetainerMarket Hook 未启用。";
                return false;
            }

            contract = new DailyRoutinesRetainerContract(probes, itemConfigs);
            error = string.Empty;
            return true;
        }
        catch (ContractMismatchException ex)
        {
            error = $"{DisplayName(version)} 的自动雇员作业和琉璃认识的版本不同（{ex.Message}），为避免误操作没有上架。";
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = $"读取 {DisplayName(version)} 的自动雇员作业失败，没有上架：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Any unreadable worker is considered busy so listing fails closed.</summary>
    public bool IsBusy
    {
        get
        {
            try
            {
                return _workers.Any(static worker => worker.IsBusy());
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Temporarily controls the count DailyRoutines substitutes in its listing hook.
    /// The exact previous value is restored when the scope is disposed.
    /// </summary>
    public IDisposable BeginQuantityOverride(uint itemId, bool hq, int quantity)
    {
        if (itemId == 0)
            throw new ArgumentOutOfRangeException(nameof(itemId));
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity));

        lock (_sync)
        {
            var quality = hq ? "HQ" : "NQ";
            var specificKey = $"{itemId}_{quality}";
            var fallbackKey = $"0_{quality}";
            var itemConfig = (_itemConfigs.Contains(specificKey) ? _itemConfigs[specificKey] : null)
                ?? (_itemConfigs.Contains(fallbackKey) ? _itemConfigs[fallbackKey] : null)
                ?? throw new InvalidOperationException($"DailyRoutines 缺少 {quality} 上架配置。");
            var accessor = RequireWritableIntMember(itemConfig.GetType(), "UpshelfCount");
            var previous = accessor.Get(itemConfig);
            accessor.Set(itemConfig, quantity);
            return new QuantityOverride(_sync, itemConfig, accessor, previous);
        }
    }

    private static string DisplayName(string? version)
        => string.IsNullOrEmpty(version) ? "DailyRoutines" : $"DailyRoutines {version}";

    private static object[] ReadWorkers(object module)
    {
        var moduleType = module.GetType();
        var field = moduleType.GetField("workers", InstanceMembers)
            ?? Single(
                moduleType.GetFields(DeclaredMembers).Where(candidate => IsWorkerArray(candidate.FieldType, moduleType)),
                "雇员任务列表");
        var workers = (field.GetValue(module) as IEnumerable)?.Cast<object?>()
            .Where(static worker => worker is not null)
            .Cast<object>()
            .ToArray() ?? [];
        return workers.Length > 0 ? workers : throw new ContractMismatchException("雇员任务列表是空的");
    }

    private static bool IsWorkerArray(Type type, Type moduleType)
        => type.IsSZArray
           && type.GetElementType() is { IsClass: true, IsAbstract: true } element
           && element.DeclaringType == moduleType;

    private static object ReadConfig(object module)
    {
        var moduleType = module.GetType();
        var field = moduleType.GetField("config", InstanceMembers)
            ?? Single(
                moduleType.GetFields(DeclaredMembers).Where(static candidate =>
                    HasMember(candidate.FieldType, "AutoPriceAdjustWhenNewOnSale")
                    && HasMember(candidate.FieldType, "ItemConfigs")),
                "模块配置");
        return field.GetValue(module) ?? throw new ContractMismatchException("模块配置还没有加载");
    }

    /// <summary>The price worker is the only one holding the hook on the game's listing function.</summary>
    private static (object Worker, FieldInfo Hook) FindPriceWorker(IEnumerable<object> workers)
        => Single(
            workers.Select(static worker => (Worker: worker, Hook: FindMoveHook(worker.GetType())))
                .Where(static pair => pair.Hook is not null)
                .Select(static pair => (pair.Worker, pair.Hook!)),
            "负责改价的雇员任务");

    private static FieldInfo? FindMoveHook(Type workerType)
    {
        if (workerType.GetField(MoveHookField, InstanceMembers) is { } named)
            return named;
        var matches = workerType.GetFields(InstanceMembers)
            .Where(static field => field.FieldType is { IsGenericType: true, Name: "Hook`1" } type
                && string.Equals(type.GetGenericArguments()[0].Name, MoveDelegate, StringComparison.Ordinal))
            .ToArray();
        return matches.Length == 0 ? null : Single(matches, "上架 Hook");
    }

    private static WorkerProbe CreateProbe(object worker, bool isPriceWorker)
    {
        var type = worker.GetType();
        var taskQueues = Hierarchy(type)
            .SelectMany(static level => level.GetFields(DeclaredMembers))
            .Where(static field => string.Equals(field.FieldType.Name, "TaskHelper", StringComparison.Ordinal)
                && field.FieldType.GetProperty("IsBusy", InstanceMembers) is { GetMethod: not null } property
                && property.PropertyType == typeof(bool))
            .ToArray();

        var busy = type.GetMethod("IsWorkerBusy", InstanceMembers, binder: null, Type.EmptyTypes, modifiers: null);
        if (busy is null)
        {
            // Renamed. The workers' base class declares exactly one abstract bool method without
            // parameters, and that is the busy check. A build that changes this could give the
            // method another meaning, so the price worker's own task queue must be readable too.
            busy = Single(
                Hierarchy(type)
                    .SelectMany(static level => level.GetMethods(DeclaredMembers))
                    .Where(static method => method is { IsAbstract: true, IsSpecialName: false }
                        && method.ReturnType == typeof(bool)
                        && method.GetParameters().Length == 0),
                "雇员任务的忙碌状态");
            if (isPriceWorker && taskQueues.Length == 0)
                throw new ContractMismatchException("找不到改价任务的任务队列（TaskHelper）");
        }
        else if (busy.ReturnType != typeof(bool))
        {
            throw new ContractMismatchException("雇员任务的忙碌状态类型变了");
        }

        return new WorkerProbe(worker, busy, taskQueues);
    }

    private static IEnumerable<Type> Hierarchy(Type type)
    {
        for (var level = type; level is not null && level != typeof(object); level = level.BaseType)
            yield return level;
    }

    private static T Single<T>(IEnumerable<T> candidates, string what)
    {
        var matches = candidates.Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ContractMismatchException($"找不到{what}"),
            _ => throw new ContractMismatchException($"{what}有多个候选，无法确定是哪一个"),
        };
    }

    private static bool HasMember(Type type, string name)
        => type.GetField(name, InstanceMembers) is not null
           || type.GetProperty(name, InstanceMembers)?.GetMethod is not null;

    private static object? ReadMember(object instance, string name)
    {
        var type = instance.GetType();
        if (type.GetField(name, InstanceMembers) is { } field)
            return field.GetValue(instance);
        if (type.GetProperty(name, InstanceMembers) is { GetMethod: not null } property)
            return property.GetValue(instance);
        throw new ContractMismatchException($"找不到成员 {name}");
    }

    private static bool ReadBoolean(object instance, string name)
        => ReadMember(instance, name) is bool value
            ? value
            : throw new ContractMismatchException($"成员 {name} 不是布尔值");

    private static IntMember RequireWritableIntMember(Type type, string name)
    {
        var property = type.GetProperty(name, InstanceMembers);
        if (property?.CanRead == true && property.CanWrite && property.PropertyType == typeof(int))
        {
            return new IntMember(
                instance => (int)(property.GetValue(instance) ?? 0),
                (instance, value) => property.SetValue(instance, value));
        }

        var field = type.GetField(name, InstanceMembers);
        if (field is not null && !field.IsInitOnly && field.FieldType == typeof(int))
        {
            return new IntMember(
                instance => (int)(field.GetValue(instance) ?? 0),
                (instance, value) => field.SetValue(instance, value));
        }

        throw new ContractMismatchException($"找不到可写的成员 {name}");
    }

    private sealed class ContractMismatchException(string message) : Exception(message);

    private sealed record WorkerProbe(object Worker, MethodInfo Busy, FieldInfo[] TaskQueues)
    {
        /// <summary>A task queue that was never created has nothing to run.</summary>
        public bool IsBusy()
            => (bool)Busy.Invoke(Worker, null)!
               || TaskQueues.Any(field => field.GetValue(Worker) is { } queue && ReadBoolean(queue, "IsBusy"));
    }

    private sealed record IntMember(Func<object, int> Get, Action<object, int> Set);

    private sealed class QuantityOverride(
        object sync,
        object itemConfig,
        IntMember accessor,
        int previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            lock (sync)
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                    accessor.Set(itemConfig, previous);
            }
        }
    }
}
