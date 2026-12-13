using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

[Collection("UiTools")]
public sealed class UiBindingErrorToolsTests
{
    [Fact]
    public async Task OldAgentsWithoutCollectionCapabilityReturnUnsupported()
    {
        await using var server = await StartAgent(new FrameworkTarget(false));
        var result = await UiTools.UiBindingErrors(instance: server.Instance.InstanceId,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("结果: Unsupported", result);
    }

    [Fact]
    public async Task QueryDisplaysFrameworkPathAndCursorWithoutDuplicatingThePathInActionSummaries()
    {
        var target = new FrameworkTarget(true);
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var instance = server.Instance.InstanceId;
        var start = await UiTools.UiBindingErrors(action: "start", instance: instance, cancellationToken: ct);
        Assert.Contains("采集状态: Active", start);
        target.Collector!.History.Record(new("Warning", "PathError", "TextBox", "Text", "Items[customerPrimary]",
            NodeId: 8));

        var node = instance + ":8";
        var text = await UiTools.UiBindingErrors(instance: server.Instance.Pid.ToString(), node: node, property: "Text", cancellationToken: ct);
        Assert.Contains(node, text);
        Assert.Contains("下一游标: 1", text);
        Assert.Contains("历史", text);
        Assert.Contains("PathError", text);
        Assert.Contains("Items[customerPrimary]", text);

        var conflict = await UiTools.UiBindingErrors(instance: (server.Instance.Pid + 1).ToString(),
            node: node, cancellationToken: ct);
        Assert.Contains("结果: Rejected", conflict);

        var incremental = await UiTools.UiBindingErrors(instance: instance, after: 1, cancellationToken: ct);
        Assert.Contains("本页: 0", incremental);
        var stop = await UiTools.UiBindingErrors(action: "stop", instance: instance, cancellationToken: ct);
        Assert.Contains("采集状态: Inactive", stop);

        var rejected = await UiTools.UiBindingErrors(instance: instance, property: "Items[customerPrimary]", cancellationToken: ct);
        Assert.Contains("结果: Rejected", rejected);
        Assert.DoesNotContain("customerPrimary", rejected);
        Assert.DoesNotContain(DebugSessionService.Manager.Actions.Snapshot(), action => action.Tool == "ui_binding_errors"
            && (action.ArgsSummary.Contains("customerPrimary", StringComparison.Ordinal)
                || action.ResultSummary.Contains("customerPrimary", StringComparison.Ordinal)));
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
        var text = await UiTools.UiBindingErrors(instance: server.Instance.InstanceId, sinceUtc: timestamp,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(accepted ? "结果: Completed" : "结果: Rejected", text);
    }

    private static Task<AgentServer> StartAgent(FrameworkTarget target)
        => AgentServer.StartAsync(target, new() { PipeName = "mcp-binding-error-" + Guid.NewGuid().ToString("N") },
            TestContext.Current.CancellationToken);

    private sealed class FrameworkTarget(bool supported) : IAgentTarget
    {
        public FrameworkCollector? Collector { get; } = supported ? new() : null;
        public IAgentBindingErrorCollector? BindingErrors => Collector;
        public AgentCapabilities Capabilities { get; } = new("FrameworkFixture", "1.0", "1.0", supported ? ["binding-errors"] : []);
        public string? MainWindowTitle => null;

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }

    private sealed class FrameworkCollector : IAgentBindingErrorCollector
    {
        private volatile bool _active;
        public AgentBindingErrorHistory History { get; } = new();
        public AgentBindingErrorState GetState() => new(_active ? "Active" : "Inactive", "Fixture", "Fixture");
        public void Start() => _active = true;
        public void Stop() => _active = false;
    }
}
