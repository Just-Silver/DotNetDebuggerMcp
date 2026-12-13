using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class BindingErrorIpcTests
{
    [Fact]
    public async Task QueryWorksWithoutDispatcherAndStopPreservesInstanceHistory()
    {
        var target = new FrameworkTarget();
        await using var server = await AgentServer.StartAsync(target, Options(), TestContext.Current.CancellationToken);
        Assert.Equal("Inactive", (await Invoke(server)).State.Status);
        Assert.Equal("Active", (await Invoke(server, new("start"))).State.Status);
        target.Collector.History.Record(new("Error", "PathError", "TextBox", "Text", "City", NodeId: 7));

        target.DispatcherAvailable = false;
        var page = await Invoke(server, new(NodeId: 7));
        Assert.Equal(server.Instance.InstanceId, page.InstanceId);
        Assert.Equal("DiagnosticFixture", page.Framework);
        Assert.Equal("City", Assert.Single(page.Records).Path);
        Assert.Equal("Inactive", (await Invoke(server, new("stop"))).State.Status);
        Assert.Single((await Invoke(server)).Records);
        Assert.Empty((await Invoke(server, new(After: page.NextCursor))).Records);
    }

    [Fact]
    public async Task InvalidCursorCannotStartCollectionAndServerStopReleasesCollector()
    {
        var target = new FrameworkTarget();
        await using var server = await AgentServer.StartAsync(target, Options(), TestContext.Current.CancellationToken);
        var rejected = await Assert.ThrowsAsync<AgentCallException>(() => Invoke(server, new("start", After: 99)));
        Assert.Equal(AgentOutcome.Rejected, rejected.Outcome);
        Assert.Equal("Inactive", (await Invoke(server)).State.Status);

        Assert.Equal("Active", (await Invoke(server, new("start"))).State.Status);
        target.DispatcherAvailable = false;
        await server.DisposeAsync();
        Assert.Equal("Inactive", target.Collector.GetState().Status);
    }

    [Theory]
    [InlineData("start", 32, null)]
    [InlineData("query", 25, "Property[private-index]")]
    public async Task InvalidPagingOrPropertyFiltersAreRejectedBeforeChangingTheCollector(
        string action, int limit, string? property)
    {
        var target = new FrameworkTarget();
        await using var server = await AgentServer.StartAsync(target, Options(), TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<AgentCallException>(() => Invoke(server, new(action, Property: property, Limit: limit)));
        Assert.Equal(AgentOutcome.Rejected, failure.Outcome);
        Assert.DoesNotContain("private-index", failure.Message);
        Assert.Equal("Inactive", target.Collector.GetState().Status);
    }

    [Fact]
    public async Task FailedInstallationDoesNotExposeItsExceptionAndStillGetsStopped()
    {
        const string secret = "private-business-input";
        var target = new FrameworkTarget();
        target.Collector.StartFailure = new InvalidOperationException(secret);
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var options = new AgentServerOptions { PipeName = "binding-errors-" + Guid.NewGuid().ToString("N"), Log = logs.Enqueue };
        await using var server = await AgentServer.StartAsync(target, options, TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<AgentCallException>(() => Invoke(server, new("start")));
        Assert.Equal(AgentOutcome.Failed, failure.Outcome);
        Assert.DoesNotContain(secret, failure.Message);
        await server.DisposeAsync();
        Assert.Equal("Inactive", target.Collector.GetState().Status);
        Assert.DoesNotContain(logs, line => line.Contains(secret, StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    private static AgentServerOptions Options() => new() { PipeName = "binding-errors-" + Guid.NewGuid().ToString("N") };

    private static Task<AgentBindingErrorResult> Invoke(AgentServer server, AgentBindingErrorRequest? request = null)
        => AgentClient.InvokeAsync<AgentBindingErrorResult>(server.Instance, "binding-errors", request ?? new(), 5);

    private sealed class FrameworkTarget : IAgentTarget
    {
        public FrameworkCollector Collector { get; } = new();
        public IAgentBindingErrorCollector BindingErrors => Collector;
        public bool DispatcherAvailable { get; set; } = true;
        public AgentCapabilities Capabilities { get; } = new("DiagnosticFixture", "1.0", "1.0", ["binding-errors"]);
        public string? MainWindowTitle => null;

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => DispatcherAvailable ? Task.FromResult(operation()) : Task.FromException<T>(new InvalidOperationException("Dispatcher stopped"));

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
        public Exception? StartFailure { get; set; }
        public AgentBindingErrorState GetState() => new(_active ? "Active" : "Inactive", "Fixture", "Fixture");
        public void Start()
        {
            _active = true;
            if (StartFailure is { } error) throw error;
        }
        public void Stop() => _active = false;
    }
}
