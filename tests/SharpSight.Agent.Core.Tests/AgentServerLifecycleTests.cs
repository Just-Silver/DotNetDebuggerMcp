using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 服务端执行状态：Started 之后取消/失败必须返回 OutcomeUnknown/Failed（不得暗示未执行）；
/// 只有执行前能确认未执行时才返回 NotExecuted/Expired/Canceled。
/// </summary>
public sealed class AgentServerLifecycleTests
{
    [Fact]
    public async Task Server_RejectsLegacyInteractionProtocolBeforeAcceptingRequests()
    {
        var dir = NewDir();
        try
        {
            await using var server = await AgentServer.StartAsync(new ControlledTarget(), new AgentServerOptions
            {
                DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var ct = timeout.Token;
            await using var pipe = new NamedPipeClientStream(".", server.Instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(ct);
            var hello = AgentJson.Serialize(new AgentHello(server.Instance.Token, 2)) + "\n";
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(hello), ct);
            var reader = new BoundedLineReader(pipe);
            var response = AgentJson.Deserialize<AgentHelloResult>((await reader.ReadLineAsync(64 * 1024, ct))!);

            Assert.False(response.Ok);
            Assert.Contains("协议版本不匹配", response.Error);
            Assert.Null(await reader.ReadLineAsync(64 * 1024, ct));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_CancelAfterStarted_ReturnsOutcomeUnknown()
    {
        var dir = NewDir();
        var target = new ControlledTarget { Block = true };
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions { DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N") }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var id = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(id, deadlineSeconds: 60));
            await client.ReadAsync(); // Started

            var cancel = CancelRequest(id);
            await client.SendAsync(cancel);

            var responses = new[] { await client.ReadAsync(), await client.ReadAsync() };
            Assert.Equal(AgentOutcome.Completed, Assert.Single(responses, r => r.Id == cancel.Id).Status);
            var final = Assert.Single(responses, r => r.Id == id);
            Assert.Equal(id, final.Id);
            Assert.Equal(AgentOutcome.OutcomeUnknown, final.Status);
            Assert.Contains("已开始执行", final.Error);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_FailureAfterStarted_ReturnsFailedAndWarnsSideEffects()
    {
        var dir = NewDir();
        var target = new ControlledTarget { Failure = new InvalidOperationException("boom") };
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions { DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N") }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var id = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(id, deadlineSeconds: 60));
            await client.ReadAsync(); // Started

            var final = await client.ReadAsync();
            Assert.Equal(AgentOutcome.Failed, final.Status);
            Assert.Contains("可能已产生", final.Error);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_NotExecutedBeforeStart_ReturnsNotExecuted()
    {
        var dir = NewDir();
        var target = new ControlledTarget { PreExecution = new AgentOperationException(AgentOutcome.NotExecuted, "确认未执行") };
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions { DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N") }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var id = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(id, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            var final = await client.ReadAsync();
            Assert.Equal(AgentOutcome.NotExecuted, final.Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_ReplayedCompletedRequestId_IsRejectedWithoutReexecution()
    {
        var dir = NewDir();
        var target = new ControlledTarget();
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions { DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N") }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var id = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(id, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            var completed = await client.ReadAsync();
            Assert.Equal(AgentOutcome.Completed, completed.Status);

            await client.SendAsync(Request(id, deadlineSeconds: 60));
            var replay = await client.ReadAsync();

            Assert.Equal(id, replay.Id);
            Assert.Equal(AgentOutcome.Rejected, replay.Status);
            Assert.Contains("已完成", replay.Error);
            Assert.Equal(1, target.Executions);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_CompletedRequestIdMemory_IsBoundedPerConnection()
    {
        var dir = NewDir();
        var target = new ControlledTarget();
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
                MaxRememberedRequestIds = 1,
            }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var a = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(a, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            Assert.Equal(AgentOutcome.Completed, (await client.ReadAsync()).Status);

            var b = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(b, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            Assert.Equal(AgentOutcome.Completed, (await client.ReadAsync()).Status);

            // B 仍在有界窗口内，重放必须拒绝。
            await client.SendAsync(Request(b, deadlineSeconds: 60));
            Assert.Equal(AgentOutcome.Rejected, (await client.ReadAsync()).Status);

            // A 已被有界窗口淘汰；协议只承诺有界去重，不承诺跨连接 exactly once。
            await client.SendAsync(Request(a, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            Assert.Equal(AgentOutcome.Completed, (await client.ReadAsync()).Status);

            Assert.Equal(3, target.Executions);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_CompletedRequestIdIsNotDeduplicatedAcrossConnections()
    {
        var dir = NewDir();
        var target = new ControlledTarget();
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);

            var id = Guid.NewGuid().ToString("N");
            await using (var first = await RawClient.ConnectAsync(server.Instance))
            {
                await first.SendAsync(Request(id, deadlineSeconds: 60));
                await first.ReadAsync(); // Started
                Assert.Equal(AgentOutcome.Completed, (await first.ReadAsync()).Status);
            }

            await using (var second = await RawClient.ConnectAsync(server.Instance))
            {
                await second.SendAsync(Request(id, deadlineSeconds: 60));
                await second.ReadAsync(); // Started
                Assert.Equal(AgentOutcome.Completed, (await second.ReadAsync()).Status);
            }

            Assert.Equal(2, target.Executions);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_DuplicateRequestId_IsRejected()
    {
        var dir = NewDir();
        var target = new ControlledTarget { Block = true };
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions { DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N") }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var id = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(id, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            await client.SendAsync(Request(id, deadlineSeconds: 60));

            var duplicate = await client.ReadAsync();
            Assert.Equal(id, duplicate.Id);
            Assert.Equal(AgentOutcome.Rejected, duplicate.Status);
            Assert.Contains("重复", duplicate.Error);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_InvalidDeadlineTicks_IsRejectedWithoutClosingConnection()
    {
        var dir = NewDir();
        try
        {
            await using var server = await AgentServer.StartAsync(new ControlledTarget(), new AgentServerOptions { DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N") }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var id = Guid.NewGuid().ToString("N");
            await client.SendAsync(new AgentWireRequest(id, AgentProtocol.MethodAction, AgentJson.ToElement(ActionRequest()), long.MaxValue));
            var rejected = await client.ReadAsync();
            Assert.Equal(AgentOutcome.Rejected, rejected.Status);
            Assert.Contains("截止时间", rejected.Error);

            // 连接仍然可用：发一个正常请求应能完成。
            var okId = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(okId, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            var ok = await client.ReadAsync();
            Assert.Equal(AgentOutcome.Completed, ok.Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_QueueFull_RejectsInsteadOfBlockingReader()
    {
        var dir = NewDir();
        var target = new ControlledTarget { Block = true };
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
                MaxPendingRequests = 1,
            }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var a = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(a, deadlineSeconds: 60));
            await client.ReadAsync(); // A Started（worker 阻塞）

            var b = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(b, deadlineSeconds: 60)); // 占满队列

            var c = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(c, deadlineSeconds: 60)); // 超限，应立即拒绝
            var rejected = await client.ReadAsync();
            Assert.Equal(c, rejected.Id);
            Assert.Equal(AgentOutcome.Rejected, rejected.Status);
            Assert.Contains("队列已满", rejected.Error);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_IdleConnection_IsClosedAfterIdleTimeout()
    {
        var dir = NewDir();
        try
        {
            await using var server = await AgentServer.StartAsync(new ControlledTarget(), new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
                IdleTimeout = TimeSpan.FromMilliseconds(300),
            }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var line = await client.ReadOrNullAsync(TimeSpan.FromSeconds(5));
            Assert.Null(line);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_RequestIdLongerThanLimit_IsRejectedWithoutEchoAndConnectionSurvives()
    {
        var dir = NewDir();
        try
        {
            await using var server = await AgentServer.StartAsync(new ControlledTarget(), new AgentServerOptions
            {
                DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            var oversized = new string('x', 200_000);
            await client.SendAsync(Request(oversized, deadlineSeconds: 60));
            var rejected = await client.ReadAsync();

            Assert.Null(rejected.Id);
            Assert.Equal(AgentOutcome.Rejected, rejected.Status);
            Assert.Contains("上限", rejected.Error);

            var id = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(id, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            Assert.Equal(AgentOutcome.Completed, (await client.ReadAsync()).Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_CancelRacingWithCompletion_KeepsConnectionUsable()
    {
        var dir = NewDir();
        try
        {
            await using var server = await AgentServer.StartAsync(new ControlledTarget(), new AgentServerOptions
            {
                DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            await using var client = await RawClient.ConnectAsync(server.Instance);

            for (var i = 0; i < 20; i++)
            {
                var id = Guid.NewGuid().ToString("N");
                await client.SendAsync(Request(id, deadlineSeconds: 60));
                // 取消与完成可能同时发生：无论落在哪个窗口，连接都必须继续可用。
                var cancel = CancelRequest(id);
                await client.SendAsync(cancel);

                AgentWireResponse? final = null, acknowledgement = null;
                while (final is null || acknowledgement is null)
                {
                    var response = await client.ReadAsync();
                    if (response.Id == cancel.Id) acknowledgement = response;
                    else
                    {
                        Assert.Equal(id, response.Id);
                        if (response.Status != AgentOutcome.Started) final = response;
                    }
                }
                Assert.True(acknowledgement.Status is AgentOutcome.Completed or AgentOutcome.Rejected);
                Assert.True(
                    final.Status is AgentOutcome.Completed or AgentOutcome.OutcomeUnknown or AgentOutcome.NotExecuted,
                    final.Status.ToString());
            }

            var okId = Guid.NewGuid().ToString("N");
            await client.SendAsync(Request(okId, deadlineSeconds: 60));
            await client.ReadAsync(); // Started
            Assert.Equal(AgentOutcome.Completed, (await client.ReadAsync()).Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Server_RefreshAfterDispose_DoesNotResurrectDiscoveryRecord()
    {
        var dir = NewDir();
        try
        {
            var server = await AgentServer.StartAsync(new ControlledTarget(), new AgentServerOptions
            {
                DiscoveryDirectory = dir, PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            var writers = Enumerable.Range(0, 4)
                .Select(_ => Task.Run(() =>
                {
                    for (var i = 0; i < 100; i++) server.RefreshMainWindowTitle("late-" + i);
                }))
                .ToArray();

            await server.DisposeAsync();
            await Task.WhenAll(writers);

            server.RefreshMainWindowTitle("after-dispose");
            Assert.Empty(AgentDiscovery.Enumerate(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static AgentWireRequest Request(string id, int deadlineSeconds)
        => new(id, AgentProtocol.MethodAction, AgentJson.ToElement(ActionRequest()), DateTime.UtcNow.AddSeconds(deadlineSeconds).Ticks);

    private static AgentWireRequest CancelRequest(string id)
        => new(Guid.NewGuid().ToString("N"), AgentProtocol.MethodCancel,
            AgentJson.ToElement(new { id }), DateTime.UtcNow.AddMinutes(1).Ticks);

    private static AgentActionRequest ActionRequest()
        => new(1, "invoke", null, 0, null, null);

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sharpsight-server-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class ControlledTarget : IAgentTarget
    {
        public bool Block { get; init; }
        public Exception? Failure { get; init; }
        public AgentOperationException? PreExecution { get; init; }
        public int Executions { get; private set; }

        public AgentCapabilities Capabilities { get; } = new("Test", "1.0", "1.0", ["test"]);
        public string? MainWindowTitle => "Test";

        public async Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            if (PreExecution is not null) throw PreExecution;
            if (Block) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Failure is not null) throw Failure;
            return operation();
        }

        public AgentFindResult Find(AgentFindRequest request)
            => new(1, "Test", 1, false,
            [
                new AgentNode(1, "Window", null, null, null, null, null, true, true, false, false, null, null, null, null),
            ]);

        public AgentActionResult Action(AgentActionRequest request)
        {
            Executions++;
            return new("done", "test", null, AgentOutcome.Completed);
        }

        public AgentInputResult Input(AgentInputRequest request) => new("done", false, null, null, AgentOutcome.Completed);
        public AgentGetResult Get(AgentGetRequest request) => new("value", null, AgentOutcome.Completed);
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => new("", 1, 1, 1, null, AgentOutcome.Completed);
    }

    private sealed class RawClient : IAsyncDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;

        private RawClient(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        }

        public static async Task<RawClient> ConnectAsync(AgentInstance instance)
        {
            var pipe = new NamedPipeClientStream(".", instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(3000);
            var client = new RawClient(pipe);
            await client._writer.WriteLineAsync(AgentJson.Serialize(new AgentHello(instance.Token, AgentProtocol.Version)));
            await client._writer.FlushAsync();
            var helloLine = await client._reader.ReadLineAsync();
            Assert.False(string.IsNullOrEmpty(helloLine), "未收到握手响应");
            var hello = AgentJson.Deserialize<AgentHelloResult>(helloLine!);
            Assert.True(hello.Ok, hello.Error);
            return client;
        }

        public async Task SendAsync(AgentWireRequest request)
        {
            await _writer.WriteLineAsync(AgentJson.Serialize(request));
            await _writer.FlushAsync();
        }

        public async Task<string?> ReadOrNullAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            try { return await _reader.ReadLineAsync(cts.Token); }
            catch (OperationCanceledException) { return "（读取超时）"; }
        }

        public async Task<AgentWireResponse> ReadAsync(int timeoutMs = 5000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            var line = await _reader.ReadLineAsync(cts.Token);
            Assert.False(string.IsNullOrEmpty(line), "等待服务端响应超时");
            return AgentJson.Deserialize<AgentWireResponse>(line!);
        }

        public async ValueTask DisposeAsync()
        {
            try { await _pipe.DisposeAsync(); }
            catch (Exception) { }
        }
    }
}
