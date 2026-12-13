using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class BindingErrorHistoryTests
{
    [Fact]
    public void RepeatedErrorsKeepTheirIdentityAndAppearAfterThePreviousCursor()
    {
        var clock = new ManualClock();
        var history = new AgentBindingErrorHistory(timeProvider: clock);
        var signal = new AgentBindingErrorSignal("Warning", "PathError", "TextBox", "Text", "Address.City", "City", 7);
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
        Assert.Equal(first.FirstOccurredUtc, initial.FirstRetainedUtc);
        Assert.Empty(Read(history, new(After: update.NextCursor)).Records);
    }

    [Fact]
    public void FiltersAndPaginationRetainMatchingUpdatesInCursorOrder()
    {
        var clock = new ManualClock();
        var history = new AgentBindingErrorHistory(timeProvider: clock);
        history.Record(new("Warning", "PathError", "TextBox", "Text", "First", NodeId: 2));
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        history.Record(new("Warning", "PathError", "TextBox", "Text", "Unrelated", NodeId: 3));
        history.Record(new("Warning", "PathError", "TextBox", "Text", "Second", NodeId: 2));
        history.Record(new("Warning", "PathError", "TextBox", "Text", "Third", NodeId: 2));
        history.Record(new("Warning", "PathError", "TextBox", "IsVisible", NodeId: 2));

        var filter = new AgentBindingErrorRequest(NodeId: 2, TargetType: "textbox", Property: "text", SinceUtc: clock.UtcNow, Limit: 1);
        var first = Read(history, filter);
        Assert.Equal("Second", Assert.Single(first.Records).Path);
        Assert.True(first.HasMore);
        var last = Read(history, filter with { After = first.NextCursor });
        Assert.Equal("Third", Assert.Single(last.Records).Path);
        Assert.False(last.HasMore);
        Assert.Equal(Read(history).NextCursor, last.NextCursor);
    }

    [Fact]
    public void EvictionMarksOlderCursorsAndPreservesRecentlyRepeatedErrors()
    {
        var history = new AgentBindingErrorHistory(capacity: 2);
        var signal = new AgentBindingErrorSignal("Error", "PathError", "TextBox", "Text", "Keep");
        history.Record(signal);
        var oldestCursor = Read(history).NextCursor;
        history.Record(signal with { Path = "Evicted" });
        history.Record(signal);
        history.Record(signal with { Path = "New" });

        var page = Read(history, new(After: oldestCursor));
        Assert.Equal(1L, page.EvictedRecords);
        Assert.True(page.HistoryIncomplete);
        Assert.Equal(new[] { "Keep", "New" }, page.Records.Select(record => record.Path));
        Assert.False(Read(history, new(After: page.EvictedThrough)).HistoryIncomplete);
    }

    [Fact]
    public async Task ConcurrentBindingFailuresKeepAllCountsForTheSameTarget()
    {
        var history = new AgentBindingErrorHistory();
        await Parallel.ForEachAsync(Enumerable.Range(0, 800), (index, _) =>
        {
            history.Record(new("Error", "SourceUpdateFailed", "TextBox", "Text", NodeId: index % 2 + 1));
            return ValueTask.CompletedTask;
        });

        var result = Read(history);
        Assert.Equal(800L, result.NextCursor);
        Assert.Equal(2, result.Records.Count);
        Assert.All(result.Records, record => Assert.Equal(400L, record.Count));
    }

    [Fact]
    public void HistoryPreservesFrameworkPathAndFailurePointButBoundsReasonAndIdentifiers()
    {
        var history = new AgentBindingErrorHistory();
        history.Record(new("Warning", "PathError", "TextBox", "Text", "Settings[customerIdentifier].Title", "Key[customerIdentifier]"));
        history.Record(new("Error", "businessValueFromException", "TextBox", "Text", "Credentials.Token", "Token"));
        history.Record(new("Warning", "PathError", "TextBox", "Text", "Name", "Name"));
        history.Record(new("Warning", "businessValueFromException", "Bad[0]", "Bad[0]", "SecretSection.Token.Key", "Key"));
        history.Record(new("Warning", "PathError", "TextBox", "Text", new string('x', AgentProtocol.MaxDiagnosticPathChars + 1)));

        var result = Read(history);
        // 公开模板路径与失败位置（含索引器内容）按原样保留，只受长度上限约束。
        Assert.Contains(result.Records, r => r.Path == "Settings[customerIdentifier].Title" && r.FailurePoint == "Key[customerIdentifier]");
        Assert.Contains(result.Records, r => r.Path == "Credentials.Token" && r.FailurePoint == "Token");
        Assert.Contains(result.Records, r => r.Path == "Name" && r.FailurePoint == "Name");
        // Reason 与标识符边界仍生效：未知原因如实归 Unknown，非标识符的 TargetType/Property 被丢弃。
        var hostile = Assert.Single(result.Records, r => r.Path == "SecretSection.Token.Key");
        Assert.Equal(AgentDiagnosticLabels.Unknown, hostile.Reason);
        Assert.Null(hostile.TargetType);
        Assert.Null(hostile.Property);
        // 超长路径按长度上限丢弃，不写入历史。
        Assert.DoesNotContain(result.Records, r => r.Path is { Length: > AgentProtocol.MaxDiagnosticPathChars });
    }

    private static AgentBindingErrorResult Read(AgentBindingErrorHistory history, AgentBindingErrorRequest? request = null)
        => history.Query(request ?? new(), "fixture", "instance", new("Active", "fixture", "test"));

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
