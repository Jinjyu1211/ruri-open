using System;
using System.Collections.Generic;

namespace Ruri.Ui.Policy;

/// <summary>One placed box of a mind map; <see cref="X"/>/<see cref="Y"/> are its top-left corner.</summary>
public sealed record MindMapBox<T>(T Node, string Path, string? ParentPath, int Depth, float X, float Y, bool HasChildren, bool Collapsed);

public sealed record MindMapLayoutResult<T>(IReadOnlyList<MindMapBox<T>> Boxes, float Width, float Height);

/// <summary>
/// Left-to-right mind map layout: the root sits on the left, each level one column to the right.
/// Leaves (and collapsed nodes) stack top to bottom; a parent is centred on its first and last child,
/// so the connector from a parent forks into a vertical bracket that reaches every child.
/// Paths are "0", "0/1", "0/1/2" (child indices), stable for the collapse state.
/// </summary>
public static class MindMapLayout
{
    public static MindMapLayoutResult<T> Layout<T>(
        T root,
        Func<T, IReadOnlyList<T>> children,
        Func<string, bool> isCollapsed,
        float boxWidth,
        float boxHeight,
        float columnGap,
        float rowGap)
    {
        ArgumentNullException.ThrowIfNull(children);
        ArgumentNullException.ThrowIfNull(isCollapsed);

        var boxes = new List<MindMapBox<T>>();
        var cursor = 0f;
        var maxDepth = 0;
        Place(root, "0", null, 0);
        var height = boxes.Count == 0 ? 0f : cursor - rowGap;
        var width = (maxDepth + 1) * boxWidth + maxDepth * columnGap;
        return new MindMapLayoutResult<T>(boxes, width, height);

        float Place(T node, string path, string? parent, int depth)
        {
            maxDepth = Math.Max(maxDepth, depth);
            var kids = children(node);
            var hasChildren = kids.Count > 0;
            var collapsed = hasChildren && depth > 0 && isCollapsed(path);
            var index = boxes.Count;
            boxes.Add(null!);

            float y;
            if (!hasChildren || collapsed)
            {
                y = cursor;
                cursor += boxHeight + rowGap;
            }
            else
            {
                var first = 0f;
                var last = 0f;
                for (var i = 0; i < kids.Count; i++)
                {
                    var childY = Place(kids[i], $"{path}/{i}", path, depth + 1);
                    if (i == 0)
                        first = childY;
                    last = childY;
                }

                y = (first + last) * 0.5f;
            }

            boxes[index] = new MindMapBox<T>(node, path, parent, depth, depth * (boxWidth + columnGap), y, hasChildren, collapsed);
            return y;
        }
    }

    /// <summary>Paths that "collapse all" folds: every node below the root that has children.</summary>
    public static IEnumerable<string> CollapsiblePaths<T>(T root, Func<T, IReadOnlyList<T>> children)
    {
        ArgumentNullException.ThrowIfNull(children);
        var stack = new Stack<(T Node, string Path, int Depth)>();
        stack.Push((root, "0", 0));
        while (stack.Count > 0)
        {
            var (node, path, depth) = stack.Pop();
            var kids = children(node);
            if (kids.Count == 0)
                continue;
            if (depth > 0)
                yield return path;
            for (var i = 0; i < kids.Count; i++)
                stack.Push((kids[i], $"{path}/{i}", depth + 1));
        }
    }
}
