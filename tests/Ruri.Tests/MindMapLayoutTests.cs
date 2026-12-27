using System.Collections.Generic;
using System.Linq;
using Ruri.Ui.Policy;
using Xunit;

namespace Ruri.Tests;

public sealed class MindMapLayoutTests
{
    private sealed record N(string Name, params N[] Kids);

    private static readonly N Tree = new("root",
        new N("a", new N("a1"), new N("a2"), new N("a3")),
        new N("b"),
        new N("c", new N("c1")));

    private static MindMapLayoutResult<N> Layout(params string[] collapsed)
        => MindMapLayout.Layout(Tree, static n => n.Kids, collapsed.Contains, 100, 20, 40, 10);

    private static MindMapBox<N> Box(MindMapLayoutResult<N> layout, string name) => layout.Boxes.Single(b => b.Node.Name == name);

    [Fact]
    public void LevelsGoLeftToRightAndLeavesStackTopToBottom()
    {
        var layout = Layout();

        Assert.Equal(0, Box(layout, "root").X);
        Assert.Equal(140, Box(layout, "a").X);
        Assert.Equal(280, Box(layout, "a1").X);
        Assert.Equal([0f, 30f, 60f, 90f, 120f], new[] { "a1", "a2", "a3", "b", "c1" }.Select(n => Box(layout, n).Y));
        Assert.Equal(380, layout.Width);
        Assert.Equal(140, layout.Height);
    }

    [Fact]
    public void ParentsSitHalfwayBetweenTheirFirstAndLastChild()
    {
        var layout = Layout();

        Assert.Equal(30, Box(layout, "a").Y);
        Assert.Equal(120, Box(layout, "c").Y);
        Assert.Equal((30 + 120) / 2f, Box(layout, "root").Y);
        Assert.Equal("0/0", Box(layout, "a2").ParentPath);
        Assert.Equal("0/0/1", Box(layout, "a2").Path);
    }

    [Fact]
    public void CollapsedNodesHideTheirSubtreeAndTakeOneRow()
    {
        var layout = Layout("0/0");

        Assert.DoesNotContain(layout.Boxes, b => b.Node.Name.StartsWith("a", System.StringComparison.Ordinal) && b.Node.Name.Length > 1);
        var a = Box(layout, "a");
        Assert.True(a.Collapsed);
        Assert.True(a.HasChildren);
        Assert.Equal(0, a.Y);
        Assert.Equal(30, Box(layout, "b").Y);
        Assert.Equal(80, layout.Height);
    }

    [Fact]
    public void TheRootNeverCollapses()
    {
        var layout = Layout("0");

        Assert.False(Box(layout, "root").Collapsed);
        Assert.Equal(8, layout.Boxes.Count);
    }

    [Fact]
    public void CollapseAllFoldsEveryBranchBelowTheRoot()
    {
        var paths = MindMapLayout.CollapsiblePaths(Tree, static n => n.Kids).OrderBy(static p => p).ToArray();

        Assert.Equal(["0/0", "0/2"], paths);
        var layout = Layout(paths);
        Assert.Equal(["root", "a", "b", "c"], layout.Boxes.Select(static b => b.Node.Name));
    }
}
