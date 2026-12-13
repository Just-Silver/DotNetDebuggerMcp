using System.Runtime.Loader;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 未显式指定 PipeName 时，默认管道（sharpsight.agent.&lt;pid&gt;）是进程级独占资源：
/// 同一进程（包括各自加载一份 Core 的不同 AssemblyLoadContext）只允许一个默认 Agent，
/// 直到启动失败或 Dispose 才释放；显式 PipeName 的并行启动行为不变。
/// </summary>
public sealed class AgentServerDefaultPipeOwnershipTests
{
    [Fact]
    public async Task DefaultPipe_SecondStartInSameProcess_FailsAndFirstStaysUsable()
    {
        var dir = NewDir();
        try
        {
            await using var first = await AgentServer.StartAsync(
                new LocalTarget(), new AgentServerOptions { DiscoveryDirectory = dir },
                TestContext.Current.CancellationToken);
            Assert.Equal(AgentProtocol.PipePrefix + Environment.ProcessId, first.Instance.PipeName);

            var ex = await Assert.ThrowsAsync<AgentException>(() => AgentServer.StartAsync(
                new LocalTarget(), new AgentServerOptions { DiscoveryDirectory = dir },
                TestContext.Current.CancellationToken));
            Assert.Contains("默认管道", ex.Message);
            Assert.Single(AgentClient.Discover(dir));

            Assert.Equal(AgentOutcome.Completed, await InvokeActionAsync(dir));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public async Task DefaultPipe_SecondStartInOtherLoadContext_IsBlockedUntilOwnerDisposed()
    {
        var dir = NewDir();
        try
        {
            var owner = await AgentServer.StartAsync(
                new LocalTarget(), new AgentServerOptions { DiscoveryDirectory = dir },
                TestContext.Current.CancellationToken);
            var isolated = IsolatedCore.Load();
            try
            {
                // 必须确实加载了第二份 Core，否则本用例退化为同一 ALC 的静态状态测试。
                Assert.NotSame(typeof(AgentServer).Assembly, isolated.CoreAssembly);

                var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
                    isolated.StartDefaultPipeAsync(dir, TestContext.Current.CancellationToken));
                Assert.Equal("AgentException", ex.GetType().Name);
                Assert.NotEqual(typeof(AgentException), ex.GetType());
                Assert.Contains("默认管道", ex.Message);
                Assert.Single(AgentClient.Discover(dir));

                await owner.DisposeAsync();

                var other = await isolated.StartDefaultPipeAsync(dir, TestContext.Current.CancellationToken);
                try
                {
                    Assert.Single(AgentClient.Discover(dir));
                    Assert.Equal(AgentOutcome.Completed, await InvokeActionAsync(dir));
                }
                finally { await ((IAsyncDisposable)other).DisposeAsync(); }
            }
            finally { await owner.DisposeAsync(); }
        }
        finally { Delete(dir); }
    }

    [Fact]
    public async Task DefaultPipe_DisposeThenRestart_ServesNewInstanceOverIpc()
    {
        var dir = NewDir();
        try
        {
            var first = await AgentServer.StartAsync(
                new LocalTarget(), new AgentServerOptions { DiscoveryDirectory = dir },
                TestContext.Current.CancellationToken);
            var firstInstanceId = first.Instance.InstanceId;
            await first.DisposeAsync();

            await using var second = await AgentServer.StartAsync(
                new LocalTarget(), new AgentServerOptions { DiscoveryDirectory = dir },
                TestContext.Current.CancellationToken);

            Assert.NotEqual(firstInstanceId, second.Instance.InstanceId);
            Assert.Single(AgentClient.Discover(dir));
            Assert.Equal(AgentOutcome.Completed, await InvokeActionAsync(dir));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public async Task DefaultPipe_StartFailure_ReleasesOwnership()
    {
        var root = NewDir();
        try
        {
            var blocker = Path.Combine(root, "not-a-directory");
            File.WriteAllText(blocker, "x");
            await Assert.ThrowsAsync<AgentException>(() => AgentServer.StartAsync(
                new LocalTarget(), new AgentServerOptions { DiscoveryDirectory = blocker },
                TestContext.Current.CancellationToken));

            await using var server = await AgentServer.StartAsync(
                new LocalTarget(), new AgentServerOptions { DiscoveryDirectory = root },
                TestContext.Current.CancellationToken);
            Assert.Single(AgentClient.Discover(root));
            Assert.Equal(AgentOutcome.Completed, await InvokeActionAsync(root));
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task ExplicitPipe_AllowsConcurrentServersInSameProcess()
    {
        var firstDir = NewDir();
        var secondDir = NewDir();
        try
        {
            await using var first = await AgentServer.StartAsync(new LocalTarget(), new AgentServerOptions
            {
                DiscoveryDirectory = firstDir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            await using var second = await AgentServer.StartAsync(new LocalTarget(), new AgentServerOptions
            {
                DiscoveryDirectory = secondDir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);

            Assert.Equal(AgentOutcome.Completed, await InvokeActionAsync(firstDir));
            Assert.Equal(AgentOutcome.Completed, await InvokeActionAsync(secondDir));
        }
        finally
        {
            Delete(firstDir);
            Delete(secondDir);
        }
    }

    private static async Task<AgentOutcome> InvokeActionAsync(string discoveryDirectory)
    {
        var instance = AgentClient.Discover(discoveryDirectory).Single();
        var result = await AgentClient.InvokeAsync<AgentActionResult>(
            instance, AgentProtocol.MethodAction,
            new AgentActionRequest(1, "invoke", null, 0, null, null),
            5, TestContext.Current.CancellationToken);
        return result.Outcome;
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sharpsight-default-pipe-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Delete(string dir)
    {
        try { Directory.Delete(dir, true); }
        catch (Exception) { }
    }

    /// <summary>
    /// 把同一份 Core 与测试程序集再加载进一个独立 ALC，复现「不同 ALC 各有一份静态状态」；
    /// 目标实现放在本程序集里，因而它的 IAgentTarget 也是该 ALC 的类型。
    /// </summary>
    private sealed class IsolatedCore
    {
        private readonly AssemblyLoadContext _context;
        private readonly System.Reflection.Assembly _core;
        private readonly System.Reflection.Assembly _tests;

        private IsolatedCore(
            AssemblyLoadContext context,
            System.Reflection.Assembly core,
            System.Reflection.Assembly tests)
        {
            _context = context;
            _core = core;
            _tests = tests;
        }

        public static IsolatedCore Load()
        {
            var context = new CoreLoadContext(typeof(AgentServer).Assembly.Location);
            var tests = context.LoadFromAssemblyPath(typeof(IsolatedCore).Assembly.Location);
            var core = context.LoadFromAssemblyName(new System.Reflection.AssemblyName("SharpSight.Agent.Core"));
            return new IsolatedCore(context, core, tests);
        }

        public System.Reflection.Assembly CoreAssembly => _core;

        public async Task<object> StartDefaultPipeAsync(string discoveryDirectory, CancellationToken cancellationToken)
        {
            var interfaceType = Required("SharpSight.Agent.Core.IAgentTarget");
            var targetType = _tests.GetType(typeof(IsolatedTarget).FullName!, throwOnError: true)!;
            var target = Activator.CreateInstance(targetType)!;
            var optionsType = Required("SharpSight.Agent.Core.AgentServerOptions");
            var options = Activator.CreateInstance(optionsType)!;
            optionsType.GetProperty(nameof(AgentServerOptions.DiscoveryDirectory))!
                .SetValue(options, discoveryDirectory);

            var serverType = Required("SharpSight.Agent.Core.AgentServer");
            var start = serverType.GetMethod(
                "StartAsync", [interfaceType, optionsType, typeof(CancellationToken)])!;
            var task = (Task)start.Invoke(null, [target, options, cancellationToken])!;
            await task.ConfigureAwait(false);
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }

        private Type Required(string typeName) => _core.GetType(typeName, throwOnError: true)!;

        /// <summary>只有 Core 走本 ALC 的副本，框架程序集仍回落到默认上下文（与真实外部 ALC 一致）。</summary>
        private sealed class CoreLoadContext(string corePath)
            : AssemblyLoadContext("SharpSight.Agent.Core.Isolated")
        {
            protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName assemblyName)
                => assemblyName.Name == "SharpSight.Agent.Core"
                    ? LoadFromAssemblyPath(corePath)
                    : null;
        }
    }

    private sealed class LocalTarget : IAgentTarget
    {
        public AgentCapabilities Capabilities { get; } = new("Test", "1.0", "1.0", ["test"]);
        public string? MainWindowTitle => "Local";

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFindResult Find(AgentFindRequest request) => new(1, "Local", 0, false, []);
        public AgentActionResult Action(AgentActionRequest request) => new("done", "local", null, AgentOutcome.Completed);
        public AgentInputResult Input(AgentInputRequest request) => new("done", false, null, null, AgentOutcome.Completed);
        public AgentGetResult Get(AgentGetRequest request) => new("value", null, AgentOutcome.Completed);
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => new("", 1, 1, 1, null, AgentOutcome.Completed);
    }
}

/// <summary>隔离 ALC 侧的极简目标：只用 Core 与 BCL 类型，不触发测试框架依赖。</summary>
public sealed class IsolatedTarget : IAgentTarget
{
    public AgentCapabilities Capabilities { get; } = new("Isolated", "1.0", "1.0", ["test"]);
    public string? MainWindowTitle => "Isolated";

    public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        => Task.FromResult(operation());

    public AgentFindResult Find(AgentFindRequest request) => new(1, "Isolated", 0, false, []);
    public AgentActionResult Action(AgentActionRequest request) => new("done", "isolated", null, AgentOutcome.Completed);
    public AgentInputResult Input(AgentInputRequest request) => new("done", false, null, null, AgentOutcome.Completed);
    public AgentGetResult Get(AgentGetRequest request) => new("value", null, AgentOutcome.Completed);
    public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => new("", 1, 1, 1, null, AgentOutcome.Completed);
}
