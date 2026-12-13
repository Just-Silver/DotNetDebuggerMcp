using System.IO.Pipes;
using System.Windows.Input;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// Phase 02-R1：六个运行时对象方法在派发入口的 Unsupported 行为。
/// 只经真实命名管道断言，不修改协议与实现。
/// </summary>
public sealed class RuntimeInspectionDispatchTests
{
    private const string UnsupportedMessage = "当前 Agent 未启用此运行时对象能力。";

    private static readonly (string Method, object Parameters)[] RuntimeMethods =
    [
        (AgentProtocol.MethodDataContext, new AgentDataContextRequest(NodeId: 1)),
        (AgentProtocol.MethodObjectInspect, new AgentObjectInspectRequest(NodeId: 1)),
        (AgentProtocol.MethodObjectRead, new AgentObjectReadRequest(Reference: "phase02-dispatch-ref")),
        (AgentProtocol.MethodObjectWatch, new AgentObjectWatchRequest(NodeId: 1)),
        (AgentProtocol.MethodCommandInspect, new AgentCommandInspectRequest(NodeId: 1)),
        (AgentProtocol.MethodCommandExecute, new AgentCommandExecuteRequest("phase02-dispatch-ticket")),
    ];

    [Fact]
    public async Task DeclaredRuntimeCapabilitiesDoNotEnableDispatchWithoutTheRuntimeInspectionInterface()
    {
        // 能力声明齐全、但目标未实现 IAgentRuntimeInspectionTarget：接口检查独立于能力声明。
        await using var fixture = await Fixture.StartAsync(
            new NoRuntimeInterfaceTarget(RuntimeMethods.Select(m => m.Method).ToArray()));

        foreach (var (method, parameters) in RuntimeMethods)
            AssertUnsupported(await fixture.CallAsync(method, parameters), method);

        Assert.Equal(0, fixture.Target.DispatchCount);
        Assert.Equal(0, fixture.Target.BusinessCount);
    }

    [Fact]
    public async Task RuntimeInspectionInterfaceWithoutDeclaredCapabilityIsRejectedForEveryMethod()
    {
        // 实现了运行时检查接口、但能力清单未声明任何运行时方法：能力检查独立于接口实现。
        await using var fixture = await Fixture.StartAsync(new UndeclaredCapabilityTarget());

        foreach (var (method, parameters) in RuntimeMethods)
            AssertUnsupported(await fixture.CallAsync(method, parameters), method);

        Assert.Equal(0, fixture.Target.DispatchCount);
        Assert.Equal(0, fixture.Target.BusinessCount);
    }

    [Fact]
    public async Task LegacyTargetWithoutRuntimeInspectionIsNeverTouchedByRuntimeMethods()
    {
        // 旧 Agent：只有标准能力、不实现运行时接口，业务入口一旦被调用即抛错。
        await using var fixture = await Fixture.StartAsync(
            new NoRuntimeInterfaceTarget(AgentCapabilities.StandardFeatures));

        foreach (var (method, parameters) in RuntimeMethods)
            AssertUnsupported(await fixture.CallAsync(method, parameters), method);

        Assert.Equal(0, fixture.Target.DispatchCount);
        Assert.Equal(0, fixture.Target.BusinessCount);
    }

    [Fact]
    public async Task ClientSurfacesEveryRuntimeMethodRejectionAsChineseUnsupportedCallException()
    {
        // 宿主侧真实客户端路径：六个方法都以中文 AgentCallException 上抛，不泄漏内部异常。
        await using var fixture = await Fixture.StartAsync(new UndeclaredCapabilityTarget());

        foreach (var (method, parameters) in RuntimeMethods)
        {
            var error = await Assert.ThrowsAsync<AgentCallException>(() => AgentClient.InvokeAsync<object>(
                fixture.Server.Instance, method, parameters, 5, TestContext.Current.CancellationToken));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
            Assert.Equal(UnsupportedMessage, error.Message);
            Assert.NotNull(error.RequestId);
        }

        Assert.Equal(0, fixture.Target.DispatchCount);
        Assert.Equal(0, fixture.Target.BusinessCount);
    }

