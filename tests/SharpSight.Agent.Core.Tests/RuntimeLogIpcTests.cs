using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// runtime-logs 服务端通道的启停、幂等、拒绝与释放口径。
/// 依赖 IAgentTarget.RuntimeLogs 与 DispatchAsync 的 runtime-logs 分支（主会话接线后转绿）。
/// </summary>
public sealed class RuntimeLogIpcTests
{
    [Fact]
    public async Task QueryWorksWithoutDispatcherAndStopPreservesInstanceHistory()
    {
        var target = new FrameworkTarget();
        await using var server = await AgentServer.StartAsync(target, Options(), TestContext.Current.CancellationToken);
        Assert.Equal("Inactive", (await Invoke(server)).State.Status);
        Assert.Equal("Active", (await Invoke(server, new("start"))).State.Status);
        target.Collector.History.Record(new("Warning", "Binding", "kept {Value:F2} line", [2.5]));

        target.DispatcherAvailable = false;
        var page = await Invoke(server);
        Assert.Equal(server.Instance.InstanceId, page.InstanceId);
        Assert.Equal("DiagnosticFixture", page.Framework);
        var record = Assert.Single(page.Records);
        Assert.Equal("kept 2.50 line", record.Text);
        Assert.Equal("kept {Value:F2} line", record.Template);
        Assert.Equal("2.5", Assert.Single(record.Arguments).Value);
        Assert.Equal("Inactive", (await Invoke(server, new("stop"))).State.Status);
        Assert.Single((await Invoke(server)).Records);
        Assert.Empty((await Invoke(server, new(After: page.NextCursor))).Records);
    }

    [Fact]
    public async Task RepeatedStartKeepsTheFirstStartTimeAndStopIsIdempotent()
    {
        var target = new FrameworkTarget();
        await using var server = await AgentServer.StartAsync(target, Options(), TestContext.Current.CancellationToken);

        var started = await Invoke(server, new("start"));
        var restarted = await Invoke(server, new("start"));
        Assert.Equal(started.State.StartedAtUtc, restarted.State.StartedAtUtc);
        Assert.Equal("Active", restarted.State.Status);

        var stopped = await Invoke(server, new("stop"));
        Assert.Equal("Inactive", stopped.State.Status);
        var stoppedTwice = await Invoke(server, new("stop"));
        Assert.Equal("Inactive", stoppedTwice.State.Status);
        Assert.Equal(stopped.State.StartedAtUtc, stoppedTwice.State.StartedAtUtc);
    }

    [Fact]
    public async Task FiltersOnStartOrStopAreRejectedBeforeChangingTheCollector()
    {
        var target = new FrameworkTarget();
        await using var server = await AgentServer.StartAsync(target, Options(), TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<AgentCallException>(
            () => Invoke(server, new("start", Level: "Warning")));
        Assert.Equal(AgentOutcome.Rejected, failure.Outcome);
        Assert.Equal("Inactive", target.Collector.GetState().Status);

        var invalidAction = await Assert.ThrowsAsync<AgentCallException>(() => Invoke(server, new("resume")));
        Assert.Equal(AgentOutcome.Rejected, invalidAction.Outcome);
        Assert.Equal("Inactive", target.Collector.GetState().Status);
    }

    [Fact]
    public async Task ServerStopReleasesTheCollector()
    {
        var target = new FrameworkTarget();
        await using var server = await AgentServer.StartAsync(target, Options(), TestContext.Current.CancellationToken);
        Assert.Equal("Active", (await Invoke(server, new("start"))).State.Status);

        target.DispatcherAvailable = false;
        await server.DisposeAsync();
        Assert.Equal("Inactive", target.Collector.GetState().Status);
    }

    [Fact]
    public async Task MissingCollectorReturnsUnsupported()
    {
        var target = new FrameworkTarget(supportsRuntimeLogs: false);
        await using var server = await AgentServer.StartAsync(target, Options(), TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<AgentCallException>(() => Invoke(server, new("start")));
        Assert.Equal(AgentOutcome.Unsupported, failure.Outcome);
    }

    [Fact]
    public async Task FailedStartDoesNotExposeItsExceptionAndStillGetsStopped()
    {
        const string secret = "private-business-input";
        var target = new FrameworkTarget();
        target.Collector.StartFailure = new InvalidOperationException(secret);
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var options = new AgentServerOptions { PipeName = "runtime-logs-" + Guid.NewGuid().ToString("N"), Log = logs.Enqueue };
        await using var server = await AgentServer.StartAsync(target, options, TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<AgentCallException>(() => Invoke(server, new("start")));
        Assert.Equal(AgentOutcome.Failed, failure.Outcome);
        Assert.DoesNotContain(secret, failure.Message);
        await server.DisposeAsync();
        Assert.Equal("Inactive", target.Collector.GetState().Status);
        Assert.DoesNotContain(logs, line => line.Contains(secret, StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    private static AgentServerOptions Options() => new() { PipeName = "runtime-logs-" + Guid.NewGuid().ToString("N") };

    private static Task<AgentRuntimeLogResult> Invoke(AgentServer server, AgentRuntimeLogRequest? request = null)
        => AgentClient.InvokeAsync<AgentRuntimeLogResult>(
            server.Instance, AgentRuntimeLogProtocol.Method, request ?? new(), 5);

    private sealed class FrameworkTarget : IAgentTarget
    {
        public FrameworkTarget(bool supportsRuntimeLogs = true) => SupportsRuntimeLogs = supportsRuntimeLogs;

        public FrameworkCollector Collector { get; } = new();
        public bool SupportsRuntimeLogs { get; }
        public IAgentRuntimeLogCollector? RuntimeLogs => SupportsRuntimeLogs ? Collector : null;
        public bool DispatcherAvailable { get; set; } = true;
        public AgentCapabilities Capabilities { get; } = new("DiagnosticFixture", "1.0", "1.0", ["runtime-logs"]);
        public string? MainWindowTitle => null;

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => DispatcherAvailable ? Task.FromResult(operation()) : Task.FromException<T>(new InvalidOperationException("Dispatcher stopped"));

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
        public Exception? StartFailure { get; set; }
        public AgentRuntimeLogState GetState() => new(_active ? "Active" : "Inactive", "Fixture", "Fixture");
        public void Start()
        {
            _active = true;
            if (StartFailure is { } error) throw error;
        }
        public void Stop() => _active = false;
    }
}
