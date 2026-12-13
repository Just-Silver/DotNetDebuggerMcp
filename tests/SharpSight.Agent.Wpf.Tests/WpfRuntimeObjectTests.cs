using System.Diagnostics;
using SharpSight.Agent.Core;
using SharedTestSupport;
using Xunit;

namespace SharpSight.Agent.Wpf.Tests;

/// <summary>
/// Phase02 WPF 运行时对象诊断真实夹具回归（net8.0-windows 与 net10.0-windows）。
/// 夹具源码：tests/Fixtures/WpfBindingDiagnosticSample；产物由
/// tests/Fixtures/build-binding-diagnostic-fixtures.ps1 输出到
/// &lt;SHARPSIGHT_BINDING_FIXTURES&gt;/wpf/&lt;tfm&gt;/bin/WpfBindingDiagnosticSample/release_&lt;tfm&gt;/。
/// 断言只经公开 IPC DTO（AgentDataContextRequest / AgentObjectInspectRequest / AgentCommandInspectRequest 等）。
/// </summary>
public sealed class WpfRuntimeObjectTests
{
    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task DataContextEvidenceSeparatesParentIdentityFromValueSource(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);

        var editor = await fixture.DataContext("editor");
        Assert.Equal("Inherited", editor.Source);
        Assert.Equal("Inherited", editor.ValueEvidence.Priority);
        Assert.Equal(AgentDiagnosticLabels.Object, editor.Context.Value.Kind);
        Assert.NotNull(editor.Context.Reference);
        Assert.NotNull(editor.Control.Reference);
        Assert.Contains("TextBox", editor.Control.Value.Type ?? "");
        Assert.NotNull(editor.ParentNodeId);
        Assert.Equal("SameReference", editor.ParentComparison);
        Assert.Contains("同一对象", editor.ParentEvidence);

        var overridden = await fixture.DataContext("overridden");
        Assert.Equal("Local", overridden.Source);
        Assert.Equal(AgentDiagnosticLabels.Object, overridden.Context.Value.Kind);
        Assert.Equal("Different", overridden.ParentComparison);
        Assert.NotNull(overridden.Context.Reference);
        Assert.NotNull(overridden.ParentContext!.Reference);
        Assert.NotEqual(overridden.Context.Reference, overridden.ParentContext.Reference);
        Assert.Contains("不同对象", overridden.ParentEvidence);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task DataContextLocalNullBindingAndStyleEvidence(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);

        var localNull = await fixture.DataContext("localNull");
        Assert.Equal("Local", localNull.Source);
        Assert.Equal(AgentDiagnosticLabels.Null, localNull.Context.Value.Kind);
        Assert.Equal(AgentDiagnosticLabels.Null, localNull.ValueEvidence.Effective.Kind);
        Assert.Equal("Different", localNull.ParentComparison);

        var inheritedNull = await fixture.DataContext("inheritedNull");
        Assert.Equal("Inherited", inheritedNull.Source);
        Assert.Equal(AgentDiagnosticLabels.Null, inheritedNull.Context.Value.Kind);
        Assert.Equal("BothNull", inheritedNull.ParentComparison);
        Assert.Contains("均为空", inheritedNull.ParentEvidence);

        var bound = await fixture.DataContext("boundContext");
        Assert.True(bound.ValueEvidence.IsExpression);
        Assert.Contains("Item", bound.Context.Value.Type ?? "");
        Assert.Equal("Different", bound.ParentComparison);

        // 样式来源与父级身份比较分开：来源是 Style，父级引用却是同一对象。
        var styled = await fixture.DataContext("styledContext");
        Assert.Equal("Style", styled.Source);
        Assert.Equal("SameReference", styled.ParentComparison);
        Assert.Contains("同一对象", styled.ParentEvidence);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task DataContextEvidenceCoversPopupAndChildWindow(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);

        await fixture.Action("openPopup", "invoke");
        var popup = await fixture.DataContext("popupBox", allRoots: true);
        Assert.Equal("Inherited", popup.Source);
        Assert.Equal("SameReference", popup.ParentComparison);
        Assert.Contains("同一对象", popup.ParentEvidence);

        await fixture.Action("openChild", "invoke");
        var child = await fixture.DataContext("childBox", allRoots: true);
        Assert.Equal("Inherited", child.Source);
        Assert.Equal("SameReference", child.ParentComparison);
        Assert.Contains("同一对象", child.ParentEvidence);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task RuntimeInspectionRejectsUnknownNodes(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);

