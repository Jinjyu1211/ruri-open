using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Quests;

/// <summary>Loads the library once, on a worker thread, when it is first asked for.</summary>
public sealed class QuestPathLibraryLoader
{
    private readonly Lazy<Task<QuestPathLibrary>> load;

    public QuestPathLibraryLoader()
        : this(QuestPathLibrary.Load)
    {
    }

    internal QuestPathLibraryLoader(Func<QuestPathLibrary> load) =>
        this.load = new Lazy<Task<QuestPathLibrary>>(() => Task.Run(load), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The library, or null while it is loading or after a failure. Starts the load; never blocks.</summary>
    public QuestPathLibrary? Current => load.Value.IsCompletedSuccessfully ? load.Value.Result : null;

    /// <summary>Why loading failed, or null.</summary>
    public string? Error => load.IsValueCreated && load.Value.IsFaulted
        ? $"任务路径数据加载失败：{load.Value.Exception?.GetBaseException().Message}"
        : null;

    public Task<QuestPathLibrary> GetAsync() => load.Value;
}
