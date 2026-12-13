using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// P2-01：dataContextPath 显式 CLR 探测的真实行为——默认不探测、真实公开 getter/索引器的副作用、
/// 异常只回状态与类型、读取经 RunOnUiAsync 在派发线程执行（不切线程池）、
/// 执行中超时/取消只放弃等待且不可强制中断已开始的读取。
/// </summary>
public sealed class ActiveClrPathBehaviorTests
{
    // ===== 默认关闭 =====

    [Fact]
    public async Task InspectWithoutDataContextPathBuildsNoProbeAndReadsNoBusinessGetter()
    {
        await using var fixture = await StartAsync();
        var model = fixture.Target.Model;

        var result = await fixture.InspectAsync(new AgentBindingRequest(7, "Text"));

        Assert.Null(result.DataContextProbe);
        Assert.Equal(0, model.NameReads);
        Assert.Equal(0, model.ProfileReads);
        Assert.Equal(0, model.AccessTokenReads);

        // 协议缺字段时 record 默认值生效：调用方不带 dataContextPath 不会意外打开探测。
        var parsed = AgentJson.Deserialize<AgentBindingRequest>("{\"nodeId\":7,\"property\":\"Text\"}");
        Assert.Null(parsed.DataContextPath);
    }

    // ===== 副作用：真实公开 getter/索引器逐段执行 =====

