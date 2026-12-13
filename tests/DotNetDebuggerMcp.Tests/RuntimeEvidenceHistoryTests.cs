using System.Text.Json;
using DotNetDebuggerMcp.RuntimeHistory;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

public sealed class RuntimeEvidenceHistoryTests
{
    private static readonly RuntimeTarget First = new("Agent", "first-launch", 42, "sample");
    private static readonly RuntimeTarget Second = new("Agent", "second-launch", 42, "sample");
    private static readonly RuntimeHistoryFilter All = new(null, null, null, null, null, null, null);

    [Fact]
    public void 历史保留采集时的副本并区分空值和原值()
    {
        var history = new RuntimeEvidenceHistory(TimeProvider.System);
        var values = new object?[] { null, false, 0, "", " text " };
        history.Append(First, "get", "17", values);
        values[1] = true;

        var entry = Assert.Single(history.List(All, 0, null, 5).Entries);
        var evidence = history.Get(entry.Id, All)!.Evidence!.Value;
        Assert.Equal(JsonValueKind.Null, evidence[0].ValueKind);
        Assert.False(evidence[1].GetBoolean());
        Assert.Equal(0, evidence[2].GetInt32());
        Assert.Equal("", evidence[3].GetString());
        Assert.Equal(" text ", evidence[4].GetString());
    }

    [Fact]
    public void PID复用时按运行实例隔离并阻止按错实例取详情()
    {
        var history = new RuntimeEvidenceHistory(TimeProvider.System);
        history.Append(First, "get", "17", "旧实例");
        history.Append(Second, "get", "17", "新实例");

        var current = All with { Instance = Second.Instance, Pid = 42, Kind = "get", Subject = "17" };
        var newest = Assert.Single(history.List(current, 0, null, 5).Entries);
        Assert.Equal("新实例", history.Get(newest.Id, current)!.Evidence!.Value.GetString());
        Assert.Null(history.Get(1, current));
    }

    [Fact]
    public void 保存第一页上界后翻页不混入新增观察()
    {
        var history = new RuntimeEvidenceHistory(TimeProvider.System);
        history.Append(First, "get", "17", "第一条");
        history.Append(First, "get", "17", "第二条");
        var firstPage = history.List(All, 0, null, 1);

        history.Append(First, "get", "17", "下一轮的新观察");
        var secondPage = history.List(All, firstPage.NextAfterId!.Value, firstPage.ThroughId, 1);

        Assert.Equal(2, Assert.Single(secondPage.Entries).Id);
        Assert.Null(secondPage.NextAfterId);
        Assert.Equal(2, secondPage.ThroughId);
    }

    [Fact]
    public void 载荷超过单记录预算时保留索引并报告原件不可读()
    {
        var history = new RuntimeEvidenceHistory(TimeProvider.System);
        history.Append(First, "get", "17", new string('a', 600_000));

        var entry = Assert.Single(history.List(All, 0, null, 5).Entries);
        Assert.False(entry.EvidenceRetained);
        Assert.Equal("PayloadLimit", entry.EvidenceUnavailableReason);
        Assert.Null(history.Get(entry.Id, All)!.Evidence);
    }

    [Fact]
    public void 超过历史内存上限时淘汰旧记录并公开淘汰边界()
    {
        var history = new RuntimeEvidenceHistory(TimeProvider.System);
        var payload = new string('a', 500_000);
        for (var index = 0; index < 40; index++) history.Append(First, "get", null, payload);

        var page = history.List(All, 0, null, 100);
        Assert.NotEmpty(page.Entries);
        Assert.True(page.EvictedThroughId > 0);
        Assert.Equal(page.EvictedThroughId + 1, page.Entries[0].Id);
        var evicted = history.Get(1, All);
        Assert.Equal(page.EvictedThroughId, evicted!.EvictedThroughId);
        Assert.Null(evicted.Entry);
        Assert.Null(history.Get(41, All));
    }
}