        var dataContext = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentDataContextResult>(AgentProtocol.MethodDataContext, new AgentDataContextRequest(999999)));
        Assert.Equal(AgentOutcome.Failed, dataContext.Outcome);
        // 运行时诊断方法的失败细节按类型名脱敏（与 Core 的错误收敛一致），不回显节点消息。
        Assert.Contains(nameof(AgentException), dataContext.Message);

        var command = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Inspect(new(NodeId: 999999)));
        Assert.Equal(AgentOutcome.Failed, command.Outcome);
        Assert.Contains(nameof(AgentException), command.Message);

        var inspection = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentObjectInspectResult>(AgentProtocol.MethodObjectInspect,
                new AgentObjectInspectRequest(NodeId: 999999)));
        Assert.Contains(nameof(AgentException), inspection.Message);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ObjectInspectionReturnsControlEntryNotDataContextAlias(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");

        var inspected = await fixture.Invoke<AgentObjectInspectResult>(AgentProtocol.MethodObjectInspect,
            new AgentObjectInspectRequest(NodeId: probe.Id));
        Assert.Equal("Inspected", inspected.State);
        Assert.Contains("ProbeCommandButton", inspected.Type!.Name);
        Assert.DoesNotContain("Model", inspected.Type.Name);
        Assert.False(string.IsNullOrEmpty(inspected.Module!.Mvid));
        Assert.NotNull(inspected.Self!.Reference);
        Assert.Contains("CountingCommand", inspected.Capabilities!.CommandProperties);

        var read = await fixture.Invoke<AgentObjectReadResult>(AgentProtocol.MethodObjectRead,
            new AgentObjectReadRequest(inspected.Self.Reference!, Path: "Content"));
        Assert.Equal("Probe", read.Value!.Value.Value);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task DataContextWatchRecordsRealSwitch(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var node = await fixture.FindNode("watchContextBox");

        var watch = fixture.Watch(new AgentObjectWatchRequest(
            NodeId: node.Id, Kind: "datacontext", DurationMilliseconds: 2500));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await fixture.Action("switchContextButton", "invoke");
        var result = await watch;

        Assert.Equal("datacontext", result.Kind);
        Assert.Equal(node.Id, result.NodeId);
        Assert.Equal("Elapsed", result.StopReason);
        Assert.Equal("Removed", result.Cleanup);
        Assert.Equal(AgentDiagnosticLabels.Object, result.Initial.Kind);
        Assert.True(result.Total >= 1, $"Total={result.Total}，DataContext 切换应被记录。");
        Assert.Contains(result.Changes, change => change.OldValue is not null && change.NewValue is not null);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ChangedAssociationsRejectExecutionWithoutBusinessWork(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);

        // QA §18：prepare 后由应用改变 CommandParameter → AssociationChanged，业务计数不变。
        // 同步派发（raise-click）：invoke 走 InvokePattern 的异步排队，与下一条请求存在竞态。
        var parameterTicket = await fixture.Inspect(new(NodeId: (await fixture.FindNode("parameterButton")).Id,
            PrepareExecution: true));
        Assert.Equal("param-0", parameterTicket.Commands.Single().Parameter.Value.Value);
        await fixture.Action("changeParameterButton", "raise-click");
        var parameter = await fixture.Execute(parameterTicket.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, parameter.Outcome);
        Assert.Equal("AssociationChanged", parameter.Stage);
        Assert.Equal("param:none", await fixture.Value("paramRead"));

        // 真实路由：prepare 后由应用改变 CommandTarget → 路由目标关联失效。
        var routedTicket = await fixture.Inspect(new(NodeId: (await fixture.FindNode("routedButton")).Id,
            PrepareExecution: true));
        await fixture.Action("changeTargetButton", "raise-click");
        var routed = await fixture.Execute(routedTicket.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, routed.Outcome);
        Assert.Equal("AssociationChanged", routed.Stage);
        Assert.Equal("routed:none", await fixture.Value("routedRead"));

        // 候选槽：prepare 后由应用替换自定义命令属性实例 → 候选关联失效。
        var probe = await fixture.FindNode("probeButton");
        var propertyTicket = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            ParameterMode: "null", PrepareExecution: true));
        await fixture.Action("swapCountingButton", "raise-click");
        var property = await fixture.Execute(propertyTicket.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, property.Outcome);
        Assert.Equal("AssociationChanged", property.Stage);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task PreparedControlCommandIsRejectedAfterItsOwnerLeavesTheUiTree(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var button = await fixture.FindNode("saveButton");
        var prepared = await fixture.Inspect(new(NodeId: button.Id, Name: "Command", PrepareExecution: true));

        await fixture.Action("detachCommandTargetButton", "raise-click");
        var executed = await fixture.Execute(prepared.Ticket!);

        Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
        Assert.Equal("Detached", executed.Stage);
        Assert.Equal("save:none", await fixture.Value("saveRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ControlCommandIsNotExecutedWhenCanExecuteDetachesItsOwner(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var button = await fixture.FindNode("detachDuringCanExecuteButton");
        var prepared = await fixture.Inspect(new(NodeId: button.Id, Name: "Command", PrepareExecution: true));

        var executed = await fixture.Execute(prepared.Ticket!);

        Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
        Assert.Equal("Detached", executed.Stage);
        Assert.Equal("detach-during:0", await fixture.Value("detachDuringCanExecuteRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 命令属性getter按准备一次与消费重核两次计数(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");

        // 缺省发现与仅按名发现都不读 getter、不调用 CanExecute。
        await fixture.Inspect(new(NodeId: probe.Id));
        await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand"));
        Assert.Equal("getter:0", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));

        // prepare 只读 getter 一次，不调用 CanExecute。
        var prepared = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            ParameterMode: "null", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));

        // 消费：入口重核 + Execute 前重核各读一次，CanExecute 与 Execute 各恰好一次。
        var executed = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
        Assert.Equal("ExecuteReturned", executed.Stage);
        Assert.Equal("getter:3", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:1", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:1", await fixture.Value("probeExecRead"));

        // 票据一次性：重放不再读 getter、不再调用 CanExecute、不再执行业务。
        var replay = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, replay.Outcome);
        Assert.Equal("TicketUnavailable", replay.Stage);
        Assert.Equal("getter:3", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:1", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:1", await fixture.Value("probeExecRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task prepare后实例漂移在消费重核时拒绝执行业务(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        var prepared = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            ParameterMode: "null", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));

        await fixture.Action("swapCountingButton", "raise-click");
        var executed = await fixture.Execute(prepared.Ticket!);

        // 入口重核读到新实例即失配：读取计入一次，CanExecute 与业务都不执行。
        Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
        Assert.Equal("AssociationChanged", executed.Stage);
        Assert.Equal("getter:2", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task CanExecute内替换候选实例在重核时拒绝执行业务(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        var prepared = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            ParameterMode: "null", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));

        await fixture.Action("probeArmCanExecuteSwapButton", "raise-click");
        var executed = await fixture.Execute(prepared.Ticket!);

        // CanExecute 恰好一次并当场替换实例：Execute 前的重核按关联变化拒绝，业务不执行。
        Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
        Assert.Equal("AssociationChanged", executed.Stage);
        Assert.Equal("getter:3", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:1", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task getter异常时主动查询与消费都不执行业务(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        var prepared = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            ParameterMode: "null", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));

        // 消费重核时 getter 抛错：尝试计数入账、成功读数保留，CanExecute 与业务不执行。
        await fixture.Action("probeArmThrowButton", "raise-click");
        var executed = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
        Assert.Equal("attempt:2", await fixture.Value("probeAttemptRead"));
        Assert.Equal("getter:1", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));

        // 主动查询时 getter 抛错：候选不可读，不构成已确认槽（无票据、无 CanExecute）。
        await fixture.Action("probeArmThrowButton", "raise-click");
        var error = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
                CanExecute: true, ParameterMode: "null", PrepareExecution: true)));
        Assert.Equal(AgentOutcome.Rejected, error.Outcome);
        Assert.Contains("命令槽", error.Message);
        Assert.Equal("attempt:3", await fixture.Value("probeAttemptRead"));
        Assert.Equal("getter:1", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));

        // 失败尝试不破坏成功计数：下一次成功读取从原成功数继续，CanExecute 如实查询。
        var recovered = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            CanExecute: true, ParameterMode: "null"));
        Assert.Equal("CanExecuteReturned", recovered.QueryOutcome);
        Assert.True(recovered.CanExecute);
        Assert.Equal("attempt:4", await fixture.Value("probeAttemptRead"));
        Assert.Equal("getter:2", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:1", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 阻塞getter超时按OutcomeUnknown保守判定且禁止后续调用(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        var prepared = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            ParameterMode: "null", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        await fixture.Action("probeArmBlockButton", "raise-click");

        // 已开始（请求已进入 Agent 连接）但客户端超时 → OutcomeUnknown，不自动重试。
        var started = fixture.Execute(prepared.Ticket!, timeoutSeconds: 2);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        // 未开始（实例调用闸门被占用，请求未进入连接）→ NotExecuted。
        var notStarted = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Execute(prepared.Ticket!, timeoutSeconds: 1));
        Assert.Equal(AgentOutcome.NotExecuted, notStarted.Outcome);
        var unknown = await Assert.ThrowsAsync<AgentCallException>(() => started);
        Assert.Equal(AgentOutcome.OutcomeUnknown, unknown.Outcome);

        // 阻塞读取最终完成并计数，但截止时间已过：CanExecute 与业务都未执行。
        Assert.Equal("getter:2", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));

        // 票据已被取走：后续调用被禁止，业务计数不再变化。
        var replay = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, replay.Outcome);
        Assert.Equal("TicketUnavailable", replay.Stage);
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ui_action命令在属性读取期间截止后不进入CanExecute与Execute(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        await fixture.Action("probeArmBlockButton", "raise-click");

        // 按名定位读取非 DP 命令属性，该读取阻塞 4s；请求截止先到，客户端只等到截止（OutcomeUnknown）。
        var deadline = DateTime.UtcNow.AddSeconds(2);
        var error = await Assert.ThrowsAsync<AgentCallException>(() =>
            AgentClient.InvokeUntilAsync<AgentActionResult>(fixture.Instance, AgentProtocol.MethodAction,
                new AgentActionRequest(probe.Id, "command", null, 0, null, "CountingCommand"),
                deadline, TestContext.Current.CancellationToken));
        Assert.Equal(AgentOutcome.OutcomeUnknown, error.Outcome);

        // 读取返回后，动作通道在进入 CanExecute 前按截止/取消中止：只留 getter 读数。
        await WaitValue("probeReads", "getter:1");
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));

        async Task WaitValue(string id, string expected)
        {
            var until = DateTime.UtcNow.AddSeconds(15);
            var last = "";
            while (DateTime.UtcNow < until)
            {
                last = await fixture.Value(id);
                if (string.Equals(last, expected, StringComparison.Ordinal)) return;
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            Assert.Fail($"节点 {id} 未在 15s 内变为「{expected}」。最近：{last}");
        }
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 脱树消费在读取getter前中止且主动查询按Detached拒绝(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        var prepared = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            ParameterMode: "null", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));

        await fixture.Action("detachProbeButton", "raise-click");
        var executed = await fixture.Execute(prepared.Ticket!);

        // 附件判定先于 getter 读取：脱树后不再读属性，CanExecute 与业务都不执行。
        Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
        Assert.Equal("Detached", executed.Stage);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));

        // 主动 CanExecute/prepare：已脱树 → QueryOutcome=Detached、无票据、无 CanExecute。
        var active = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            CanExecute: true, ParameterMode: "null", PrepareExecution: true));
        Assert.Equal("Detached", active.QueryOutcome);
        Assert.Null(active.Ticket);
        Assert.Null(active.CanExecute);
        Assert.Empty(active.Commands);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));

        // ui_action verb=command 对已脱树控件同样拒绝（EnsureOperable 先于任何命令读取/执行）。
        var actionError = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction,
                new AgentActionRequest(probe.Id, "command", null, 0, null, null)));
        Assert.Equal(AgentOutcome.Rejected, actionError.Outcome);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task getter读取内脱树后消费按Detached中止(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        var prepared = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            ParameterMode: "null", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));

        await fixture.Action("probeArmDetachReadButton", "raise-click");
        var executed = await fixture.Execute(prepared.Ticket!);

        // 读取本身完成并计数，但读取后的附件复核发现脱树 → 中止，CanExecute 与业务都不执行。
        Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
        Assert.Equal("Detached", executed.Stage);
        Assert.Equal("getter:2", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 同根脱树后重新挂载旧票据仍执行(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var button = await fixture.FindNode("saveButton");
        var prepared = await fixture.Inspect(new(NodeId: button.Id, Name: "Command", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        Assert.Equal("save:none", await fixture.Value("saveRead"));

        await fixture.Action("detachCommandTargetButton", "raise-click");
        await fixture.Action("reattachCommandTargetButton", "raise-click");
        var back = await fixture.FindNode("saveButton");
        Assert.Equal(button.Id, back.Id);

        // 同一对象回到同一根：仅比较当前根，旧票据照常执行。
        var executed = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
        Assert.Equal("ExecuteReturned", executed.Stage);
        Assert.Equal("save:1", await fixture.Value("saveRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 跨子窗口迁移后旧票据按根变化拒绝且新根可执行(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var button = await fixture.FindNode("saveButton");
        var prepared = await fixture.Inspect(new(NodeId: button.Id, Name: "Command", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);

        await fixture.Action("openChild", "raise-click");
        await fixture.Action("migrateToChildButton", "raise-click");
        var executed = await fixture.Execute(prepared.Ticket!);

        // 跨 PresentationSource：旧票据按根变化拒绝，业务不执行。
        Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
        Assert.Equal("AttachmentChanged", executed.Stage);
        Assert.Equal("save:none", await fixture.Value("saveRead"));

        // 新根上重新准备的票据照常执行。
        var migrated = await fixture.FindNode("saveButton", allRoots: true);
        var fresh = await fixture.Inspect(new(NodeId: migrated.Id, Name: "Command", PrepareExecution: true));
        Assert.NotNull(fresh.Ticket);
        var ok = await fixture.Execute(fresh.Ticket!);
        Assert.Equal(AgentOutcome.Dispatched, ok.Outcome);
        Assert.Equal("ExecuteReturned", ok.Stage);
        Assert.Equal("save:1", await fixture.Value("saveRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 弹层内命令真实执行且关闭后按脱树拒绝(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        await fixture.Action("openPopup", "raise-click");
        var popupSave = await fixture.FindNode("popupSaveButton", allRoots: true);
        var prepared = await fixture.Inspect(new(NodeId: popupSave.Id, Name: "Command", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);

        // Popup 根上签发并消费：附件判定不误伤有效弹层。
        var executed = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
        Assert.Equal("ExecuteReturned", executed.Stage);
        Assert.Equal("popup:1", await fixture.Value("popupCommandRead"));

        // 关闭弹层：子内容脱离独立 PresentationSource，旧票据与主动查询都按脱树拒绝。
        var second = await fixture.Inspect(new(NodeId: popupSave.Id, Name: "Command", PrepareExecution: true));
        Assert.NotNull(second.Ticket);
        await fixture.Action("closePopup", "raise-click");
        // 关闭收尾可能延迟：先用主动查询探测 popupCommand 的 PresentationSource 已为 null
        //（即 QueryOutcome=Detached），再消费原票据；探测不消耗票据、不改变业务读数。
        await fixture.WaitForCommandDetached(popupSave.Id, "Command");
        var afterClose = await fixture.Execute(second.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, afterClose.Outcome);
        Assert.Equal("Detached", afterClose.Stage);
        var active = await fixture.Inspect(new(NodeId: popupSave.Id, Name: "Command", CanExecute: true));
        Assert.Equal("Detached", active.QueryOutcome);
        Assert.Null(active.Ticket);
        Assert.Equal("popup:1", await fixture.Value("popupCommandRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 子窗口命令在窗口关闭后按脱树拒绝(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        await fixture.Action("openChild", "raise-click");
        var childButton = await fixture.FindNode("childCommandButton", allRoots: true);
        var prepared = await fixture.Inspect(new(NodeId: childButton.Id, Name: "Command", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        var executed = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
        Assert.Equal("ExecuteReturned", executed.Stage);
        Assert.Equal("child:1", await fixture.Value("childCommandRead"));

        var second = await fixture.Inspect(new(NodeId: childButton.Id, Name: "Command", PrepareExecution: true));
        Assert.NotNull(second.Ticket);
        await fixture.Action("closeChild", "raise-click", allRoots: true);
        var afterClose = await fixture.Execute(second.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, afterClose.Outcome);
        Assert.Equal("Detached", afterClose.Stage);
        var active = await fixture.Inspect(new(NodeId: childButton.Id, Name: "Command", CanExecute: true));
        Assert.Equal("Detached", active.QueryOutcome);
        Assert.Null(active.Ticket);
        Assert.Equal("child:1", await fixture.Value("childCommandRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 独立CLR引用在控件脱树后仍可查询与执行(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var button = await fixture.FindNode("saveButton");
        var listing = await fixture.Inspect(new(NodeId: button.Id));
        var reference = Assert.Single(listing.Commands).Command.Reference;
        Assert.NotNull(reference);

        await fixture.Action("detachCommandTargetButton", "raise-click");

        // 引用路径不带控件节点：脱树后 CanExecute 仍如实查询。
        var queried = await fixture.Inspect(new(Reference: reference!, CanExecute: true, ParameterMode: "null"));
        Assert.Equal("CanExecuteReturned", queried.QueryOutcome);
        Assert.True(queried.CanExecute);
        Assert.Null(queried.Ticket);

        // 独立对象票据照常执行：普通 ICommand 的引用命令保留。
        var prepared = await fixture.Inspect(new(Reference: reference!, ParameterMode: "null", PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        var executed = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
        Assert.Equal("ExecuteReturned", executed.Stage);
        Assert.Equal("save:1", await fixture.Value("saveRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task CanExecute为false时查询如实拒绝且不执行业务(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var button = await fixture.FindNode("rejectCommandButton");

        var queried = await fixture.Inspect(new(NodeId: button.Id, Name: "Command",
            CanExecute: true, PrepareExecution: true));
        Assert.Equal("CanExecuteReturned", queried.QueryOutcome);
        Assert.False(queried.CanExecute);
        Assert.NotNull(queried.Ticket);
        Assert.Equal("reject:none", await fixture.Value("rejectCommandRead"));

        var executed = await fixture.Execute(queried.Ticket!);
        Assert.Equal(AgentOutcome.Rejected, executed.Outcome);
        Assert.Equal("CanExecuteRejected", executed.Stage);
        Assert.False(executed.CanExecute);
        Assert.Equal("reject:none", await fixture.Value("rejectCommandRead"));

        // 纯查询路径同样如实为 false，且不签发票据。
        var activeOnly = await fixture.Inspect(new(NodeId: button.Id, Name: "Command", CanExecute: true));
        Assert.False(activeOnly.CanExecute);
        Assert.Null(activeOnly.Ticket);
        Assert.Equal("reject:none", await fixture.Value("rejectCommandRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ui_action在CanExecute内脱树后于Execute前中止(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        Assert.Equal("getter:0", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:0", await fixture.Value("probeCanRead"));

        await fixture.Action("probeArmCanExecuteDetachButton", "raise-click");
        var error = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction,
                new AgentActionRequest(probe.Id, "command", null, 0, null, "CountingCommand")));

        // 执行路径读取命令槽、查询 CanExecute 触发脱树 → Execute 前中止。
        // 服务端将目标抛出的 AgentOperationException 映射为 Rejected（前置条件拒绝）。
        Assert.Equal(AgentOutcome.Rejected, error.Outcome);
        Assert.Equal("getter:1", await fixture.Value("probeReads"));
        Assert.Equal("probe-can:1", await fixture.Value("probeCanRead"));
        Assert.Equal("probe-exec:0", await fixture.Value("probeExecRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task TreeEnumerationNeverReadsCustomCommandPropertyGetters(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);

        var probe = await fixture.FindNode("probeButton");
        Assert.Contains("command", probe.Patterns ?? "");
        Assert.Contains("Command", probe.Commands!);
        Assert.Contains("CountingCommand", probe.Commands!);
        Assert.Equal("getter:0", await fixture.Value("probeReads"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task CommandInspectionCoversDpAndCustomPropertySlots(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");

        // 默认（未命名）命令检查只读框架槽：不遍历、不执行任何 CLR 属性 getter。
        var listed = await fixture.Inspect(new(NodeId: probe.Id));
        var dpSlot = Assert.Single(listed.Commands);
        var namedDiscovery = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand"));
        Assert.Empty(namedDiscovery.Commands);
        Assert.Equal("Command", dpSlot.Name);
        Assert.Equal("ICommand", dpSlot.Mechanism);
        Assert.Equal("probe-parameter", dpSlot.Parameter.Value.Value);
        Assert.Equal("NotApplicable", dpSlot.TargetEvidence);
        Assert.Null(dpSlot.Target);
        Assert.Equal("getter:0", await fixture.Value("probeReads"));

        // 显式名字 + CanExecute/prepare 走主动路径：仅按名字读取对应非 DP 属性；缺参数证据仍要求显式参数形式。
        var rejected = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand", CanExecute: true, PrepareExecution: true)));
        Assert.Equal(AgentOutcome.Rejected, rejected.Outcome);
        Assert.Contains("参数", rejected.Message);
        Assert.NotEqual("getter:0", await fixture.Value("probeReads"));

        // 主动路径 + 显式参数形式：候选槽可查询 CanExecute（与默认路径区分）。
        var queried = await fixture.Inspect(new(NodeId: probe.Id, Name: "CountingCommand",
            CanExecute: true, ParameterMode: "null"));
        var propertySlot = Assert.Single(queried.Commands);
        Assert.Equal("CountingCommand", propertySlot.Name);
        Assert.Equal("ICommand", propertySlot.Mechanism);
        Assert.Equal("ExplicitNull", queried.ParameterEvidence);
        Assert.True(queried.CanExecute);

        // DP 候选存在但当前无值：不构成已确认槽。
        var none = await fixture.Inspect(new(NodeId: (await fixture.FindNode("nullCommandButton")).Id));
        Assert.Empty(none.Commands);
        Assert.Equal("Unknown", none.ParameterEvidence);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task FormerSensitivePathsKeepRawValues(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var readsBefore = await fixture.Value("apiKeyReads");

        // 普通参数保持明文。
        var save = (await fixture.Inspect(new(NodeId: (await fixture.FindNode("saveButton")).Id))).Commands.Single();
        Assert.Equal("save-parameter", save.Parameter.Value.Value);
        Assert.Equal(readsBefore, await fixture.Value("apiKeyReads"));

        // 名为 ApiKey 的绑定路径不再触发内容/名称屏蔽：参数值原样可观测。
        var api = (await fixture.Inspect(new(NodeId: (await fixture.FindNode("apiKeyButton")).Id))).Commands.Single();
        Assert.Equal("Scalar", api.Parameter.Value.Kind);
        Assert.Equal("plain-api-key-not-a-token", api.Parameter.Value.Value);
        Assert.Equal(readsBefore, await fixture.Value("apiKeyReads"));

        // 敏感路径绑定在祖先、子级继承：子级与父级上下文均返回原值。
        var inherited = await fixture.DataContext("inheritedSecretContext");
        Assert.Equal("Inherited", inherited.Source);
        Assert.Equal("Scalar", inherited.Context.Value.Kind);
        Assert.Equal("plain-api-key-not-a-token", inherited.Context.Value.Value);
        Assert.Equal("SameReference", inherited.ParentComparison);
        Assert.Equal("Scalar", inherited.ParentContext!.Value.Kind);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task PreparedTicketExecutesRealCommandOnce(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var prepared = await fixture.Inspect(new(NodeId: (await fixture.FindNode("saveButton")).Id, PrepareExecution: true));
        var slot = prepared.Commands.Single();
        Assert.NotNull(prepared.Ticket);
        Assert.Equal("ControlCurrent", prepared.ParameterEvidence);
        Assert.Equal("save:none", await fixture.Value("saveRead"));

        // 普通 ICommand 的执行身份来自真实接口映射（不是接口声明本身）。
        Assert.Equal("Execute", slot.ExecuteMethod?.Name);
        Assert.Contains("ProbeCommand", slot.ExecuteMethod?.DeclaringType ?? "");
        Assert.False(string.IsNullOrEmpty(slot.ExecuteMethod?.Token));

        var executed = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
        Assert.Equal("ExecuteReturned", executed.Stage);
        Assert.Equal("save:1", await fixture.Value("saveRead"));

        var replay = await fixture.Execute(prepared.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, replay.Outcome);
        Assert.Equal("TicketUnavailable", replay.Stage);
        Assert.Equal("save:1", await fixture.Value("saveRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task RoutedCommandUsesExplicitTargetAndDefaultRouting(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);

        var routed = await fixture.Inspect(new(NodeId: (await fixture.FindNode("routedButton")).Id,
            CanExecute: true, PrepareExecution: true));
        var routedInfo = routed.Commands.Single();
        Assert.Equal("RoutedCommand", routedInfo.Mechanism);
        Assert.Equal("ExplicitCommandTarget", routedInfo.TargetEvidence);
        Assert.NotNull(routedInfo.Target);
        Assert.True(routed.CanExecute);
        Assert.NotNull(routed.Ticket);
        // 执行身份是公开两参 Execute（带路由目标），不是接口单参的焦点回退实现。
        Assert.Equal("Execute", routedInfo.ExecuteMethod?.Name);
        Assert.Contains("RoutedCommand", routedInfo.ExecuteMethod?.DeclaringType ?? "");
        Assert.Equal(AgentOutcome.Dispatched, (await fixture.Execute(routed.Ticket!)).Outcome);
        Assert.Equal("routed:executed", await fixture.Value("routedRead"));

        var fallback = await fixture.Inspect(new(NodeId: (await fixture.FindNode("defaultRoutedButton")).Id,
            CanExecute: true, PrepareExecution: true));
        var fallbackInfo = fallback.Commands.Single();
        Assert.Equal("RoutedCommand", fallbackInfo.Mechanism);
        Assert.Equal("ElementDefaultTarget", fallbackInfo.TargetEvidence);
        Assert.NotNull(fallbackInfo.Target);
        Assert.True(fallback.CanExecute);
        Assert.Equal(AgentOutcome.Dispatched, (await fixture.Execute(fallback.Ticket!)).Outcome);
        Assert.Equal("default:executed", await fixture.Value("defaultRoutedRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task RoutedCommandRequiresItsContentElementTargetToRemainAttached(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var owner = await fixture.FindNode("routeLifecycleOwner");

        // 正向路径：有效 Run 根上签发并真实执行。
        // WPF CommandBinding.OnExecuted 会先 CheckCanExecute：Execute 路由内额外查询一次，
        // 累计为 查询 2（消费前显式 CanExecute 1 + 路由内 1）、执行 1。
        var positive = await fixture.Inspect(new(NodeId: owner.Id, PrepareExecution: true));
        Assert.NotNull(positive.Ticket);
        Assert.Equal(AgentOutcome.Dispatched, (await fixture.Execute(positive.Ticket!)).Outcome);
        Assert.Equal("route:2:1", await fixture.Value("routeLifecycleRead"));

        // 再签一张：目标脱树后旧票据按 TargetDetached 拒绝，累计保持不变（零 Execute、零新增查询）。
        var prepared = await fixture.Inspect(new(NodeId: owner.Id, PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);

        await fixture.Action("detachRouteLifecycleTarget", "raise-click");
        var detached = await fixture.Execute(prepared.Ticket!);

        Assert.Equal(AgentOutcome.NotExecuted, detached.Outcome);
        Assert.Equal("TargetDetached", detached.Stage);
        Assert.Equal("route:2:1", await fixture.Value("routeLifecycleRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task RoutedCommandCanExecuteDetachingItsContentElementTargetPreventsExecute(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var owner = await fixture.FindNode("routeLifecycleOwner");
        var prepared = await fixture.Inspect(new(NodeId: owner.Id, PrepareExecution: true));
        Assert.NotNull(prepared.Ticket);
        await fixture.Action("armRouteLifecycleDetach", "raise-click");

        var detached = await fixture.Execute(prepared.Ticket!);

        Assert.Equal(AgentOutcome.NotExecuted, detached.Outcome);
        Assert.Equal("TargetDetached", detached.Stage);
        Assert.Equal("route:1:0", await fixture.Value("routeLifecycleRead"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task StandaloneRoutedCommandStopsBeforeImplicitFocusRouting(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var discovered = await fixture.Inspect(new(NodeId: (await fixture.FindNode("routedButton")).Id));
        var command = discovered.Commands.Single();
        Assert.Equal("RoutedCommand", command.Mechanism);
        var reference = command.Command.Reference;
        Assert.NotNull(reference);

        // 独立对象引用没有路由目标：元数据照常给出，但 CanExecute/准备执行停在 TargetUnsupported、无票据。
        var direct = await fixture.Inspect(new(Reference: reference!, CanExecute: true,
            ParameterMode: "null", PrepareExecution: true));
        Assert.Equal("TargetUnsupported", direct.QueryOutcome);
        Assert.Null(direct.Ticket);
        Assert.Null(direct.CanExecute);
        Assert.Equal("ExplicitNull", direct.ParameterEvidence);
        var directInfo = direct.Commands.Single();
        Assert.Equal("RoutedCommand", directInfo.Mechanism);
        Assert.Equal("Execute", directInfo.ExecuteMethod?.Name);
        Assert.Contains("RoutedCommand", directInfo.ExecuteMethod?.DeclaringType ?? "");
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task CommandExecutionFailureReportsTypeAndMessage(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);

        var error = await Assert.ThrowsAsync<AgentCallException>(() => fixture.Action("throwButton", "command"));
        Assert.Equal(AgentOutcome.Failed, error.Outcome);
        Assert.Contains(nameof(InvalidOperationException), error.Message);
        Assert.Contains("business-secret-message", error.Message);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task WpfAgentAdvertisesRuntimeInspectionCapabilities(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        foreach (var method in new[]
        {
            AgentProtocol.MethodDataContext, AgentProtocol.MethodObjectInspect, AgentProtocol.MethodObjectRead,
            AgentProtocol.MethodObjectWatch, AgentProtocol.MethodCommandInspect, AgentProtocol.MethodCommandExecute,
        })
        {
            Assert.Contains(method, fixture.Instance.Capabilities);
        }
    }

    private sealed class Fixture(Process process, AgentInstance instance) : IDisposable
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public AgentInstance Instance { get; } = instance;

        public static async Task<Fixture> StartAsync(string framework)
        {
            // 与 build-binding-diagnostic-fixtures.ps1 的 -ArtifactsPath 布局一致；启动前经来源收据拒绝缺证/陈旧产物。
            var exe = BindingFixtureProvenance.RequireVerifiedExe(
                $"wpf/{framework}",
                $"wpf/{framework}/bin/WpfBindingDiagnosticSample/release_{framework}/WpfBindingDiagnosticSample.exe");
            var process = Process.Start(new ProcessStartInfo(exe)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("FIXTURE-OUT: " + e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("FIXTURE-ERR: " + e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                for (var i = 0; i < 100 && !process.HasExited; i++)
                {
                    var instance = AgentClient.Discover().SingleOrDefault(item => item.Pid == process.Id);
                    if (instance is not null)
                    {
                        Assert.Equal("WPF", instance.Framework);
                        return new Fixture(process, instance);
                    }
                    await Task.Delay(100, Token);
                }
                throw new InvalidOperationException($"WPF {framework} 夹具未发布 Agent 实例。");
            }
            catch
            {
                DisposeProcess(process);
                throw;
            }
        }

        public Task<T> Invoke<T>(string method, object request, int timeoutSeconds = 8)
            => AgentClient.InvokeAsync<T>(Instance, method, request, timeoutSeconds, Token);

        public async Task<AgentNode> FindNode(string id, bool allRoots = false)
        {
            var request = new AgentFindRequest(null, null, null, id, 200, 30, null, AgentTreeKind.Visual, allRoots);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var result = await Invoke<AgentFindResult>(AgentProtocol.MethodFind, request);
                var match = result.Nodes.SingleOrDefault(node => node.AutomationId == id);
                if (match is not null) return match;
                await Task.Delay(100, Token);
            }
            throw new InvalidOperationException($"WPF 夹具未找到 {id}。");
        }

        /// <summary>有界等待：主动命令查询按控件 PresentationSource 判定为 Detached（探测不消耗票据）。</summary>
        public async Task WaitForCommandDetached(int nodeId, string name)
        {
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var probed = await Inspect(new(NodeId: nodeId, Name: name, CanExecute: true));
                if (probed.QueryOutcome == "Detached") return;
                await Task.Delay(100, Token);
            }
            throw new InvalidOperationException($"节点 {nodeId} 的命令在超时内未脱离 PresentationSource。");
        }

        public async Task<AgentDataContextResult> DataContext(string id, bool allRoots = false)
            => await Invoke<AgentDataContextResult>(AgentProtocol.MethodDataContext,
                new AgentDataContextRequest((await FindNode(id, allRoots)).Id));

        public Task<AgentCommandInspectResult> Inspect(AgentCommandInspectRequest request)
            => Invoke<AgentCommandInspectResult>(AgentProtocol.MethodCommandInspect, request);

        public Task<AgentCommandExecutionResult> Execute(string ticket, int timeoutSeconds = 8)
            => Invoke<AgentCommandExecutionResult>(AgentProtocol.MethodCommandExecute,
                new AgentCommandExecuteRequest(ticket), timeoutSeconds);

        public Task<AgentObjectWatchResult> Watch(AgentObjectWatchRequest request)
            => Invoke<AgentObjectWatchResult>(AgentProtocol.MethodObjectWatch, request);

        public async Task<string> Value(string id)
            => (await Invoke<AgentGetResult>(AgentProtocol.MethodGet,
                new AgentGetRequest((await FindNode(id)).Id, "value"))).Value;

        public async Task<AgentActionResult> Action(string id, string verb, bool allRoots = false)
            => await Invoke<AgentActionResult>(AgentProtocol.MethodAction,
                new AgentActionRequest((await FindNode(id, allRoots)).Id, verb, null, 0, null, null));

        public void Dispose() => DisposeProcess(process);

        private static void DisposeProcess(Process process)
        {
            using (process)
            {
                try
                {
                    if (process.HasExited) return;
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
        }
    }
}