    [Fact]
    public async Task ExplicitPathReadsEachPublicSegmentExactlyOnceThroughIpc()
    {
        await using var fixture = await StartAsync();
        var model = fixture.Target.Model;

        var name = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: "Name"));
        Assert.Equal("Read", name.DataContextProbe!.State);
        Assert.Equal("Alice", name.DataContextProbe.Value.Value);
        Assert.Equal(1, model.NameReads);

        var nested = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: "Profile.Label"));
        Assert.Equal("nested-label", nested.DataContextProbe!.Value.Value);
        Assert.Equal(1, model.ProfileReads);

        var byKey = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: "ByName[\"first\"]"));
        Assert.Equal("one", byKey.DataContextProbe!.Value.Value);

        var byIndex = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: "Tags[1]"));
        Assert.Equal("beta", byIndex.DataContextProbe!.Value.Value);

        var custom = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: "StringKey[\"k\"]"));
        Assert.Equal("k", custom.DataContextProbe!.Value.Value);
        Assert.Equal(1, model.StringKey.Reads);
    }

    [Fact]
    public async Task FormerSensitiveSegmentReadsNormallyThroughIpc()
    {
        await using var fixture = await StartAsync();
        var model = fixture.Target.Model;

        var result = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: "AccessToken"));

        Assert.Equal("Read", result.DataContextProbe!.State);
        Assert.Equal("never-read", result.DataContextProbe.Value.Value);
        Assert.Equal(1, model.AccessTokenReads);
        Assert.Equal(0, model.ProfileReads);
    }

    // ===== 异常：只回状态与异常类型，不回传消息，请求仍完成 =====

    [Theory]
    [InlineData("Boom", "GetterFailed", "InvalidOperationException", 1)]
    [InlineData("KeyThrower[0]", "KeyNotFound", "KeyNotFoundException", 2)]
    [InlineData("RangeThrower[0]", "IndexOutOfRange", "ArgumentOutOfRangeException", 2)]
    public async Task GetterAndIndexerFailuresReportOnlyStateAndTypeThroughIpc(
        string path, string state, string detail, int segmentIndex)
    {
        await using var fixture = await StartAsync();

        var result = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: path));

        Assert.Equal(state, result.DataContextProbe!.State);
        Assert.Equal(detail, result.DataContextProbe.Detail);
        Assert.Equal(segmentIndex, result.DataContextProbe.SegmentIndex);
        Assert.DoesNotContain("secret-message", AgentJson.Serialize(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Tags[9]", "IndexOutOfRange")]
    [InlineData("ByName[\"missing\"]", "KeyNotFound")]
    [InlineData("Grid[0]", "UnsupportedIndexer")]
    [InlineData("StringKey[0]", "UnsupportedIndexer")]
    [InlineData("Optional.Child", "NullOwner")]
    [InlineData("Profile..Name", "UnsupportedPath")]
    public void ReadFailuresClassifyBoundariesAndUnsupportedShapes(string path, string state)
        => Assert.Equal(state, AgentClrPathReader.Read(new ProbeModel(), path).State);

    [Fact]
    public void OversizedPathIsRejectedAsUnsupportedWithoutTouchingGetters()
    {
        var model = new ProbeModel();

        var observed = AgentClrPathReader.Read(model, new string('x', AgentProtocol.MaxDiagnosticPathChars + 1));

        Assert.Equal("UnsupportedPath", observed.State);
        Assert.Equal(0, model.NameReads);
    }

    // ===== UI 线程：读取经 RunOnUiAsync 派发，不切到 IPC 工作线程/线程池 =====

    [Fact]
    public async Task ProbeReadRunsOnTheDispatchedUiThreadNotTheIpcWorkerThread()
    {
        await using var fixture = await StartAsync();
        var target = fixture.Target;

        var result = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: "Name"));

        Assert.Equal("Read", result.DataContextProbe!.State);
        Assert.Equal(1, Volatile.Read(ref target.RunOnUiCalls));
        Assert.Equal(target.DispatcherThreadId, target.Model.LastReadThread);
        Assert.NotEqual(Volatile.Read(ref target.RunOnUiCallerThread), target.Model.LastReadThread);
    }

    // ===== 超时后的行为：OutcomeUnknown + 已开始的读取不可强制取消 =====

    [Fact]
    public async Task ClientTimeoutDuringProbeReadReportsOutcomeUnknownAndReadStillCompletes()
    {
        await using var fixture = await StartAsync();
        var model = fixture.Target.Model;
        try
        {
            var pending = fixture.InspectAsync(
                new AgentBindingRequest(7, "Text", DataContextPath: "Blocking"), timeoutSeconds: 1);
            await model.BlockingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var timeout = await Assert.ThrowsAsync<AgentCallException>(() => pending);
            Assert.Equal(AgentOutcome.OutcomeUnknown, timeout.Outcome);
            Assert.Contains("结果未知", timeout.Message, StringComparison.Ordinal);
            Assert.Contains("不会自动重试", timeout.Message, StringComparison.Ordinal);

            // 已开始的读取不可强制取消：放开阻塞后 getter 跑完，业务读取照常完成。
            model.ReleaseBlocking();
            await model.BlockingFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var after = await fixture.InspectAsync(new AgentBindingRequest(7, "Text", DataContextPath: "Name"));
            Assert.Equal("Read", after.DataContextProbe!.State);
        }
        finally { model.ReleaseBlocking(); }
    }

    [Fact]
    public async Task CancelAfterStartedReportsOutcomeUnknownAndReadStillCompletes()
    {
        await using var fixture = await StartAsync();
        var model = fixture.Target.Model;
        try
        {
            await using var client = await RawClient.ConnectAsync(fixture.Server.Instance);
            var id = Guid.NewGuid().ToString("N");
            await client.SendAsync(new AgentWireRequest(id, AgentProtocol.MethodBindingInspect,
                AgentJson.ToElement(new AgentBindingRequest(7, "Text", DataContextPath: "Blocking")),
                DateTime.UtcNow.AddSeconds(60).Ticks));
            var started = await client.ReadAsync();
            Assert.Equal(AgentOutcome.Started, started.Status);
            await model.BlockingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var cancelId = Guid.NewGuid().ToString("N");
            await client.SendAsync(new AgentWireRequest(cancelId, AgentProtocol.MethodCancel,
                AgentJson.ToElement(new { id }), DateTime.UtcNow.AddSeconds(60).Ticks));
            var responses = new[] { await client.ReadAsync(), await client.ReadAsync() };
            Assert.Equal(AgentOutcome.Completed, Assert.Single(responses, r => r.Id == cancelId).Status);
            var final = Assert.Single(responses, r => r.Id == id);
            Assert.Equal(AgentOutcome.OutcomeUnknown, final.Status);
            Assert.Contains("已开始执行", final.Error, StringComparison.Ordinal);

            // 取消只结束等待：已开始的业务读取仍在派发线程上跑完。
            model.ReleaseBlocking();
            await model.BlockingFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally { model.ReleaseBlocking(); }
    }

    // ===== 夹具 =====

    private static async Task<ProbeFixture> StartAsync()
    {
        var directory = Directory.CreateTempSubdirectory("sharpsight-activeclr-");
        var target = new ProbeTarget();
        try
        {
            var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = "activeclr-" + Guid.NewGuid().ToString("N"),
                DiscoveryDirectory = directory.FullName,
            }, TestContext.Current.CancellationToken);
            return new ProbeFixture(target, server, directory);
        }
        catch
        {
            directory.Delete(recursive: true);
            throw;
        }
    }

    private sealed class ProbeFixture(ProbeTarget target, AgentServer server, DirectoryInfo directory) : IAsyncDisposable
    {
        public ProbeTarget Target { get; } = target;
        public AgentServer Server { get; } = server;

        public Task<AgentBindingDiagnosticResult> InspectAsync(AgentBindingRequest request, int timeoutSeconds = 5)
            => AgentClient.InvokeAsync<AgentBindingDiagnosticResult>(
                Server.Instance, AgentProtocol.MethodBindingInspect, request, timeoutSeconds,
                TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            try { await Server.DisposeAsync(); }
            finally
            {
                Target.Dispose();
                try { directory.Delete(recursive: true); }
                catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// 单线程派发器：模拟框架 Dispatcher——业务只在派发线程执行，执行前重查截止时间与取消；
    /// 取消只能中止尚未开始的操作，已开始的读取不可强制中断（对应 DispatcherOperation.Abort 失败语义）。
    /// </summary>
    private sealed class UiDispatcher : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        private int _threadId;

        public UiDispatcher()
        {
            _thread = new Thread(() =>
            {
                Volatile.Write(ref _threadId, Environment.CurrentManagedThreadId);
                foreach (var action in _queue.GetConsumingEnumerable()) action();
            })
            { IsBackground = true, Name = "active-clr-ui" };
            _thread.Start();
            while (Volatile.Read(ref _threadId) == 0) Thread.Sleep(1);
        }

        public int ThreadId => Volatile.Read(ref _threadId);

        public async Task<T> InvokeAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadlineUtc)
                throw new AgentOperationException(AgentOutcome.Expired, "请求已超过绝对截止时间，未执行。");

            var pending = new PendingOperation<T>(operation, deadlineUtc);
            _queue.Add(pending.Run);
            using var registration = cancellationToken.Register(
                static state => ((PendingOperation<T>)state!).AbortIfQueued(), pending);
            return await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }

        private sealed class PendingOperation<T>(Func<T> operation, DateTime deadlineUtc)
        {
            private int _state; // 0=排队 1=已开始 2=已中止

            public TaskCompletionSource<T> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Run()
            {
                if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
                if (DateTime.UtcNow >= deadlineUtc)
                {
                    Completion.TrySetException(new AgentOperationException(
                        AgentOutcome.Expired, "请求已超过绝对截止时间，未执行。"));
                    return;
                }
                try { Completion.TrySetResult(operation()); }
                catch (Exception ex) { Completion.TrySetException(ex); }
            }

            public void AbortIfQueued() => Interlocked.CompareExchange(ref _state, 2, 0);
        }
    }

    private sealed class ProbeTarget : IAgentTarget, IDisposable
    {
        private readonly UiDispatcher _dispatcher = new();

        public ProbeModel Model { get; } = new();
        public int RunOnUiCalls;
        public int RunOnUiCallerThread;
        public int DispatcherThreadId => _dispatcher.ThreadId;

        public AgentCapabilities Capabilities { get; } = new("ProbeFixture", "1.0", "1.0", ["binding-inspect"]);
        public string? MainWindowTitle => null;

        /// <summary>与 WPF/Avalonia 适配器同款构造：仅请求显式携带路径才做独立探测。</summary>
        public AgentBindingDiagnosticResult InspectBinding(AgentBindingRequest request)
        {
            var probe = request.DataContextPath is { } path ? AgentClrPathReader.Read(Model, path) : null;
            return new AgentBindingDiagnosticResult(
                request.NodeId, typeof(ProbeModel).FullName ?? nameof(ProbeModel), request.Property,
                Value: new AgentPropertyValueInfo(
                    new("Scalar", "String", "value"), new("Scalar", "String", "value"), new("Null"), "Local"),
                Binding: new AgentBindingInfo(
                    "NotObserved", "Unknown", null, null, null, null,
                    new AgentBindingSourceInfo("Unknown", new("Null"), "Local",
                        new("Unknown"), new("Unknown"), null, new("Unknown"))),
                Validation: [],
                DataContextProbe: probe);
        }

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref RunOnUiCalls);
            Volatile.Write(ref RunOnUiCallerThread, Environment.CurrentManagedThreadId);
            return _dispatcher.InvokeAsync(operation, deadlineUtc, cancellationToken);
        }

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();

        public void Dispose() => _dispatcher.Dispose();
    }

    /// <summary>真实公开 getter/索引器的业务模型：计数留证副作用，Blocking 供超时/取消用例。</summary>
    private sealed class ProbeModel
    {
        private readonly ManualResetEventSlim _blockingGate = new();
        private readonly Profile _profile = new("nested-label");
        private int _lastReadThread;

        public int NameReads { get; private set; }
        public string Name
        {
            get
            {
                NameReads++;
                Volatile.Write(ref _lastReadThread, Environment.CurrentManagedThreadId);
                return "Alice";
            }
        }

        public int ProfileReads { get; private set; }
        public Profile Profile { get { ProfileReads++; return _profile; } }

        public int AccessTokenReads { get; private set; }
        public string AccessToken { get { AccessTokenReads++; return "never-read"; } }

        public string Boom { get { throw new InvalidOperationException("inner-secret-message"); } }

        public Dictionary<string, string> ByName { get; } = new() { ["first"] = "one" };
        public List<string> Tags { get; } = ["alpha", "beta"];
        public string[,] Grid { get; } = new string[2, 2];
        public KeyThrowingIndexer KeyThrower { get; } = new();
        public RangeThrowingIndexer RangeThrower { get; } = new();
        public StringKeyIndexer StringKey { get; } = new();
        public string? Optional => null;

        public int LastReadThread => Volatile.Read(ref _lastReadThread);

        public TaskCompletionSource BlockingEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BlockingFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Blocking
        {
            get
            {
                BlockingEntered.TrySetResult();
                _blockingGate.Wait(TimeSpan.FromSeconds(30));
                BlockingFinished.TrySetResult();
                return "slow-value";
            }
        }

        public void ReleaseBlocking() => _blockingGate.Set();
    }

    private sealed record Profile(string Label);

    private sealed class KeyThrowingIndexer
    {
        public string this[int index] { get { throw new KeyNotFoundException("index-secret-message"); } }
    }

    private sealed class RangeThrowingIndexer
    {
        public string this[int index]
        {
            get { throw new ArgumentOutOfRangeException(nameof(index), "range-secret-message"); }
        }
    }

    private sealed class StringKeyIndexer
    {
        public int Reads { get; private set; }
        public string this[string key] { get { Reads++; return key; } }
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
            var helloLine = await client._reader.ReadLineAsync();
            Assert.False(string.IsNullOrEmpty(helloLine), "未收到握手响应");
            Assert.True(AgentJson.Deserialize<AgentHelloResult>(helloLine!).Ok);
            return client;
        }

        public async Task SendAsync(AgentWireRequest request)
        {
            await _writer.WriteLineAsync(AgentJson.Serialize(request));
            await _writer.FlushAsync();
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
