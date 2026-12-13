using DotNetDebuggerMcp.Tools.Debugger;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// P2-01：ui_binding_inspect 的 dataContextPath 工具面——默认不探测、探测段按独立读数渲染、
/// getter 异常只报类型不回传消息、敏感路径不执行 getter、执行超时按 OutcomeUnknown 引导且读取不可强制中断。
/// 夹具为进程内 AgentServer（无外部程序集），缺省参数即真实工具入口。
/// </summary>
[Collection("UiTools")]
public sealed class UiBindingInspectToolsTests
{
    [Fact]
    public async Task 缺省dataContextPath不构造探测且不执行任何业务getter()
    {
        var target = new ProbeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;

        var text = await UiTools.UiBindingInspect(
            node: Node(server), property: "Text", instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("结果: Completed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DataContext 探测", text, StringComparison.Ordinal);
        Assert.Equal(0, target.Model.NameReads);
        Assert.Equal(0, target.Model.AccessTokenReads);
        Assert.Equal(0, target.Model.BoomReads);
    }

    [Fact]
    public async Task 探测段按独立读数渲染且getter异常只报类型不回传消息()
    {
        var target = new ProbeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;

        var text = await UiTools.UiBindingInspect(
            node: Node(server), property: "Text", dataContextPath: "Boom",
            instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("DataContext 探测（独立读数，非绑定证据）", text, StringComparison.Ordinal);
        Assert.Contains("状态: GetterFailed", text, StringComparison.Ordinal);
        Assert.Contains("细节: InvalidOperationException", text, StringComparison.Ordinal);
        Assert.Contains("不能证明绑定路径", text, StringComparison.Ordinal);
        Assert.DoesNotContain("inner-secret-message", text, StringComparison.Ordinal);
        Assert.Contains("结果: Completed", text, StringComparison.Ordinal);
        // 异常的真实调用留证：getter 执行过（副作用），但消息不出现在任何输出里。
        Assert.Equal(1, target.Model.BoomReads);
    }

    [Fact]
    public async Task 前敏感路径探测执行getter并返回原值()
    {
        var target = new ProbeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;

        var text = await UiTools.UiBindingInspect(
            node: Node(server), property: "Text", dataContextPath: "AccessToken",
            instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("状态: Read", text, StringComparison.Ordinal);
        Assert.Contains("never-read", text, StringComparison.Ordinal);
        Assert.Equal(1, target.Model.AccessTokenReads);
        Assert.Contains("结果: Completed", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 读取执行超时按OutcomeUnknown引导且已开始的读取不被强制中断()
    {
        var target = new ProbeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var pending = UiTools.UiBindingInspect(
                node: Node(server), property: "Text", dataContextPath: "Blocking",
                timeoutSeconds: 1, instance: server.Instance.InstanceId, cancellationToken: ct);
            await target.Model.BlockingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            var timeout = await pending;
            Assert.Contains("结果: OutcomeUnknown", timeout, StringComparison.Ordinal);
            Assert.Contains("不要直接重试", timeout, StringComparison.Ordinal);
            Assert.DoesNotContain("NotExecuted", timeout, StringComparison.Ordinal);

            // 已开始的读取不可强制取消：放开阻塞后 getter 跑完，后续调用恢复正常。
            target.Model.ReleaseBlocking();
            await target.Model.BlockingFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            var after = await UiTools.UiBindingInspect(
                node: Node(server), property: "Text", dataContextPath: "Name",
                instance: server.Instance.InstanceId, cancellationToken: ct);
            Assert.Contains("DataContext 探测", after, StringComparison.Ordinal);
            Assert.Contains("Alice", after, StringComparison.Ordinal);
        }
        finally { target.Model.ReleaseBlocking(); }
    }

    private static string Node(AgentServer server) => server.Instance.InstanceId + ":7";

    private static Task<AgentServer> StartAgent(ProbeTarget target)
        => AgentServer.StartAsync(target, new() { PipeName = "mcp-activeclr-" + Guid.NewGuid().ToString("N") },
            TestContext.Current.CancellationToken);

    private sealed class ProbeTarget : IAgentTarget
    {
        public ProbeModel Model { get; } = new();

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

        // 同步执行：阻塞 getter 占住本连接的 worker，业务读取不观察取消令牌——已开始的读取不可强制中断。
        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }

    private sealed class ProbeModel
    {
        private readonly ManualResetEventSlim _blockingGate = new();

        public int NameReads { get; private set; }
        public string Name { get { NameReads++; return "Alice"; } }

        public int AccessTokenReads { get; private set; }
        public string AccessToken { get { AccessTokenReads++; return "never-read"; } }

        public int BoomReads { get; private set; }
        public string Boom { get { BoomReads++; throw new InvalidOperationException("inner-secret-message"); } }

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
}
