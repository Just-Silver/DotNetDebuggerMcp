using System.IO.Pipes;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 异步启动：先在调用线程同步捕获框架状态，再异步等待监听与发布；
/// 管道冲突、发现目录写入失败、取消和超时都必须失败并释放本次启动占用的资源。
/// </summary>
public sealed class AgentServerStartupTests
{
    [Fact]
    public async Task StartAsync_CapturesFrameworkStateBeforeAwaiting()
    {
        var dir = NewDir();
        var caller = Environment.CurrentManagedThreadId;
        var target = new ThreadAffinityTarget(caller);
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = NewPipe(),
            }, TestContext.Current.CancellationToken);

            Assert.True(target.CapabilitiesReadOnCaller);
            Assert.True(target.TitleReadOnCaller);
            Assert.Equal("Thread-Fake", server.Instance.MainWindowTitle);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public async Task StartAsync_PublishesUsableInstance()
    {
        var dir = NewDir();
        var target = new StartupTarget();
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = NewPipe(),
            }, TestContext.Current.CancellationToken);

            var instance = AgentClient.Discover(dir).Single();
            Assert.Equal(server.Instance.InstanceId, instance.InstanceId);

            var result = await AgentClient.InvokeAsync<AgentActionResult>(
                instance, AgentProtocol.MethodAction,
                new AgentActionRequest(1, "invoke", null, 0, null, null),
                5, TestContext.Current.CancellationToken);
            Assert.Equal(AgentOutcome.Completed, result.Outcome);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public async Task StartAsync_PipeConflict_FailsAndAllowsRetryAfterConflictClears()
    {
        var dir = NewDir();
        var pipe = NewPipe();
        using var blocker = new NamedPipeServerStream(
            pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            var ex = await Assert.ThrowsAsync<AgentException>(() => AgentServer.StartAsync(
                new StartupTarget(), new AgentServerOptions { DiscoveryDirectory = dir, PipeName = pipe },
                TestContext.Current.CancellationToken));
            Assert.Contains("命名管道", ex.Message);

            Assert.Empty(AgentDiscovery.Enumerate(dir));
        }
        finally { blocker.Dispose(); }

        try
        {
            await using var server = await AgentServer.StartAsync(
                new StartupTarget(), new AgentServerOptions { DiscoveryDirectory = dir, PipeName = pipe },
                TestContext.Current.CancellationToken);
            Assert.Single(AgentClient.Discover(dir));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public async Task StartAsync_DiscoveryDirectoryWriteFailure_ReleasesStartup()
    {
        var root = NewDir();
        var blocker = Path.Combine(root, "not-a-directory");
        File.WriteAllText(blocker, "x");
        var pipe = NewPipe();
        try
        {
            var ex = await Assert.ThrowsAsync<AgentException>(() => AgentServer.StartAsync(
                new StartupTarget(), new AgentServerOptions { DiscoveryDirectory = blocker, PipeName = pipe },
                TestContext.Current.CancellationToken));
            Assert.Contains("发现文件", ex.Message);
            Assert.True(File.Exists(blocker));

            await using var server = await AgentServer.StartAsync(
                new StartupTarget(), new AgentServerOptions { DiscoveryDirectory = root, PipeName = pipe },
                TestContext.Current.CancellationToken);
            Assert.Equal(server.Instance.InstanceId, AgentClient.Discover(root).Single().InstanceId);
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task StartAsync_CanceledBeforeListening_CleansUpWithoutDiscovery()
    {
        var dir = NewDir();
        var pipe = NewPipe();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AgentServer.StartAsync(
                new StartupTarget(), new AgentServerOptions { DiscoveryDirectory = dir, PipeName = pipe }, cts.Token));
            Assert.Empty(AgentDiscovery.Enumerate(dir));

            await using var server = await AgentServer.StartAsync(
                new StartupTarget(), new AgentServerOptions { DiscoveryDirectory = dir, PipeName = pipe },
                TestContext.Current.CancellationToken);
            Assert.Single(AgentClient.Discover(dir));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public async Task StartAsync_ListeningTimeout_CleansUpWithoutDiscovery()
    {
        var dir = NewDir();
        var pipe = NewPipe();
        try
        {
            var ex = await Assert.ThrowsAsync<AgentException>(() => AgentServer.StartAsync(
                new StartupTarget(), new AgentServerOptions
                {
                    DiscoveryDirectory = dir,
                    PipeName = pipe,
                    StartupTimeout = TimeSpan.FromTicks(1),
                }, TestContext.Current.CancellationToken));
            Assert.Contains("超时", ex.Message);
            Assert.Empty(AgentDiscovery.Enumerate(dir));

            await using var server = await AgentServer.StartAsync(
                new StartupTarget(), new AgentServerOptions { DiscoveryDirectory = dir, PipeName = pipe },
                TestContext.Current.CancellationToken);
            Assert.Single(AgentClient.Discover(dir));
        }
        finally { Delete(dir); }
    }

    private static string NewPipe() => "test-" + Guid.NewGuid().ToString("N");

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sharpsight-agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Delete(string dir)
    {
        try { Directory.Delete(dir, true); }
        catch (Exception) { }
    }

    private sealed class StartupTarget : IAgentTarget
    {
        public AgentCapabilities Capabilities { get; } = new("Test", "1.0", "1.0", ["test"]);
        public string? MainWindowTitle => "Startup";

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFindResult Find(AgentFindRequest request) => new(1, "Startup", 0, false, []);
        public AgentActionResult Action(AgentActionRequest request) => new("done", "test", null);
        public AgentInputResult Input(AgentInputRequest request) => new("done", false, null, null);
        public AgentGetResult Get(AgentGetRequest request) => new("value", null);
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => new("", 1, 1, 1, null);
    }

    private sealed class ThreadAffinityTarget(int callerThreadId) : IAgentTarget
    {
        private readonly AgentCapabilities _capabilities = new("Thread", "1.0", "1.0", ["test"]);

        public bool CapabilitiesReadOnCaller { get; private set; }
        public bool TitleReadOnCaller { get; private set; }

        public AgentCapabilities Capabilities
        {
            get
            {
                EnsureCaller();
                CapabilitiesReadOnCaller = true;
                return _capabilities;
            }
        }

        public string? MainWindowTitle
        {
            get
            {
                EnsureCaller();
                TitleReadOnCaller = true;
                return "Thread-Fake";
            }
        }

        private void EnsureCaller()
        {
            if (Environment.CurrentManagedThreadId != callerThreadId)
                throw new InvalidOperationException("框架状态必须在启动调用线程同步读取");
        }

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFindResult Find(AgentFindRequest request) => new(1, "Thread-Fake", 0, false, []);
        public AgentActionResult Action(AgentActionRequest request) => new("done", "test", null);
        public AgentInputResult Input(AgentInputRequest request) => new("done", false, null, null);
        public AgentGetResult Get(AgentGetRequest request) => new("value", null);
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => new("", 1, 1, 1, null);
    }
}
