using System;
using System.IO;
using Ruri.Core.Models;
using Ruri.Infrastructure.Presets;
using Xunit;

namespace Ruri.Tests;

public sealed class PresetFileStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ruri-presets-" + Guid.NewGuid().ToString("N"));

    public PresetFileStoreTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void Load_CorruptJson_ReturnsFailureAndSaveIsRefused()
    {
        var path = Path.Combine(_directory, "presets.json");
        File.WriteAllText(path, "{not-json");
        var store = new PresetFileStore(path);

        var result = store.Load();

        Assert.False(result.CanSave);
        Assert.Contains("无法解析", result.Error, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => store.Save([]));
        Assert.Equal("{not-json", File.ReadAllText(path));
    }

    [Fact]
    public void Save_UsesAtomicReplacementAndCanReload()
    {
        var path = Path.Combine(_directory, "presets.json");
        var store = new PresetFileStore(path);
        store.Save([new PresetDocument { Id = "p1", Name = "测试" }]);

        var result = new PresetFileStore(path).Load();

        Assert.True(result.CanSave);
        Assert.Equal("测试", Assert.Single(result.Documents).Name);
        Assert.False(File.Exists(path + ".tmp"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
