using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 客户端/服务端执行状态判定：核心约束是「请求一旦开始发送，没收到可信最终响应就必须保守返回
/// OutcomeUnknown；只有服务端明确确认未执行才允许 NotExecuted/Canceled/Expired」。
/// 用脚本化管道服务端确定性模拟 Started 丢失、部分请求、最终响应丢失等场景。
/// </summary>
public sealed class AgentClientLifecycleTests
{
    [Fact]
    public async Task Client_ServerExecutedButStartedNeverRead_ReturnsOutcomeUnknown()
    {
        var executions = new int[1];
        await using var server = ScriptedServer.Start(async (reader, writer, pipe) =>
        {
            var request = await ReadRequestAsync(reader);
            Interlocked.Increment(ref executions[0]);
            // 已执行，但不发 Started、不发最终响应，直接断开。
            await pipe.DisposeAsync();
        });

        var ex = await Assert.ThrowsAsync<AgentCallException>(() => InvokeAsync(server, 1));
        Assert.Equal(AgentOutcome.OutcomeUnknown, ex.Outcome);
        Assert.Equal(1, Volatile.Read(ref executions[0]));
    }

    [Fact]
    public async Task Client_StartedThenConnectionLost_ReturnsOutcomeUnknown()
    {
        await using var server = ScriptedServer.Start(async (reader, writer, pipe) =>
        {
            var request = await ReadRequestAsync(reader);
            await WriteResponseAsync(writer, request.Id, AgentOutcome.Started, ok: true);
            await pipe.DisposeAsync();
        });

        var ex = await Assert.ThrowsAsync<AgentCallException>(() => InvokeAsync(server, 1));
        Assert.Equal(AgentOutcome.OutcomeUnknown, ex.Outcome);
    }

    [Fact]
    public async Task Client_PartialRequestThenConnectionLost_ReturnsOutcomeUnknown()
    {
        await using var server = ScriptedServer.Start(async (reader, writer, pipe) =>
        {
            // 只读一小段就断开，模拟请求只发送了一部分。
            var buffer = new byte[8];
            await pipe.ReadExactlyAsync(buffer, TestContext.Current.CancellationToken);
            await pipe.DisposeAsync();
        });

        var ex = await Assert.ThrowsAsync<AgentCallException>(() => InvokeAsync(server, 1));
        Assert.Equal(AgentOutcome.OutcomeUnknown, ex.Outcome);
    }

