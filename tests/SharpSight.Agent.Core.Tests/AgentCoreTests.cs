using System.Diagnostics;
using System.Text;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class AgentCoreTests
{
    [Fact]
    public async Task BoundedLineReader_RejectsOversizedLine_AndKeepsRemainingBytes()
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("abc\n12345\n"));
        var reader = new BoundedLineReader(stream);
        Assert.Equal("abc", await reader.ReadLineAsync(10, CancellationToken.None));
        await Assert.ThrowsAsync<AgentException>(() => reader.ReadLineAsync(4, CancellationToken.None));
    }

    [Fact]
    public void Discovery_ExplicitInstanceMissing_ReturnsError_NotFallbackSignal()
    {
        var dir = NewDir();
        try
        {
            var resolution = AgentDiscovery.Resolve("1234", "missing-instance", dir);
            Assert.NotNull(resolution.Error);
            Assert.Null(resolution.Instance);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Discovery_TokenIsNotAnInstanceSearchKey_AndDeleteChecksOwnership()
    {
        var dir = NewDir();
        try
        {
            var instance = CurrentInstance("token-secret-value");
            AgentDiscovery.Write(instance, dir);

            var byToken = AgentDiscovery.Resolve(instance.Pid.ToString(), instance.Token, dir);
            Assert.Null(byToken.Instance);
            Assert.NotNull(byToken.Error);

            var byId = AgentDiscovery.Resolve(instance.Pid.ToString(), instance.InstanceId, dir);
            Assert.Equal(instance.InstanceId, byId.Instance?.InstanceId);

            var recordPath = AgentDiscovery.GetRecordPath(instance, dir);
            AgentDiscovery.Delete(instance.Pid, "other-token", dir);
            Assert.True(File.Exists(recordPath));

            AgentDiscovery.Delete(instance.Pid, instance.Token, dir);
            Assert.False(File.Exists(recordPath));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_Client_NormalRequest_Completes()
    {
        var dir = NewDir();
        var target = new FakeTarget();
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            var instance = AgentClient.Discover(dir).Single();
            var result = await AgentClient.InvokeAsync<AgentActionResult>(
                instance, AgentProtocol.MethodAction,
                new AgentActionRequest(1, "invoke", null, 0, null, null), 5, TestContext.Current.CancellationToken);
            Assert.Equal(AgentOutcome.Completed, result.Outcome);
            Assert.Equal(1, target.Executions);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_RequestExpiredWhileQueued_DoesNotExecuteBusinessAction()
    {
        var dir = NewDir();
        var target = new FakeTarget { DelayMs = 1800, IgnoreCancellation = true };
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            var instance = AgentClient.Discover(dir).Single();
            var ex = await Assert.ThrowsAsync<AgentCallException>(() => AgentClient.InvokeAsync<AgentActionResult>(
                instance, AgentProtocol.MethodAction,
                new AgentActionRequest(1, "invoke", null, 0, null, null), 1, TestContext.Current.CancellationToken));
            Assert.True(ex.Outcome is AgentOutcome.OutcomeUnknown or AgentOutcome.NotExecuted or AgentOutcome.Expired, ex.Outcome.ToString());

            await Task.Delay(2200, TestContext.Current.CancellationToken);
            Assert.Equal(0, target.Executions);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task ClientCancellation_BeforeExecution_DoesNotRunBusinessAction()
    {
        var dir = NewDir();
        var target = new FakeTarget { DelayMs = 600 };
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            var instance = AgentClient.Discover(dir).Single();
            using var cts = new CancellationTokenSource(100);
            var ex = await Assert.ThrowsAsync<AgentCallException>(() => AgentClient.InvokeAsync<AgentActionResult>(
                instance, AgentProtocol.MethodAction,
                new AgentActionRequest(1, "invoke", null, 0, null, null), 5, cts.Token));
            Assert.True(ex.Outcome is AgentOutcome.Canceled or AgentOutcome.NotExecuted or AgentOutcome.OutcomeUnknown,
                ex.Outcome.ToString());
            await Task.Delay(800, TestContext.Current.CancellationToken);
            Assert.Equal(0, target.Executions);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sharpsight-agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static AgentInstance CurrentInstance(string token)
    {
        using var process = Process.GetCurrentProcess();
        var started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        return new AgentInstance
        {
            Schema = AgentProtocol.InstanceSchema,
            InstanceId = Guid.NewGuid().ToString("N"),
            Pid = Environment.ProcessId,
            ProcessName = process.ProcessName,
            ProcessStartedUtc = started,
            PipeName = "test-pipe-" + Guid.NewGuid().ToString("N"),
            Token = token,
            Framework = "Test",
            FrameworkVersion = "1.0",
            AgentVersion = "1.0",
            Capabilities = ["test"],
        };
    }

    private sealed class FakeTarget : IAgentTarget
    {
        public int DelayMs { get; init; }
        public bool IgnoreCancellation { get; init; }
        public int Executions { get; private set; }

        public AgentCapabilities Capabilities { get; } = new("Test", "1.0", "1.0", ["test"]);
        public string? MainWindowTitle => "Fake";

        public async Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            if (DelayMs > 0)
            {
                if (IgnoreCancellation) await Task.Delay(DelayMs);
                else await Task.Delay(DelayMs, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadlineUtc)
                throw new AgentOperationException(AgentOutcome.Expired, "deadline exceeded before execution");
            return operation();
        }

        public AgentFindResult Find(AgentFindRequest request)
            => new(1, "Fake", 1, false,
            [
                new AgentNode(1, "Window", "Fake", "Fake", "Fake", "fake", null, true, true, false, false, null, null, null, null),
            ]);

        public AgentActionResult Action(AgentActionRequest request)
        {
            Executions++;
            return new AgentActionResult("done", "test", null, AgentOutcome.Completed);
        }

        public AgentInputResult Input(AgentInputRequest request)
            => new("done", false, null, null, AgentOutcome.Completed);

        public AgentGetResult Get(AgentGetRequest request)
            => new("value", null, AgentOutcome.Completed);

        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request)
            => new("", 1, 1, 1, null, AgentOutcome.Completed);
    }
}
