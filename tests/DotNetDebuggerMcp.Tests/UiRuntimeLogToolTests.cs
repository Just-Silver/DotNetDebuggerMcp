using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>ui_runtime_logs 工具面的业务口径（假目标走真实 IPC；接线后转绿）。</summary>
[Collection("UiTools")]
public sealed class UiRuntimeLogToolTests
{
    [Fact]
    public async Task OldAgentsWithoutCollectionCapabilityReturnUnsupported()
    {
        await using var server = await StartAgent(new FrameworkTarget(false));
        var result = await UiRuntimeLogTool.UiRuntimeLogs(instance: server.Instance.InstanceId,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("结果: Unsupported", result);
    }

    [Fact]
    public async Task QueryDisplaysHistoryStateAndCursorAndRejectsInvalidFilters()
    {
        var target = new FrameworkTarget(true);
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var instance = server.Instance.InstanceId;

        var start = await UiRuntimeLogTool.UiRuntimeLogs(action: "start", instance: instance, cancellationToken: ct);
        Assert.Contains("采集状态: Active", start);
        target.Collector.History.Record(new("Warning", "Binding", "path failed", null, "BindingExpression", 40));
        target.Collector.History.Record(new("Warning", "Binding", "ratio {Value:F2}", [1.5]));

        var text = await UiRuntimeLogTool.UiRuntimeLogs(instance: instance, category: "binding", cancellationToken: ct);
        Assert.Contains("下一游标: 2", text);
        Assert.Contains("path failed", text);
        Assert.Contains("ratio 1.50", text);
        Assert.Contains("BindingExpression", text);
        Assert.Contains("结果: Completed", text);

        var incremental = await UiRuntimeLogTool.UiRuntimeLogs(instance: instance, after: 2, cancellationToken: ct);
        Assert.Contains("本页: 0", incremental);

        var badLevel = await UiRuntimeLogTool.UiRuntimeLogs(instance: instance, level: "Critical", cancellationToken: ct);
        Assert.Contains("结果: Rejected", badLevel);

        var filtersOnStart = await UiRuntimeLogTool.UiRuntimeLogs(action: "start", instance: instance,
            level: "Warning", cancellationToken: ct);
        Assert.Contains("结果: Rejected", filtersOnStart);

        var badAction = await UiRuntimeLogTool.UiRuntimeLogs(action: "resume", instance: instance, cancellationToken: ct);
        Assert.Contains("结果: Rejected", badAction);

        var stop = await UiRuntimeLogTool.UiRuntimeLogs(action: "stop", instance: instance, cancellationToken: ct);
        Assert.Contains("采集状态: Inactive", stop);
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00Z", true)]
    [InlineData("2026-01-01T00:00:00.1234567+00:00", true)]
    [InlineData("2026-01-01T00:00:00", false)]
    [InlineData("2026-1-01T00:00:00+00:00", false)]
    [InlineData("2026/01/01T00:00:00+00:00", false)]
    public async Task TimeFiltersRequireAnUnambiguousIsoTimestamp(string timestamp, bool accepted)
    {
        await using var server = await StartAgent(new FrameworkTarget(true));
        var text = await UiRuntimeLogTool.UiRuntimeLogs(instance: server.Instance.InstanceId, sinceUtc: timestamp,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(accepted ? "结果: Completed" : "结果: Rejected", text);
    }

    [Fact]
    public async Task ApplicationLogTextIsReturnedWithoutDuplicatingItInTheActionSummary()
    {
        const string secret = "ghp_ABCDEFGHIJKLMNOPQRSTUVWX";
        var target = new FrameworkTarget(true);
        await using var server = await StartAgent(target);
        var instance = server.Instance.InstanceId;

        target.Collector.History.Record(new("Warning", "Binding", $"authorization: Bearer {secret}", null));
        var text = await UiRuntimeLogTool.UiRuntimeLogs(instance: instance, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("结果: Completed", text);
        Assert.Contains(secret, text);

        Assert.DoesNotContain(DebugSessionService.Manager.Actions.Snapshot(), action =>
            action.Tool == "ui_runtime_logs"
            && (action.ArgsSummary.Contains(secret, StringComparison.Ordinal)
                || action.ResultSummary.Contains(secret, StringComparison.Ordinal)));
    }

    private static Task<AgentServer> StartAgent(FrameworkTarget target)
        => AgentServer.StartAsync(target, new() { PipeName = "mcp-runtime-log-" + Guid.NewGuid().ToString("N") },
            TestContext.Current.CancellationToken);

    private sealed class FrameworkTarget(bool supported) : IAgentTarget
    {
        public FrameworkCollector Collector { get; } = new();
        public bool SupportsRuntimeLogs { get; } = supported;
        public IAgentRuntimeLogCollector? RuntimeLogs => SupportsRuntimeLogs ? Collector : null;
        public AgentCapabilities Capabilities { get; } = new("FrameworkFixture", "1.0", "1.0",
            supported ? ["runtime-logs"] : []);
        public string? MainWindowTitle => null;

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }

    private sealed class FrameworkCollector : IAgentRuntimeLogCollector
    {
        private volatile bool _active;
        public AgentRuntimeLogHistory History { get; } = new();
        public AgentRuntimeLogState GetState() => new(_active ? "Active" : "Inactive", "Fixture", "Fixture");
        public void Start() => _active = true;
        public void Stop() => _active = false;
    }
}