    private static void AssertUnsupported(AgentWireResponse response, string method)
    {
        Assert.True(response.Ok == false, $"[{method}] 期望失败响应，实际 Ok={response.Ok}");
        Assert.True(response.Status == AgentOutcome.Unsupported,
            $"[{method}] 期望 Unsupported，实际 {response.Status}");
        // 精确等于派发入口的中文提示：任何异常类型/消息泄漏都会破坏该相等。
        Assert.True(response.Error == UnsupportedMessage,
            $"[{method}] 期望中文提示「{UnsupportedMessage}」，实际「{response.Error}」");
        Assert.True(response.Result is null, $"[{method}] 失败响应不应携带结果");
    }

    private sealed class Fixture(AgentServer server, CountingTarget target, string directory) : IAsyncDisposable
    {
        public AgentServer Server { get; } = server;
        public CountingTarget Target { get; } = target;

        public static async Task<Fixture> StartAsync(CountingTarget target)
        {
            var directory = Path.Combine(Path.GetTempPath(), "phase02-dispatch-" + Guid.NewGuid().ToString("N"));
            var server = await AgentServer.StartAsync(target, new()
            {
                DiscoveryDirectory = directory,
                PipeName = "phase02-dispatch-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            return new(server, target, directory);
        }

        /// <summary>经真实命名管道握手并发送一次请求，跳过 Started 中间响应返回最终响应。</summary>
        public async Task<AgentWireResponse> CallAsync(string method, object parameters)
        {
            var ct = TestContext.Current.CancellationToken;
            await using var pipe = new NamedPipeClientStream(
                ".", Server.Instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000, ct);
            using var reader = new StreamReader(pipe);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true };
            await writer.WriteLineAsync(AgentJson.Serialize(new AgentHello(Server.Instance.Token, AgentProtocol.Version)));
            Assert.True(AgentJson.Deserialize<AgentHelloResult>(await ReadLineAsync()).Ok);

            var id = Guid.NewGuid().ToString("N");
            await writer.WriteLineAsync(AgentJson.Serialize(new AgentWireRequest(
                id, method, AgentJson.ToElement(parameters), DateTime.UtcNow.AddSeconds(5).Ticks)));
            var started = AgentJson.Deserialize<AgentWireResponse>(await ReadLineAsync());
            Assert.Equal(AgentOutcome.Started, started.Status);
            var final = AgentJson.Deserialize<AgentWireResponse>(await ReadLineAsync());
            Assert.Equal(id, final.Id);
            return final;

            async Task<string> ReadLineAsync()
                => Assert.IsType<string>(await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(8), ct));
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>计数探针：任何被真正派发到 UI 或业务入口的调用都会被记录下来。</summary>
    private abstract class CountingTarget(AgentCapabilities capabilities) : IAgentTarget
    {
        private int _dispatchCount;
        private int _businessCount;

        public AgentCapabilities Capabilities { get; } = capabilities;
        public int DispatchCount => Volatile.Read(ref _dispatchCount);
        public int BusinessCount => Volatile.Read(ref _businessCount);
        public string? MainWindowTitle => "Phase02Dispatch";

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _dispatchCount);
            return Task.FromResult(operation());
        }

        protected void TouchBusiness() => Interlocked.Increment(ref _businessCount);

        public AgentFindResult Find(AgentFindRequest request)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public AgentActionResult Action(AgentActionRequest request)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public AgentInputResult Input(AgentInputRequest request)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public AgentGetResult Get(AgentGetRequest request)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }
    }

    /// <summary>未实现 <see cref="IAgentRuntimeInspectionTarget"/> 的目标；能力清单可声明运行时方法。</summary>
    private sealed class NoRuntimeInterfaceTarget(IReadOnlyList<string> features)
        : CountingTarget(new AgentCapabilities("Phase02Dispatch", "1", "1", features));

    /// <summary>实现运行时检查接口但能力清单未声明任何运行时方法。</summary>
    private sealed class UndeclaredCapabilityTarget()
        : CountingTarget(new AgentCapabilities("Phase02Dispatch", "1", "1", AgentCapabilities.StandardFeatures)),
            IAgentRuntimeInspectionTarget
    {
        public AgentFrameworkObject GetRuntimeObject(int nodeId)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public AgentFrameworkDataContext GetRuntimeDataContext(int nodeId)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public bool CanExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public void ExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }

        public AgentPropertyObservation StartDataContextObservation(int nodeId)
        {
            TouchBusiness();
            throw new NotSupportedException();
        }
    }
}
