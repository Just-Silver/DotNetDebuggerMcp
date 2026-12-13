using DotNetDebuggerMcp.Caching;
using DotNetDebuggerMcp.Pagination;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 可复用分页原语 <see cref="PageSpec"/> 用例：lines 参数解析口径、按范围直接切领域实体（不先转文本）、跨页阅读的下一页推导。
/// </summary>
public class PageSpecTests
{
    [Theory]
    [InlineData("1-1", 1, 1)]
    [InlineData("200-400", 200, 400)]
    [InlineData(" 3-5 ", 3, 5)]
    public void Parse_合法范围_返回分页请求(string input, int start, int end)
    {
        var (page, error) = PageSpec.Parse(input);

        Assert.Null(error);
        Assert.Equal(new PageSpec(start, end), page);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0-5")]
    [InlineData("5-2")]
    [InlineData("99999999999999-99999999999999")]
    public void Parse_非法输入_返回错误提示(string input)
    {
        var (_, error) = PageSpec.Parse(input);

        Assert.NotNull(error);
    }

    [Fact]
    public void Take_按范围直接切领域实体()
    {
        var entries = new[]
        {
            new CacheEntryInfo("a", "type\u001FA", 10, 1, 0),
            new CacheEntryInfo("b", "type\u001FB", 20, 2, 0),
            new CacheEntryInfo("c", "type\u001FC", 30, 3, 0),
            new CacheEntryInfo("d", "type\u001FD", 40, 4, 0),
        };

        var page = new PageSpec(2, 3);

        Assert.Equal(new[] { entries[1], entries[2] }, page.Take(entries));
    }

    [Fact]
    public void Take_请求超出末尾_截到末尾_起始越界返回空()
    {
        var entries = new[] { "a", "b", "c" };

        Assert.Equal(new[] { "b", "c" }, new PageSpec(2, 9).Take(entries));
        Assert.Empty(new PageSpec(4, 6).Take(entries));
    }

    [Fact]
    public void Next_未到末尾_保持本页宽度给出下一页_到末尾返回null()
    {
        Assert.Equal(new PageSpec(3, 4), new PageSpec(1, 2).Next(5));
        Assert.Null(new PageSpec(4, 5).Next(5)); // 本页已到末尾
        Assert.Null(new PageSpec(6, 8).Next(5)); // 起始越界
    }
}
