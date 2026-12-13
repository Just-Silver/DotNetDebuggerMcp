using System.IO.Pipes;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// MethodAction 的执行阶段口径：Core 把绝对截止与请求取消令牌交给目标；框架检查点只在进入应用回调前
/// 复核（命中时确认未进入 Execute），进入应用代码后超时/取消不能宣称未执行。
/// </summary>
public sealed class ActionCheckpointIpcTests
{
    [Fact]
    public void 旧目标在进入动作前获得取消与截止复核()
    {
        var target = new LegacyTarget();
        var request = new AgentActionRequest(1, "invoke", null, 0, null, null);

        var expired = Assert.Throws<AgentOperationException>(() =>
            ((IAgentTarget)target).Action(request, DateTime.UtcNow.AddSeconds(-1), CancellationToken.None));
        Assert.Equal(AgentOutcome.NotExecuted, expired.Outcome);
        Assert.Contains("未执行", expired.Message);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var canceledError = Assert.Throws<AgentOperationException>(() =>
            ((IAgentTarget)target).Action(request, DateTime.UtcNow.AddSeconds(30), canceled.Token));
        Assert.Equal(AgentOutcome.NotExecuted, canceledError.Outcome);
        Assert.Equal(0, target.Invocations);

        var ok = ((IAgentTarget)target).Action(request, DateTime.UtcNow.AddSeconds(30), CancellationToken.None);
        Assert.Equal(AgentOutcome.Completed, ok.Outcome);
        Assert.Equal(1, target.Invocations);
    }

    [Fact]
    public async Task 动作分派把绝对截止与请求取消令牌交给目标()
    {
        var target = new RecordingTarget();
        await using var fixture = await Fixture.StartAsync(target);
        var deadline = DateTime.UtcNow.AddSeconds(20);

        var result = await AgentClient.InvokeUntilAsync<AgentActionResult>(fixture.Server.Instance,
            AgentProtocol.MethodAction, new AgentActionRequest(1, "invoke", null, 0, null, null), deadline,
            TestContext.Current.CancellationToken);

        Assert.Equal(AgentOutcome.Completed, result.Outcome);
        Assert.Equal(deadline, target.LastDeadline);
        Assert.True(target.LastTokenCanBeCanceled);
        Assert.Equal(1, target.Invocations);
    }

    [Fact]
    public async Task CanExecute后超过截止的动作在Execute前中止并获得可信任未执行()
    {
        var target = new RecordingTarget();
        await using var fixture = await Fixture.StartAsync(target);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        target.ActionBody = (deadline, cancellationToken) =>
        {
            // 模拟框架在进入 CanExecute 前的检查点与应用回调；回调返回后、Execute 前再次复核。
            AgentActionCheckpoint.ThrowIfExpired(deadline, cancellationToken, "BeforeCanExecute");
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            AgentActionCheckpoint.ThrowIfExpired(deadline, cancellationToken, "AfterCanExecute");
            target.Executed = true;
            return new AgentActionResult("executed", "test", null, AgentOutcome.Dispatched);
        };
        var ct = TestContext.Current.CancellationToken;

        try
        {
            var final = await fixture.SendActionOverOpenPipeAsync(
                new AgentActionRequest(1, "command", null, 0, null, null), TimeSpan.FromSeconds(1),
                async () =>
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    await Task.Delay(1200, ct);   // CanExecute 模拟回调期间越过绝对截止
                    release.Set();
                }, ct);

            Assert.False(final.Ok);
            Assert.Equal(AgentOutcome.NotExecuted, final.Status);
            Assert.Contains("已确认未执行", final.Error);
            Assert.False(target.Executed);
        }
        finally
        {
            release.Set();
        }
    }

    private sealed class Fixture(AgentServer server, string directory) : IAsyncDisposable
    {
        public AgentServer Server { get; } = server;

        public static async Task<Fixture> StartAsync(IAgentTarget target)
        {
            var directory = Path.Combine(Path.GetTempPath(), "phase08-action-" + Guid.NewGuid().ToString("N"));
            var server = await AgentServer.StartAsync(target, new()
            {
                DiscoveryDirectory = directory,
                PipeName = "phase08-action-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            return new(server, directory);
        }

        /// <summary>读取 Started 后交给调用方触发阶段条件，再读取最终响应（不要求客户端在截止前等待）。</summary>
        public async Task<AgentWireResponse> SendActionOverOpenPipeAsync(AgentActionRequest request,
            TimeSpan deadline, Func<Task> afterStarted, CancellationToken ct)
        {
            await using var pipe = new NamedPipeClientStream(".", Server.Instance.PipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000, ct);
            using var reader = new StreamReader(pipe);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true };
            await writer.WriteLineAsync(AgentJson.Serialize(new AgentHello(Server.Instance.Token, AgentProtocol.Version)));
            Assert.True(AgentJson.Deserialize<AgentHelloResult>(await ReadLine()).Ok);
            var wire = new AgentWireRequest(Guid.NewGuid().ToString("N"), AgentProtocol.MethodAction,
                AgentJson.ToElement(request), DateTime.UtcNow.Add(deadline).Ticks);
            await writer.WriteLineAsync(AgentJson.Serialize(wire));
            var started = AgentJson.Deserialize<AgentWireResponse>(await ReadLine());
            Assert.Equal(AgentOutcome.Started, started.Status);

            await afterStarted();
            return AgentJson.Deserialize<AgentWireResponse>(await ReadLine());

            async Task<string> ReadLine()
                => Assert.IsType<string>(await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct));
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class RecordingTarget : IAgentTarget
    {
        public Func<DateTime, CancellationToken, AgentActionResult>? ActionBody { get; set; }
        public DateTime LastDeadline { get; private set; }
        public bool LastTokenCanBeCanceled { get; private set; }
        public int Invocations { get; private set; }
        public bool Executed { get; set; }

        public AgentCapabilities Capabilities { get; } = new("ActionFixture", "1", "1", ["action"]);

        public string? MainWindowTitle => "ActionFixture";

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(operation());
        }

        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();

        public AgentActionResult Action(AgentActionRequest request, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            Invocations++;
            LastDeadline = deadlineUtc;
            LastTokenCanBeCanceled = cancellationToken.CanBeCanceled;
            return ActionBody?.Invoke(deadlineUtc, cancellationToken)
                   ?? new AgentActionResult("done", "test", null, AgentOutcome.Completed);
        }

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();

        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();

        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();

        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }

    private sealed class LegacyTarget : IAgentTarget
    {
        public int Invocations { get; private set; }

        public AgentCapabilities Capabilities { get; } = new("ActionFixture", "1", "1", ["action"]);

        public string? MainWindowTitle => "ActionFixture";

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentActionResult Action(AgentActionRequest request)
        {
            Invocations++;
            return new AgentActionResult("done", "test", null, AgentOutcome.Completed);
        }

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();

        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();

        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();

        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }
}
