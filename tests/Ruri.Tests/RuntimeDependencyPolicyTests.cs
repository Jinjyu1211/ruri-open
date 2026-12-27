using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Ruri.Tests;

public sealed class RuntimeDependencyPolicyTests
{
    private static readonly string[] ForbiddenRuntimeTokens =
    [
        "ArtisanIpcAdapter",
        "IExternalCraftingService",
        "CraftingMode",
        "Artisan.CraftItem",
        "Artisan.IsBusy",
        "Artisan.GetStopRequest",
        "Artisan.SetStopRequest",
        "Artisan.SetEnduranceStatus",
    ];

    [Fact]
    public void SourceTree_DoesNotContainArtisanIpcGates()
    {
        var sourceRoot = Path.Combine(FindRepositoryRoot(), "src");
        var violations = Directory
            .EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => ForbiddenRuntimeTokens
                .Where(gate => File.ReadAllText(path).Contains(gate, StringComparison.Ordinal))
                .Select(gate => $"{Path.GetRelativePath(sourceRoot, path)}: {gate}"))
            .ToArray();

        Assert.True(
            violations.Length == 0,
            "Artisan IPC runtime references remain:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "src"))
                && File.Exists(Path.Combine(current.FullName, "Ruri.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the Ruri repository root.");
    }
}