    [Fact]
    public async Task Client_CancelBeforeRequestWritten_ReturnsCanceled()
    {
        // 请求尚未发送：取消在 gate/连接之前发生，不需要可连接的 Agent。
        var instance = ScriptedServer.CreateInstance("not-connected-" + Guid.NewGuid().ToString("N"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ex = await Assert.ThrowsAsync<AgentCallException>(
            () => AgentClient.InvokeAsync<AgentActionResult>(
                instance, AgentProtocol.MethodAction,
                new AgentActionRequest(1, "invoke", null, 0, null, null),
                1, cts.Token));
        Assert.Equal(AgentOutcome.Canceled, ex.Outcome);
    }

    [Fact]
    public async Task Client_StartedThenExplicitNotExecuted_TrustsServerConfirmation()
    {
        await using var server = ScriptedServer.Start(async (reader, writer, pipe) =>
        {
            var request = await ReadRequestAsync(reader);
            await WriteResponseAsync(writer, request.Id, AgentOutcome.Started, ok: true);
            await WriteResponseAsync(writer, request.Id, AgentOutcome.NotExecuted, ok: false, "确认未执行");
        });

        var ex = await Assert.ThrowsAsync<AgentCallException>(() => InvokeAsync(server, 1));
        Assert.Equal(AgentOutcome.NotExecuted, ex.Outcome);
    }

    [Fact]
    public async Task Client_RequestWrittenButNoResponse_ReturnsOutcomeUnknown()
    {
        await using var server = ScriptedServer.Start(async (reader, writer, pipe) =>
        {
            await ReadRequestAsync(reader);
            await Task.Delay(5000);
            await pipe.DisposeAsync();
        });

        var ex = await Assert.ThrowsAsync<AgentCallException>(() => InvokeAsync(server, 1));
        Assert.Equal(AgentOutcome.OutcomeUnknown, ex.Outcome);
    }

    [Fact]
    public async Task Client_StartedThenFinalResponseLost_ReturnsOutcomeUnknown()
    {
        await using var server = ScriptedServer.Start(async (reader, writer, pipe) =>
        {
            var request = await ReadRequestAsync(reader);
            await WriteResponseAsync(writer, request.Id, AgentOutcome.Started, ok: true);
            await Task.Delay(5000); // 最终响应永远不到
            await pipe.DisposeAsync();
        });

        var ex = await Assert.ThrowsAsync<AgentCallException>(() => InvokeAsync(server, 1));
        Assert.Equal(AgentOutcome.OutcomeUnknown, ex.Outcome);
    }

    [Fact]
    public async Task Client_ServerExecutesAndReturnsFinal_Succeeds()
    {
        await using var server = ScriptedServer.Start(async (reader, writer, pipe) =>
        {
            var request = await ReadRequestAsync(reader);
            await WriteResponseAsync(writer, request.Id, AgentOutcome.Started, ok: true);
            await WriteResponseAsync(
                writer, request.Id, AgentOutcome.Completed, ok: true,
                result: AgentJson.ToElement(new AgentActionResult("ok", "test", null, AgentOutcome.Completed)));
        });

        var result = await InvokeAsync(server, 1);
        Assert.Equal(AgentOutcome.Completed, result.Outcome);
    }

    [Fact]
    public async Task Client_DifferentInstanceDuringHandshake_DoesNotSendAction()
    {
        string? submitted = null;
        await using var server = ScriptedServer.Start(async (reader, writer, _) =>
        {
            submitted = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (submitted is not null)
            {
                var request = AgentJson.Deserialize<AgentWireRequest>(submitted);
                await WriteResponseAsync(writer, request.Id, AgentOutcome.Completed, true,
                    result: AgentJson.ToElement(new AgentActionResult("executed", "test", null)));
            }
        }, instance => instance with { InstanceId = Guid.NewGuid().ToString("N") });

        var ex = await Assert.ThrowsAsync<AgentCallException>(() => InvokeAsync(server, 3));
        Assert.Equal(AgentOutcome.NotExecuted, ex.Outcome);
        Assert.Null(submitted);
    }

    [Theory]
    [InlineData("wrong-id")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Client_FinalResponseWithoutMatchingId_CannotConfirmExecution(string? responseId)
    {
        await using var server = ScriptedServer.Start(async (reader, writer, _) =>
        {
            await ReadRequestAsync(reader);
            await WriteResponseAsync(writer, responseId, AgentOutcome.NotExecuted, false, "not executed");
        });

        var ex = await Assert.ThrowsAsync<AgentCallException>(() => InvokeAsync(server, 3));
        Assert.Equal(AgentOutcome.OutcomeUnknown, ex.Outcome);
        Assert.NotNull(ex.RequestId);
    }

    [Fact]
    public async Task Client_GateCache_DoesNotGrowUnbounded()
    {
        // 取消发生在 gate 等待阶段：每次都会创建/进入 gate，但很快释放；缓存必须有界。
        for (var i = 0; i < 900; i++)
        {
            var instance = ScriptedServer.CreateInstance("unused-" + Guid.NewGuid().ToString("N"));
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAsync<AgentCallException>(() => AgentClient.InvokeAsync<AgentActionResult>(
                instance, AgentProtocol.MethodAction,
                new AgentActionRequest(1, "invoke", null, 0, null, null),
                1, cts.Token));
        }

        Assert.True(AgentClient.GateCount <= 520, $"GateCount={AgentClient.GateCount}");
    }

    private static Task<AgentActionResult> InvokeAsync(ScriptedServer server, int timeoutSeconds)
        => AgentClient.InvokeAsync<AgentActionResult>(
            server.Instance, AgentProtocol.MethodAction,
            new AgentActionRequest(1, "invoke", null, 0, null, null),
            timeoutSeconds, TestContext.Current.CancellationToken);

    private static async Task<AgentWireRequest> ReadRequestAsync(StreamReader reader)
    {
        var line = await reader.ReadLineAsync();
        Assert.False(string.IsNullOrEmpty(line), "脚本服务端未读到请求");
        return AgentJson.Deserialize<AgentWireRequest>(line!);
    }

    private static async Task WriteResponseAsync(
        StreamWriter writer, string? id, AgentOutcome status, bool ok, string? error = null,
        System.Text.Json.JsonElement? result = null)
    {
        await writer.WriteLineAsync(AgentJson.Serialize(new AgentWireResponse(id, ok, status, result, error)));
        await writer.FlushAsync();
    }

    private sealed class ScriptedServer : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly Task _task;

        private ScriptedServer(NamedPipeServerStream pipe, Task task, AgentInstance instance)
        {
            _pipe = pipe;
            _task = task;
            Instance = instance;
        }

        public AgentInstance Instance { get; }

        public static AgentInstance CreateInstance(string pipeName)
        {
            var token = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
            return new AgentInstance
            {
                Schema = AgentProtocol.InstanceSchema,
                InstanceId = Guid.NewGuid().ToString("N"),
                Pid = Environment.ProcessId,
                ProcessName = "Test",
                ProcessStartedUtc = DateTimeOffset.UtcNow,
                PipeName = pipeName,
                Token = token,
                Framework = "Test",
                FrameworkVersion = "1.0",
                AgentVersion = "1.0",
                Capabilities = ["test"],
            };
        }

        public static ScriptedServer Start(Func<StreamReader, StreamWriter, Stream, Task> script,
            Func<AgentInstance, AgentInstance>? responseInstance = null)
        {
            var pipeName = "sharpsight-test-" + Guid.NewGuid().ToString("N");
            var instance = CreateInstance(pipeName);

            var pipe = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var task = Task.Run(async () =>
            {
                await pipe.WaitForConnectionAsync();
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
                var hello = await reader.ReadLineAsync();
                Assert.False(string.IsNullOrEmpty(hello), "脚本服务端未读到握手");
                await writer.WriteLineAsync(AgentJson.Serialize(new AgentHelloResult(true, null, responseInstance?.Invoke(instance) ?? instance)));
                await writer.FlushAsync();
                await script(reader, writer, pipe);
            });
            return new ScriptedServer(pipe, task, instance);
        }

        public async ValueTask DisposeAsync()
        {
            try { await _task.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) { }
            try { await _pipe.DisposeAsync(); }
            catch (Exception) { }
        }
    }
}
