using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// runtime-logs 有界历史的业务规则：原始模板与类型化参数的聚合、过滤、淘汰与拒绝口径。
/// 应用数据按观察到原值保留，不做通用自动脱敏。
/// </summary>
public sealed class RuntimeLogHistoryTests
{
    [Fact]
    public void RepeatedIdenticalLinesAggregateIntoOneRecordWithLaterCursor()
    {
        var clock = new ManualClock();
        var history = new AgentRuntimeLogHistory(timeProvider: clock);
        var signal = new AgentRuntimeLogSignal("Warning", "Binding", "An error occurred binding {Property}",
            [new object()], "BindingExpression", 40);
        history.Record(signal);
        var initial = Read(history);
        var first = Assert.Single(initial.Records);
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        history.Record(signal);

        var update = Read(history, new(After: initial.NextCursor));
        var latest = Assert.Single(update.Records);
        Assert.Equal(first.Id, latest.Id);
        Assert.Equal(2L, latest.Count);
        Assert.Equal(first.FirstOccurredUtc, latest.FirstOccurredUtc);
        Assert.Equal(clock.UtcNow, latest.LastOccurredUtc);
        Assert.Empty(Read(history, new(After: update.NextCursor)).Records);
    }

    [Fact]
    public void SameTemplateWithDifferentArgumentsStaysAsSeparateRecords()
    {
        var history = new AgentRuntimeLogHistory();
        history.Record(new("Warning", "Binding", "Column {Column} missing", [3]));
        history.Record(new("Warning", "Binding", "Column {Column} missing", [4]));
        history.Record(new("Warning", "Binding", "Column {Column} missing", [3]));

        var records = Read(history).Records;
        Assert.Equal(2, records.Count);
        Assert.Equal("Column 3 missing", records.Single(record => record.Text.Contains('3')).Text);
        Assert.Equal(2L, records.Single(record => record.Text.Contains('3')).Count);
    }

    [Fact]
    public void LevelFilterKeepsOnlyConfiguredMinimumAndAbove()
    {
        var history = new AgentRuntimeLogHistory();
        history.Record(new("Verbose", "Layout", "measure pass"));
        history.Record(new("Information", "Layout", "arrange pass"));
        history.Record(new("Warning", "Binding", "fallback applied"));
        history.Record(new("Error", "Binding", "conversion failed"));

        Assert.Equal(4, Read(history).Records.Count);
        Assert.Equal(new[] { "Warning", "Error" },
            Read(history, new(Level: "Warning")).Records.Select(record => record.Level));
        Assert.Equal(new[] { "Error" },
            Read(history, new(Level: "Error")).Records.Select(record => record.Level));
        Assert.Equal(4, Read(history, new(Level: "Verbose")).Records.Count);
    }

    [Fact]
    public void CategorySourceAndTextFiltersNarrowThePage()
    {
        var history = new AgentRuntimeLogHistory();
        history.Record(new("Warning", "Binding", "path {Path} broken", ["Holder.Name"], "BindingExpression"));
        history.Record(new("Warning", "Layout", "cycle in layout", null, "StackPanel"));
        history.Record(new("Error", "Binding", "conversion failed", null, null, 6));

        Assert.Equal(2, Read(history, new(Category: "binding")).Records.Count);
        Assert.Equal("StackPanel", Assert.Single(Read(history, new(Source: "StackPanel")).Records).Source);
        Assert.Equal(6, Assert.Single(Read(history, new(Text: "FAILED")).Records).EventId);
        // text 筛选匹配查询时渲染的展示文本（含标量参数替换结果）。
        Assert.Single(Read(history, new(Text: "holder.name")).Records);
        Assert.Empty(Read(history, new(Category: "Control")).Records);
    }

    [Fact]
    public void SinceUtcKeepsOnlyLinesOccurredAtOrAfterTheBoundary()
    {
        var clock = new ManualClock();
        var history = new AgentRuntimeLogHistory(timeProvider: clock);
        history.Record(new("Warning", "Binding", "early"));
        var boundary = clock.UtcNow.AddMinutes(1);
        clock.UtcNow = boundary.AddMinutes(1);
        history.Record(new("Warning", "Layout", "late"));

        var filtered = Read(history, new(SinceUtc: boundary));
        Assert.Equal("late", Assert.Single(filtered.Records).Text);
        Assert.Equal(2, Read(history).Records.Count);
    }

    [Fact]
    public void EvictionMarksOlderCursorsAndPreservesRecentlyRepeatedLines()
    {
        var history = new AgentRuntimeLogHistory(capacity: 2);
        var signal = new AgentRuntimeLogSignal("Warning", "Binding", "keep");
        history.Record(signal);
        var oldestCursor = Read(history).NextCursor;
        history.Record(signal with { Template = "evicted" });
        history.Record(signal);
        history.Record(signal with { Template = "new" });

        var page = Read(history, new(After: oldestCursor));
        Assert.Equal(1L, page.EvictedRecords);
        Assert.True(page.HistoryIncomplete);
        Assert.Equal(new[] { "keep", "new" }, page.Records.Select(record => record.Text));
        Assert.False(Read(history, new(After: page.EvictedThrough)).HistoryIncomplete);
    }

