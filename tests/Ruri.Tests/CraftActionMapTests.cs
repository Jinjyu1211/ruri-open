using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Crafting;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftActionMapTests
{
    [Theory]
    [InlineData("Reflect")]
    [InlineData("PreparatoryTouch")]
    [InlineData("DelicateSynthesis")]
    [InlineData("TrainedEye")]
    [InlineData("RefinedTouch")]
    [InlineData("QuickInnovation")]
    [InlineData("ImmaculateMend")]
    public void CurrentClientGeneralActions_AreRepresentedByLogicalEnum(string actionName)
    {
        Assert.True(Enum.TryParse<CraftAction>(actionName, out _), $"Missing logical action {actionName}");
    }

    [Theory]
    [InlineData(CraftAction.Reflect, 100387u)]
    [InlineData(CraftAction.PreparatoryTouch, 100299u)]
    [InlineData(CraftAction.DelicateSynthesis, 100323u)]
    [InlineData(CraftAction.TrainedEye, 100283u)]
    [InlineData(CraftAction.RefinedTouch, 100443u)]
    [InlineData(CraftAction.QuickInnovation, 100459u)]
    [InlineData(CraftAction.ImmaculateMend, 100467u)]
    public void CurrentClientGeneralActions_HaveValidatedCraftActionSeeds(
        CraftAction action,
        uint expectedSeedActionId)
    {
        var entry = Assert.Single(CraftActionCatalog.Entries, candidate => candidate.Action == action);
        Assert.Equal(expectedSeedActionId, entry.SeedActionId);
        Assert.Equal(GameCraftActionKind.CraftAction, entry.Kind);
    }

    [Fact]
    public void Build_ResolvesEveryCatalogActionForEveryCraftingJob()
    {
        var (rows, expected) = CompleteRows();
        var map = CraftActionMap.Build(rows);

        foreach (var entry in CraftActionCatalog.Entries)
        {
            for (var job = CraftActionMap.FirstCraftingJobId;
                 job <= CraftActionMap.LastCraftingJobId;
                 job++)
            {
                Assert.True(map.TryResolve(entry.Action, job, out var resolved));
                Assert.Equal(expected[(entry.SeedActionId, entry.Kind, job)], resolved);
            }
        }
    }

    [Fact]
    public void Build_PreservesDeclaredLevelAndResourceCostMetadata()
    {
        var (rows, _) = CompleteRows();
        var map = CraftActionMap.Build(rows);

        Assert.True(map.TryResolve(CraftAction.BasicSynthesis, 11, out var craftAction));
        Assert.Equal((byte)14, craftAction.ClassJobLevel);
        Assert.Equal(GameCraftActionResourceType.CraftingPoints, craftAction.ResourceCostType);
        Assert.Equal((ushort)10, craftAction.ResourceCostValue);

        Assert.True(map.TryResolve(CraftAction.WasteNot, 13, out var action));
        Assert.Equal((byte)16, action.ClassJobLevel);
        Assert.Equal(GameCraftActionResourceType.CraftingPoints, action.ResourceCostType);
        Assert.Equal((ushort)12, action.ResourceCostValue);
    }

    [Fact]
    public void Build_AliasesResolveToSameRowAndReverseToCanonicalAction()
    {
        var (rows, _) = CompleteRows();
        var map = CraftActionMap.Build(rows);

        Assert.True(map.TryResolve(CraftAction.CarefulSynthesis, 12, out var canonical));
        Assert.True(map.TryResolve(CraftAction.CarefulSynthesis2, 12, out var second));
        Assert.True(map.TryResolve(CraftAction.CarefulSynthesis3, 12, out var third));
        Assert.Equal(canonical, second);
        Assert.Equal(canonical, third);
        Assert.True(map.TryResolveLogical(canonical, out var logical));
        Assert.Equal(CraftAction.CarefulSynthesis, logical);
        Assert.True(map.TryResolveLogical(canonical.ActionId, out var logicalById));
        Assert.Equal(CraftAction.CarefulSynthesis, logicalById);
    }

    [Fact]
    public void Build_ActionRowReverseResolvesToCanonicalAction()
    {
        var (rows, _) = CompleteRows();
        var map = CraftActionMap.Build(rows);

        Assert.True(map.TryResolve(CraftAction.WasteNot, 13, out var resolved));
        Assert.Equal(GameCraftActionKind.Action, resolved.Kind);
        Assert.Equal((byte)16, resolved.ClassJobLevel);
        Assert.Equal(GameCraftActionResourceType.CraftingPoints, resolved.ResourceCostType);
        Assert.Equal((ushort)12, resolved.ResourceCostValue);
        Assert.True(map.TryResolveLogical(resolved, out var logical));
        Assert.Equal(CraftAction.WasteNot, logical);
        Assert.True(map.TryResolveLogical(resolved.ActionId, out var logicalById));
        Assert.Equal(CraftAction.WasteNot, logicalById);
    }

    [Fact]
    public void Build_UnsupportedLegacyActionDoesNotResolve()
    {
        var (rows, _) = CompleteRows();
        var map = CraftActionMap.Build(rows);

        Assert.False(CraftActionCatalog.IsSupported(CraftAction.InnerQuiet));
        Assert.False(map.TryResolve(CraftAction.InnerQuiet, 8, out _));
    }

    [Fact]
    public void Catalog_ClassifiesEveryLogicalActionExactlyOnce()
    {
        foreach (var action in Enum.GetValues<CraftAction>())
        {
            Assert.NotEqual(
                CraftActionCatalog.IsSupported(action),
                CraftActionCatalog.IsExplicitlyNonSendable(action));
        }
    }

    [Fact]
    public void Build_FingerprintIsDeterministicAndChangesWithMappedRows()
    {
        var (rows, _) = CompleteRows();
        var first = CraftActionMap.Build(rows);
        var reordered = CraftActionMap.Build(rows.AsEnumerable().Reverse());
        Assert.Equal(first.Fingerprint, reordered.Fingerprint);

        var seedName = rows.Single(row =>
            row.RowId == 100001 && row.Kind == GameCraftActionKind.CraftAction).Name;
        var changedRows = rows.Select(row =>
            row.Kind == GameCraftActionKind.CraftAction
            && row.ClassJobId == 9
            && row.Name == seedName
                ? row with { RowId = row.RowId + 1000000 }
                : row).ToArray();
        var changed = CraftActionMap.Build(changedRows);
        Assert.NotEqual(first.Fingerprint, changed.Fingerprint);
    }

    [Theory]
    [InlineData("level")]
    [InlineData("cost-type")]
    [InlineData("cost-value")]
    public void Build_FingerprintChangesWithMappedMetadata(string field)
    {
        var (rows, _) = CompleteRows();
        var target = rows.Single(row =>
            row.RowId == 4631 && row.Kind == GameCraftActionKind.Action);
        if (field == "cost-type")
        {
            ReplaceSeedRow(rows, 4631, row => row with { ResourceCostValue = 0 });
            target = rows.Single(row =>
                row.RowId == 4631 && row.Kind == GameCraftActionKind.Action);
        }

        var first = CraftActionMap.Build(rows);
        var changedTarget = field switch
        {
            "level" => target with { ClassJobLevel = (byte)(target.ClassJobLevel + 1) },
            "cost-type" => target with
            {
                ResourceCostType = GameCraftActionResourceType.None,
            },
            "cost-value" => target with
            {
                ResourceCostValue = (ushort)(target.ResourceCostValue + 1),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        var changedRows = rows.Select(row => row == target ? changedTarget : row).ToArray();

        var changed = CraftActionMap.Build(changedRows);

        Assert.NotEqual(first.Fingerprint, changed.Fingerprint);
    }

    [Fact]
    public void Build_MissingSeedFailsClosed()
    {
        var (rows, _) = CompleteRows();
        rows.RemoveAll(row =>
            row.RowId == 100001 && row.Kind == GameCraftActionKind.CraftAction);

        var error = Assert.Throws<InvalidOperationException>(() => CraftActionMap.Build(rows));
        Assert.Contains("找不到或不唯一", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_MissingJobMappingFailsClosed()
    {
        var (rows, _) = CompleteRows();
        var seedName = rows.Single(row =>
            row.RowId == 100001 && row.Kind == GameCraftActionKind.CraftAction).Name;
        rows.RemoveAll(row =>
            row.Kind == GameCraftActionKind.CraftAction
            && row.ClassJobId == 15
            && row.Name == seedName);

        var error = Assert.Throws<InvalidOperationException>(() => CraftActionMap.Build(rows));
        Assert.Contains("职业 15", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_AmbiguousJobMappingFailsClosed()
    {
        var (rows, _) = CompleteRows();
        var existing = rows.Single(row =>
            row.RowId == 100001 && row.Kind == GameCraftActionKind.CraftAction);
        rows.Add(existing with { RowId = 999999 });

        var error = Assert.Throws<InvalidOperationException>(() => CraftActionMap.Build(rows));
        Assert.Contains("对应了 2 个", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_ZeroClassJobLevelFailsClosed()
    {
        var (rows, _) = CompleteRows();
        ReplaceSeedRow(rows, 100001, row => row with { ClassJobLevel = 0 });

        var error = Assert.Throws<InvalidOperationException>(() => CraftActionMap.Build(rows));
        Assert.Contains("习得等级", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_UnsupportedResourceCostTypeFailsClosed()
    {
        var (rows, _) = CompleteRows();
        ReplaceSeedRow(rows, 4631, row => row with
        {
            ResourceCostType = (GameCraftActionResourceType)byte.MaxValue,
        });

        var error = Assert.Throws<InvalidOperationException>(() => CraftActionMap.Build(rows));
        Assert.Contains("消耗类型", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_CraftActionWithoutImplicitCpTypeFailsClosed()
    {
        var (rows, _) = CompleteRows();
        ReplaceSeedRow(rows, 100001, row => row with
        {
            ResourceCostType = GameCraftActionResourceType.None,
            ResourceCostValue = 0,
        });

        var error = Assert.Throws<InvalidOperationException>(() => CraftActionMap.Build(rows));
        Assert.Contains("缺少制作力消耗", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_NonzeroCostWithoutResourceTypeFailsClosed()
    {
        var (rows, _) = CompleteRows();
        ReplaceSeedRow(rows, 4631, row => row with
        {
            ResourceCostType = GameCraftActionResourceType.None,
        });

        var error = Assert.Throws<InvalidOperationException>(() => CraftActionMap.Build(rows));
        Assert.Contains("没写消耗类型", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static (
        List<GameCraftActionRow> Rows,
        Dictionary<(uint Seed, GameCraftActionKind Kind, uint Job), ResolvedCraftAction> Expected)
        CompleteRows()
    {
        var rows = new List<GameCraftActionRow>();
        var expected = new Dictionary<
            (uint Seed, GameCraftActionKind Kind, uint Job),
            ResolvedCraftAction>();
        var groups = CraftActionCatalog.Entries
            .GroupBy(entry => (entry.SeedActionId, entry.Kind))
            .Select(group => group.Key)
            .ToArray();

        for (var groupIndex = 0; groupIndex < groups.Length; groupIndex++)
        {
            var group = groups[groupIndex];
            var name = $"Action-{group.SeedActionId}";
            for (var job = CraftActionMap.FirstCraftingJobId;
                 job <= CraftActionMap.LastCraftingJobId;
                 job++)
            {
                var jobOffset = job - CraftActionMap.FirstCraftingJobId;
                var actionId = jobOffset == 0
                    ? group.SeedActionId
                    : group.Kind == GameCraftActionKind.CraftAction
                        ? 200000u + (uint)(groupIndex * 8) + jobOffset
                        : 50000u + (uint)(groupIndex * 8) + jobOffset;
                var classJobLevel = (byte)(job + 3);
                var resourceCost = (ushort)(job - 1);
                var row = new GameCraftActionRow(
                    actionId,
                    name,
                    job,
                    group.Kind,
                    classJobLevel,
                    GameCraftActionResourceType.CraftingPoints,
                    resourceCost);
                rows.Add(row);
                expected[(group.SeedActionId, group.Kind, job)] =
                    new ResolvedCraftAction(
                        actionId,
                        group.Kind,
                        classJobLevel,
                        GameCraftActionResourceType.CraftingPoints,
                        resourceCost);
            }
        }

        return (rows, expected);
    }

    private static void ReplaceSeedRow(
        List<GameCraftActionRow> rows,
        uint seedActionId,
        Func<GameCraftActionRow, GameCraftActionRow> replace)
    {
        var index = rows.FindIndex(row => row.RowId == seedActionId);
        Assert.True(index >= 0);
        rows[index] = replace(rows[index]);
    }
}
