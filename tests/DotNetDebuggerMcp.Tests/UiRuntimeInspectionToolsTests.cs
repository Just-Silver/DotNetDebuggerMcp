using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows.Input;
using DotNetDebugger.Session;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase02 运行时对象/命令工具面（ui_datacontext / ui_object_inspect / ui_object_read /
/// ui_object_watch / ui_command_inspect / ui_command_execute）的业务规则：
/// 节点与对象引用二选一、引用归属实例、默认非求值、票据一次性，
/// 以及「原始 path/property selector/scalar/票据不进日志」。
/// 夹具为进程内 AgentServer + IAgentRuntimeInspectionTarget（无外部程序集），缺省参数即真实工具入口。
/// </summary>
[Collection("UiTools")]
public sealed class UiRuntimeInspectionToolsTests
{
    [Fact]
    public async Task 对象工具必须在节点与对象引用中二选一()
    {
        var ct = TestContext.Current.CancellationToken;

        var neither = await UiTools.UiObjectInspect(cancellationToken: ct);
        Assert.Contains("二选一", neither, StringComparison.Ordinal);

        var both = await UiTools.UiObjectInspect(node: "1:2", reference: "probe-reference", cancellationToken: ct);
        Assert.Contains("只能提供一个", both, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 票据格式非法直接拒绝()
    {
        var text = await UiTools.UiCommandExecute(
            ticket: "garbage", instance: "whatever",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("格式无效", text, StringComparison.Ordinal);
        Assert.Contains("32hex:command:32hex", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 命令执行缺少实例时拒绝()
    {
        var ticket = Guid.NewGuid().ToString("N") + ":command:" + Guid.NewGuid().ToString("N");

        var text = await UiTools.UiCommandExecute(
            ticket: ticket, instance: "",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("instance 必填", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 票据与实例归属不一致时未发送请求()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var foreign = Guid.NewGuid().ToString("N") + ":command:" + Guid.NewGuid().ToString("N");

        var text = await UiTools.UiCommandExecute(
            ticket: foreign, instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("不一致", text, StringComparison.Ordinal);
        Assert.Equal(0, target.Executions);
        var entry = LastAction("ui_command_execute");
        Assert.DoesNotContain(foreign, entry.ArgsSummary + entry.ResultSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 命令发现默认不调用业务代码也不返回票据()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;

        var text = await UiTools.UiCommandInspect(
            node: Node(server), instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("[1] 名称=Save", text, StringComparison.Ordinal);
        Assert.Contains("参数证据:", text, StringComparison.Ordinal);
        Assert.Contains("Execute 实现:", text, StringComparison.Ordinal);
        Assert.Contains("关联=", text, StringComparison.Ordinal);
        Assert.DoesNotContain("票据:", text, StringComparison.Ordinal);
        Assert.Equal(0, target.CanExecuteQueries);
        Assert.Equal(0, target.Executions);
    }

    [Fact]
    public async Task 准备执行返回一次性票据且票据不进日志()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;

        var text = await UiTools.UiCommandInspect(
            node: Node(server), name: "Save", prepareExecution: true,
            instance: server.Instance.InstanceId, cancellationToken: ct);

        var ticket = ExtractTicket(text);
        Assert.Matches("^[0-9a-f]{32}:command:[0-9a-f]{32}$", ticket);
        var entry = LastAction("ui_command_inspect");
        Assert.DoesNotContain(ticket, entry.ArgsSummary + entry.ResultSummary, StringComparison.Ordinal);
        Assert.Equal(0, target.Executions);
    }

    [Fact]
    public async Task 票据重复消费只确认本次未调用Execute()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var ticket = ExtractTicket(await UiTools.UiCommandInspect(
            node: Node(server), name: "Save", prepareExecution: true,
            instance: server.Instance.InstanceId, cancellationToken: ct));

        var first = await UiTools.UiCommandExecute(
            ticket: ticket, instance: server.Instance.InstanceId, cancellationToken: ct);
        Assert.Contains("阶段: ExecuteReturned", first, StringComparison.Ordinal);
        Assert.Contains("结果: Dispatched", first, StringComparison.Ordinal);
        Assert.Contains("不代表业务完成", first, StringComparison.Ordinal); // ExecuteReturned 仅表示 Execute 返回
        Assert.Contains("业务完成", first, StringComparison.Ordinal);
        Assert.Equal(1, target.Executions);

        var replay = await UiTools.UiCommandExecute(
            ticket: ticket, instance: server.Instance.InstanceId, cancellationToken: ct);
        Assert.Contains("TicketUnavailable", replay, StringComparison.Ordinal);
        Assert.Contains("本次未执行", replay, StringComparison.Ordinal);
        Assert.Contains("没有调用 Execute", replay, StringComparison.Ordinal);      // 只确认本次消费没调用 Execute
        Assert.Contains("不能判断此前请求", replay, StringComparison.Ordinal);      // 不推断旧请求（含 OutcomeUnknown）结果
        Assert.Contains("不幂等", replay, StringComparison.Ordinal);                // 新票据 = 新的业务执行，不是重试
        Assert.Contains("重新 ui_command_inspect", replay, StringComparison.Ordinal);
        Assert.Equal(1, target.Executions);
    }

    /// <summary>
    /// 执行抛业务异常：输出异常类型与有界消息（不因敏感内容隐藏），且票据已消费。
    /// </summary>
    [Fact]
    public async Task 执行抛业务异常时输出异常类型与有界消息()
    {
        var target = new RuntimeTarget { ExecuteException = new InvalidOperationException("host-secret-probe") };
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var ticket = ExtractTicket(await UiTools.UiCommandInspect(
            node: Node(server), name: "Save", prepareExecution: true,
            instance: server.Instance.InstanceId, cancellationToken: ct));

        var text = await UiTools.UiCommandExecute(
            ticket: ticket, instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("阶段: ExecuteThrew", text, StringComparison.Ordinal);
        Assert.Contains("失败类型: InvalidOperationException", text, StringComparison.Ordinal);
        Assert.Contains("失败消息: host-secret-probe", text, StringComparison.Ordinal);
        Assert.Equal(1, target.Executions);
    }

    /// <summary>
    /// Phase02-R1 P2-01：路由目标不可证时只报告证据边界，不得引导改用其他动作（旧 ui_action 绕过）执行；
    /// CanExecute 确实未被调用。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 脱树结果区分CanExecute是否已经调用(bool detachDuringCanExecute)
    {
        var target = new RuntimeTarget { DetachDuringCanExecute = detachDuringCanExecute };
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var ticket = ExtractTicket(await UiTools.UiCommandInspect(
            node: Node(server), name: "Save", prepareExecution: true,
            instance: server.Instance.InstanceId, cancellationToken: ct));
        if (!detachDuringCanExecute) target.Attached = false;

        var text = await UiTools.UiCommandExecute(
            ticket: ticket, instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("阶段: Detached", text, StringComparison.Ordinal);
        Assert.Contains("本次消费未调用 Execute", text, StringComparison.Ordinal);
        if (detachDuringCanExecute)
            Assert.Contains("CanExecute 已调用，可能已改变业务状态", text, StringComparison.Ordinal);
        else
            Assert.DoesNotContain("CanExecute 已调用", text, StringComparison.Ordinal);
        Assert.Equal(detachDuringCanExecute ? 1 : 0, target.CanExecuteQueries);
        Assert.Equal(0, target.Executions);
    }

    [Fact]
    public async Task 路由目标不可证时提示不提供绕过方式()
    {
        var target = new RuntimeTarget { CommandTargetMissing = true };
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;

        var text = await UiTools.UiCommandInspect(
            node: Node(server), name: "Save", canExecute: true,
            instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("TargetUnsupported", text, StringComparison.Ordinal);
        Assert.Contains("路由目标不可证", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ui_action", text, StringComparison.Ordinal);
        Assert.Equal(0, target.CanExecuteQueries);
        Assert.Equal(0, target.Executions);
    }

    /// <summary>
    /// Phase02-R1 P2-01：进入业务代码后超时只放弃等待（结果可能已生效），返回文案必须引导
    /// 先独立核验业务状态，并禁止自动重新签发票据再执行（新票据是新的业务执行、不幂等）。
    /// </summary>
    [Fact]
    public async Task 进入业务代码后超时按OutcomeUnknown引导且禁止自动重签再执行()
    {
        var target = new RuntimeTarget { DelayExecuteMilliseconds = 3000 };
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var ticket = ExtractTicket(await UiTools.UiCommandInspect(
            node: Node(server), name: "Save", prepareExecution: true,
            instance: server.Instance.InstanceId, cancellationToken: ct));

        var text = await UiTools.UiCommandExecute(
            ticket: ticket, instance: server.Instance.InstanceId, timeoutSeconds: 1, cancellationToken: ct);

        Assert.Contains("结果: OutcomeUnknown", text, StringComparison.Ordinal);
        Assert.Contains("不要自动重新签发票据再执行", text, StringComparison.Ordinal);
        Assert.Contains("不幂等", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 数据上下文返回控件父级证据与对象引用()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;

        var text = await UiTools.UiDataContext(
            node: Node(server), instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("node=" + Node(server), text, StringComparison.Ordinal);
        Assert.Contains("上下文:", text, StringComparison.Ordinal);
        Assert.Contains("引用=", text, StringComparison.Ordinal);
        Assert.Contains("对比: Different", text, StringComparison.Ordinal);
        Assert.Contains("结果: Completed", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 对象引用下钻读取且原始路径不进日志()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var contextRef = ExtractContextReference(await UiTools.UiDataContext(
            node: Node(server), instance: server.Instance.InstanceId, cancellationToken: ct));

        var text = await UiTools.UiObjectRead(
            reference: contextRef, path: "Name",
            instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("读取结果", text, StringComparison.Ordinal);
        Assert.Contains("probe-name", text, StringComparison.Ordinal);
        var entry = LastAction("ui_object_read");
        Assert.DoesNotContain("path=Name", entry.ArgsSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 显式分页可以直接读取集合引用()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var contextRef = ExtractContextReference(await UiTools.UiDataContext(
            node: Node(server), cancellationToken: ct));
        var items = await UiTools.UiObjectRead(reference: contextRef, path: "Items", cancellationToken: ct);
        var match = Regex.Match(items, @"值: [^\n]*引用=(\S+)");
        Assert.True(match.Success, items);

        var page = await UiTools.UiObjectRead(reference: match.Groups[1].Value, offset: 1, limit: 1,
            cancellationToken: ct);

        Assert.Contains("机制: Root", page, StringComparison.Ordinal);
        Assert.Contains("page-second", page, StringComparison.Ordinal);
        Assert.DoesNotContain("page-first", page, StringComparison.Ordinal);
        Assert.DoesNotContain(match.Groups[1].Value, LastAction("ui_object_read").ArgsSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 读取的Former敏感值在输出中保留原值()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var contextRef = ExtractContextReference(await UiTools.UiDataContext(
            node: Node(server), instance: server.Instance.InstanceId, cancellationToken: ct));

        var text = await UiTools.UiObjectRead(
            reference: contextRef, path: "Token",
            instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("ghp_abcdefghijklmnop", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 缺少对象读取能力的旧Agent返回Unsupported()
    {
        var target = new RuntimeTarget([AgentProtocol.MethodDataContext]);
        await using var server = await StartAgent(target);

        var text = await UiTools.UiObjectRead(
            reference: "probe-reference", path: "Name", instance: server.Instance.InstanceId,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("不支持", text, StringComparison.Ordinal);
        Assert.Contains("Unsupported", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 观察时长超出范围时拒绝()
    {
        var text = await UiTools.UiObjectWatch(
            reference: "00000000000000000000000000000001:object:1", property: "Text",
            durationMilliseconds: 50, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("100", text, StringComparison.Ordinal);
        Assert.Contains("15000", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 节点与引用的观察类别必须匹配()
    {
        var ct = TestContext.Current.CancellationToken;

        var nodeWithProperty = await UiTools.UiObjectWatch(
            node: "00000000000000000000000000000001:7", property: "Text", cancellationToken: ct);
        Assert.Contains("datacontext", nodeWithProperty, StringComparison.Ordinal);

        var referenceWithDataContext = await UiTools.UiObjectWatch(
            reference: "00000000000000000000000000000001:object:1",
            kind: "datacontext", cancellationToken: ct);
        Assert.Contains("property 或 collection", referenceWithDataContext, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 对象检查按引用返回成员结构且元数据不取值()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var contextRef = ExtractContextReference(await UiTools.UiDataContext(
            node: Node(server), instance: server.Instance.InstanceId, cancellationToken: ct));

        var text = await UiTools.UiObjectInspect(
            reference: contextRef, instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("状态: Inspected", text, StringComparison.Ordinal);
        Assert.Contains("property Name", text, StringComparison.Ordinal);
        // Auto 元数据只来自反射声明形状：成员值不得出现在输出里（非求值）。
        Assert.DoesNotContain("probe-name", text, StringComparison.Ordinal);
        // 磁盘 PE 关联核验按 MVID+token 给出。
        Assert.Contains("磁盘关联核验", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 属性观察结束回显退订状态且属性名不进日志()
    {
        var target = new RuntimeTarget();
        await using var server = await StartAgent(target);
        var ct = TestContext.Current.CancellationToken;
        var contextRef = ExtractContextReference(await UiTools.UiDataContext(
            node: Node(server), instance: server.Instance.InstanceId, cancellationToken: ct));

        var text = await UiTools.UiObjectWatch(
            reference: contextRef, property: "Name", durationMilliseconds: 100, timeoutSeconds: 5,
            instance: server.Instance.InstanceId, cancellationToken: ct);

        Assert.Contains("退订状态", text, StringComparison.Ordinal);
        Assert.Contains("结果: Completed", text, StringComparison.Ordinal);
        var entry = LastAction("ui_object_watch");
        Assert.DoesNotContain("property=Name", entry.ArgsSummary, StringComparison.Ordinal);
        Assert.Contains("propertySet=", entry.ArgsSummary, StringComparison.Ordinal);
    }

    private static string Node(AgentServer server) => server.Instance.InstanceId + ":7";

    private static Task<AgentServer> StartAgent(RuntimeTarget target)
        => AgentServer.StartAsync(target, new() { PipeName = "mcp-phase02-" + Guid.NewGuid().ToString("N") },
            TestContext.Current.CancellationToken);

    private static string ExtractTicket(string text)
    {
        var match = Regex.Match(text, @"票据: ([0-9a-f]{32}:command:[0-9a-f]{32})");
        Assert.True(match.Success, "输出未包含可执行票据：" + text);
        return match.Groups[1].Value;
    }

    private static string ExtractContextReference(string text)
    {
        var match = Regex.Match(text, @"上下文: [^\n]*引用=(\S+)");
        Assert.True(match.Success, "输出未包含上下文对象引用：" + text);
        return match.Groups[1].Value;
    }

    private static AgentAction LastAction(string tool)
    {
        var entries = DebugSessionService.Manager.Actions.Snapshot()
            .Where(a => a.Tool == tool).ToList();
        Assert.NotEmpty(entries);
        return entries[^1];
    }

    private sealed class RuntimeTarget(IReadOnlyList<string>? capabilities = null) : IAgentTarget, IAgentRuntimeInspectionTarget
    {
        // 关联核验按引用同一性比对 Owner/Command/参数：实例必须跨调用稳定，不能每次 new。
        private readonly ProbeControl _commandOwner = new();
        private readonly ProbeControl _control = new();
        private readonly ProbeContext _context = new();
        private readonly ProbeContext _parentContext = new();
        private readonly ProbeRoot _root = new();

        public CountingCommand Command { get; } = new();
        public int CanExecuteQueries { get; private set; }
        public int Executions { get; private set; }
        public bool Attached { get; set; } = true;
        public bool DetachDuringCanExecute { get; init; }

        /// <summary>模拟「路由目标不可证」：CanExecute/准备执行停在 TargetUnsupported（Phase02-R1 P2-01）。</summary>
        public bool CommandTargetMissing { get; set; }

        /// <summary>模拟业务代码耗时：进入 Execute 后阻塞，宿主侧先超时（Phase02-R1 P2-01）。</summary>
        public int DelayExecuteMilliseconds { get; set; }

        /// <summary>模拟应用 Execute 抛出业务异常。</summary>
        public Exception? ExecuteException { get; set; }

        public AgentCapabilities Capabilities { get; } = new("Phase02Fixture", "1", "1",
            capabilities
            ??
            [
                AgentProtocol.MethodDataContext, AgentProtocol.MethodObjectInspect, AgentProtocol.MethodObjectRead,
                AgentProtocol.MethodObjectWatch, AgentProtocol.MethodCommandInspect, AgentProtocol.MethodCommandExecute,
            ]);

        public string? MainWindowTitle => "Phase02Fixture";

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFrameworkObject GetRuntimeObject(int nodeId) => new(_root);

        public AgentFrameworkDataContext GetRuntimeDataContext(int nodeId) => new(
            new AgentFrameworkObject(_control), _context, "Framework",
            new AgentPropertyValueInfo(
                new AgentDiagnosticValue("Scalar", "String", "probe-observed"),
                new AgentDiagnosticValue("Null"), new AgentDiagnosticValue("Null"), "Local"),
            ParentNodeId: 8, ParentContext: _parentContext, ParentEvidence: "VisualTree");

        public IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId)
            =>
            [
                new AgentFrameworkCommand("Save", _commandOwner, Command, Command.Parameter, null,
                    "ControlAssociation", "ICommand"),
            ];

        public bool HasRuntimeCommandTarget(ICommand command, object? target) => !CommandTargetMissing;

        public object? GetRuntimeCommandAttachmentRoot(int nodeId) => Attached ? _root : null;

        public bool CanExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
        {
            CanExecuteQueries++;
            if (DetachDuringCanExecute) Attached = false;
            return Command.Allowed;
        }

        public void ExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
        {
            if (DelayExecuteMilliseconds > 0) Thread.Sleep(DelayExecuteMilliseconds);
            Executions++;
            Command.LastParameter = parameter;
            if (ExecuteException is not null) throw ExecuteException;
        }

        public AgentPropertyObservation StartDataContextObservation(int nodeId)
            => new(nodeId, "DataContext", new AgentDiagnosticValue("Unknown"));

        public AgentPropertyObservation StartPropertyWatch(AgentPropertyWatchRequest request)
            => new(request.NodeId, request.Property, new AgentDiagnosticValue("Scalar", "String", "probe-initial"));

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }

    private sealed class CountingCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool Allowed { get; set; } = true;
        public object? Parameter { get; set; } = "probe-parameter";
        public object? LastParameter { get; set; }

        public bool CanExecute(object? parameter)
        {
            LastParameter = parameter;
            return Allowed;
        }

        public void Execute(object? parameter) => LastParameter = parameter;
    }

    private sealed class ProbeRoot
    {
        public string Title => "probe-root";
    }

    private sealed class ProbeControl
    {
        public string Name => "probe-control";
    }

    private sealed class ProbeContext : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Name => "probe-name";
        public string Token => "ghp_abcdefghijklmnop";
        public string[] Items { get; } = ["page-first", "page-second"];

        public void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
