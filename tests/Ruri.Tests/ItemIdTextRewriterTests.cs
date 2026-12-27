using System.Collections.Generic;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class ItemIdTextRewriterTests
{
    private static readonly Dictionary<uint, string> Names = new()
    {
        [49228u] = "3级意力之精华",
        [4001u] = "焦糖爆米花",
    };

    private static string? Resolve(uint id) => Names.GetValueOrDefault(id);

    [Fact]
    public void RewritesChineseItemReferences()
    {
        var text = "物品 49228 没有可用的获取途径：物品 49228 的市场报价已过期。";
        var rewritten = ItemIdTextRewriter.Rewrite(text, Resolve);
        Assert.Equal(
            "物品 3级意力之精华(49228) 没有可用的获取途径：物品 3级意力之精华(49228) 的市场报价已过期。",
            rewritten);
    }

    [Fact]
    public void RewritesQuantityMessagesAndKeepsNumbers()
    {
        var text = "当前服务器 白银乡 的市场在售数量不足：物品 4001 需要 12 个NQ，当前报价中没有足够的货源。";
        var rewritten = ItemIdTextRewriter.Rewrite(text, Resolve);
        Assert.Contains("物品 焦糖爆米花(4001)", rewritten);
        Assert.Contains("需要 12 个", rewritten);
    }

    [Fact]
    public void UnknownItemIdsStayUntouched()
    {
        var text = "未找到物品 99999 可用的配方";
        Assert.Equal(text, ItemIdTextRewriter.Rewrite(text, Resolve));
    }

    [Fact]
    public void NullAndEmptyPassThrough()
    {
        Assert.Null(ItemIdTextRewriter.Rewrite(null, Resolve));
        Assert.Equal(string.Empty, ItemIdTextRewriter.Rewrite(string.Empty, Resolve));
    }

    [Fact]
    public void NonItemIdNumbersAreNotRewritten()
    {
        var text = "配方 37823 的材料数量溢出";
        Assert.Equal(text, ItemIdTextRewriter.Rewrite(text, Resolve));
    }
}