    [Fact]
    public void InvalidPagingLevelOrFilterInputsAreRejectedBeforeReading()
    {
        var history = new AgentRuntimeLogHistory();
        history.Record(new("Warning", "Binding", "kept"));

        Rejects(history, new(Limit: 0));
        Rejects(history, new(Limit: AgentRuntimeLogProtocol.MaxResults + 1));
        Rejects(history, new(After: -1));
        Rejects(history, new(Level: "Critical"));
        Rejects(history, new(Category: "bad category"));
        Rejects(history, new(Text: new string('x', AgentRuntimeLogProtocol.MaxTextChars + 1)));

        Assert.Equal(1, Read(history).RetainedRecords);
    }

    [Fact]
    public void OriginalTemplateAndTypedArgumentsAreKeptAsEvidence()
    {
        var history = new AgentRuntimeLogHistory();
        history.Record(new("Warning", "Binding", "Ratio {Value:F2} for {Name}", [1.5, "holder"]));

        var record = Assert.Single(Read(history).Records);
        Assert.Equal("Ratio {Value:F2} for {Name}", record.Template);
        Assert.False(record.TemplateTruncated);
        Assert.Equal("Ratio 1.50 for holder", record.Text);
        Assert.Equal(AgentDiagnosticLabels.Scalar, record.Arguments[0].Kind);
        Assert.Equal("System.Double", record.Arguments[0].Type);
        Assert.Equal("1.5", record.Arguments[0].Value);
        Assert.Equal("holder", record.Arguments[1].Value);
    }

    [Fact]
    public void NullUnobservableAndTruncatedArgumentsAreExpressedAsObserved()
    {
        var history = new AgentRuntimeLogHistory();
        var payload = new string('a', 600);
        history.Record(new("Warning", "Binding", "{NullArg} {Holder} {Payload}", [null, new object(), payload]));

        var record = Assert.Single(Read(history).Records);
        Assert.Equal(AgentDiagnosticLabels.Null, record.Arguments[0].Kind);
        Assert.Equal(AgentDiagnosticLabels.Object, record.Arguments[1].Kind);
        Assert.Equal(AgentDiagnosticLabels.Scalar, record.Arguments[2].Kind);
        Assert.True(record.Arguments[2].Truncated);
        Assert.Equal(AgentRuntimeLogText.MaxArgumentChars, record.Arguments[2].Value!.Length);
        Assert.Equal("null {Holder} " + new string('a', AgentRuntimeLogText.MaxArgumentChars) + "…", record.Text);
    }

    [Fact]
    public void ApplicationDataIsKeptAsObservedWithoutAutomaticRedaction()
    {
        var history = new AgentRuntimeLogHistory();
        history.Record(new("Warning", "Binding", "connect with {Password}", ["SuperSecret123"]));
        history.Record(new("Information", "Control", "authorization: Bearer ghp_abcdefghijklmnopqrstuv"));

        var result = Read(history);
        Assert.Equal("connect with SuperSecret123", result.Records[0].Text);
        Assert.Equal("SuperSecret123", Assert.Single(result.Records[0].Arguments).Value);
        var json = AgentJson.Serialize(result);
        Assert.Contains("SuperSecret123", json);
        Assert.Contains("ghp_", json);
    }

    [Fact]
    public void ControlCharactersAreStrippedFromDisplayAndOversizedTemplateIsTruncated()
    {
        var history = new AgentRuntimeLogHistory();
        history.Record(new("Warning", "Control", "line1\r\nline2\ttab\x1b[31mred" + new string('a', 600)));

        var record = Assert.Single(Read(history).Records);
        Assert.True(record.TemplateTruncated);
        Assert.DoesNotContain(record.Text, character => char.IsControl(character));
        Assert.True(record.Text.Length <= AgentRuntimeLogProtocol.MaxTextChars, $"实际 {record.Text.Length} 字符");
        Assert.EndsWith("…", record.Text);
        // ESC 等控制字符用 Ordinal 复核：xunit 字符串重载走文化比较，控制字符针在任意字符串上都判“命中”，不能用作本断言。
        Assert.Equal(-1, record.Text.IndexOf("\x1b", StringComparison.Ordinal));
    }

    [Fact]
    public void UnknownLevelIsRetainedButNeverMatchesALevelFilter()
    {
        var history = new AgentRuntimeLogHistory();
        history.Record(new("Bogus", "Binding", "odd level"));

        Assert.Equal("Unknown", Assert.Single(Read(history).Records).Level);
        Assert.Empty(Read(history, new(Level: "Verbose")).Records);
    }

    [Fact]
    public async Task ConcurrentWritesKeepEveryCountForTheSameLine()
    {
        var history = new AgentRuntimeLogHistory();
        await Parallel.ForEachAsync(Enumerable.Range(0, 800), (index, _) =>
        {
            history.Record(new("Error", "Binding", index % 2 == 0 ? "line-a" : "line-b"));
            return ValueTask.CompletedTask;
        });

        var result = Read(history);
        Assert.Equal(800L, result.NextCursor);
        Assert.Equal(2, result.Records.Count);
        Assert.All(result.Records, record => Assert.Equal(400L, record.Count));
    }

    private static AgentRuntimeLogResult Read(AgentRuntimeLogHistory history, AgentRuntimeLogRequest? request = null)
        => history.Query(request ?? new(), "fixture", "instance", new("Active", "fixture", "test"));

    private static void Rejects(AgentRuntimeLogHistory history, AgentRuntimeLogRequest request)
    {
        var failure = Assert.Throws<AgentOperationException>(() => Read(history, request));
        Assert.Equal(AgentOutcome.Rejected, failure.Outcome);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
