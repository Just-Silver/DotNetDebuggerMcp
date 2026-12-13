using System.Diagnostics;
using SharpSight.Agent.Core;
using SharedTestSupport;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 02 Avalonia 运行时对象检查真实业务回归（CI 五版本分片按本类名引用）。
/// 夹具复用 Phase 01 的 AvaloniaBindingSample（11.3.0/12.0.0/12.2.1，SHARPSIGHT_BINDING_FIXTURES），
/// 断言只走公开 IPC DTO：
/// ① data-context 的值来源（Inherited/LocalValue/Style/+Expression）与真实父级比较（逻辑父链引用身份），
///    祖先敏感 DataContext 路径保守屏蔽、弹层/窗口边界；
/// ② object-inspect/read 按节点取控件 CLR 对象、按 data-context 引用取业务对象，主动读取带机制证据；
/// ③ object-watch 节点域必须 kind=datacontext（框架事件携带值），引用域走业务 INPC（只记属性名）；
/// ④ command-inspect/execute 的公开 StyledProperty 槽证据、一次性票据、CanExecute 显式选择、
///    敏感整槽屏蔽、ParameterKnown 与候选槽边界；ui_action 显式执行保留原能力且只回异常类型名。
/// ⑤ 命令附件（根）判定：主动路径对已脱树控件回 Detached 且不发票据（真实 IPC 计数为证）、
///    票据消费按操作检查点的当前根（Detached/AttachmentChanged）、CanExecute 内脱树在 Execute 前中止、
///    同一根重挂允许旧票据、弹层/新窗口/引用（独立对象）命令保留执行；
/// ⑥ wait-sample 跟踪节点的附着判定：移出视觉树但保持强引用的节点按失效处理，不冒用其它节点。
/// </summary>
[Collection("UiTools")]
public sealed class AvaloniaRuntimeObjectTests
{
    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task DataContext_报告公开值来源与真实父级比较(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            Assert.Equal(avaloniaVersion, instance.FrameworkVersion);

            // 能力声明：宿主只凭 Features 判断能否调用运行时对象方法。
            Assert.Contains(AgentProtocol.MethodDataContext, instance.Capabilities);
            Assert.Contains(AgentProtocol.MethodObjectInspect, instance.Capabilities);
            Assert.Contains(AgentProtocol.MethodObjectRead, instance.Capabilities);
            Assert.Contains(AgentProtocol.MethodObjectWatch, instance.Capabilities);
            Assert.Contains(AgentProtocol.MethodCommandInspect, instance.Capabilities);
            Assert.Contains(AgentProtocol.MethodCommandExecute, instance.Capabilities);

            // 继承：无本地值、无表达式；父级为声明容器且同引用。
            var inherited = await DataContextAsync(instance, (await FindNodeAsync(instance, "nameBox")).Id);
            Assert.Equal("System.Object", inherited.DeclaredType);
            Assert.Equal("Inherited", inherited.Source);
            Assert.Equal("Inherited", inherited.ValueEvidence.Priority);
            Assert.Null(inherited.ValueEvidence.IsExpression);
            Assert.Equal("Object", inherited.Context.Value.Kind);
            Assert.Contains("SampleViewModel", inherited.Context.Value.Type ?? "");
            Assert.NotNull(inherited.Context.Reference);   // 业务对象发引用，供 inspect/read/watch 闭环
            Assert.Equal("Object", inherited.Control.Value.Kind);
            Assert.NotNull(inherited.ParentNodeId);
            Assert.Equal("LogicalParent", inherited.ParentEvidence);
            Assert.Equal("SameReference", inherited.ParentComparison);

            // 局部覆盖：LocalValue + 真实对象证据，与父级不同引用。
            var local = await DataContextAsync(instance, (await FindNodeAsync(instance, "dcOverrideBlock")).Id);
            Assert.Equal("LocalValue", local.Source);
            Assert.Equal("Object", local.Context.Value.Kind);
            Assert.Contains("ProfileInfo", local.Context.Value.Type ?? "");
            Assert.Equal("Object", local.ValueEvidence.Local.Kind);
            Assert.Equal("Different", local.ParentComparison);

            // 局部 null：LocalValue + Null 证据，父级非空 → Different。
            var nullLocal = await DataContextAsync(instance, (await FindNodeAsync(instance, "dcNullBlock")).Id);
            Assert.Equal("LocalValue", nullLocal.Source);
            Assert.Equal("Null", nullLocal.Context.Value.Kind);
            Assert.Equal("Null", nullLocal.ValueEvidence.Effective.Kind);
            Assert.Equal("Different", nullLocal.ParentComparison);

            // 样式来源：类选择器样式在三个目标版本都按 StyleTrigger 优先级报告、无本地 setter。
            var styled = await DataContextAsync(instance, (await FindNodeAsync(instance, "dcStyledBlock")).Id);
            Assert.Equal("StyleTrigger", styled.Source);
            Assert.Equal("StyleTrigger", styled.ValueEvidence.Priority);
            Assert.Equal("Scalar", styled.Context.Value.Kind);
            Assert.Equal("styled-context", styled.Context.Value.Value);
            Assert.Equal("Unset", styled.ValueEvidence.Local.Kind);
            Assert.Equal("Different", styled.ParentComparison);

            // 绑定来源：表达式存在且值可读；与父级对象比较仍然独立。
            var bound = await DataContextAsync(instance, (await FindNodeAsync(instance, "dcBoundBlock")).Id);
            Assert.Equal("LocalValue+Expression", bound.Source);
            Assert.True(bound.ValueEvidence.IsExpression);
            Assert.Equal("Scalar", bound.Context.Value.Kind);
            Assert.Equal("Alice", bound.Context.Value.Value);
            Assert.Equal("Different", bound.ParentComparison);

            // 无效节点：明确拒绝，不返回空结果。
            var missing = await ExpectDataContextErrorAsync(instance, 987654);
            Assert.Equal(AgentOutcome.Rejected, missing.Outcome);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task DataContext_弹层窗口边界与本地切换复检(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            // 弹层：内层容器的父级经 Popup 回到声明链，DataContext 同引用继承。
            var openPopup = await FindNodeAsync(instance, "openPopupButton");
            await ActionAsync(instance, new AgentActionRequest(openPopup.Id, "raise-click", null, 0, null, null));
            var popupPanel = await FindNodeAsync(instance, "popupPanel", allRoots: true);
            var popupDc = await DataContextAsync(instance, popupPanel.Id);
            Assert.Equal("PopupLogicalParent", popupDc.ParentEvidence);
            Assert.Equal("Inherited", popupDc.Source);
            Assert.Equal("SameReference", popupDc.ParentComparison);

            // 窗口根：无逻辑父级 → 比较 Unknown（不猜父对象）。
            var roots = await FindAsync(instance, null);
            var windowNode = roots.Nodes.First(n => n.Type == "Window");
            var windowDc = await DataContextAsync(instance, windowNode.Id);
            Assert.Null(windowDc.ParentEvidence);
            Assert.Equal("Unknown", windowDc.ParentComparison);
            Assert.Null(windowDc.ParentContext);
            Assert.Contains("MainWindow", windowDc.Control.Value.Type ?? "");

            // 本地切换：SameReference → Different → SameReference 的真实复检。
            var toggle = await FindNodeAsync(instance, "dcToggleButton");
            var child = await FindNodeAsync(instance, "dcChildBlock");
            var before = await DataContextAsync(instance, child.Id);
            Assert.Equal("Inherited", before.Source);
            Assert.Equal("SameReference", before.ParentComparison);
            await ActionAsync(instance, new AgentActionRequest(toggle.Id, "raise-click", null, 0, null, null));
            var changed = await DataContextAsync(instance, child.Id);
            Assert.Equal("LocalValue", changed.Source);
            Assert.Equal("Different", changed.ParentComparison);
            await ActionAsync(instance, new AgentActionRequest(toggle.Id, "raise-click", null, 0, null, null));
            var restored = await DataContextAsync(instance, child.Id);
            Assert.Equal("SameReference", restored.ParentComparison);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task DataContext_保留原值且不改写控件对象(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            // 宿主自身绑定 Former敏感段（Token，普通自由文本）：值原样可观测。
            var host = await FindNodeAsync(instance, "sensitiveDcHost");
            var hostDc = await DataContextAsync(instance, host.Id);
            Assert.Equal("LocalValue+Expression", hostDc.Source);
            Assert.Equal("Scalar", hostDc.Context.Value.Kind);
            Assert.Equal("ordinary-token-text", hostDc.Context.Value.Value);
            Assert.NotNull(hostDc.Context.Reference);
            Assert.Equal("Scalar", hostDc.ValueEvidence.Effective.Kind);
            // 控件对象本身照常可用。
            Assert.Equal("Object", hostDc.Control.Value.Kind);
            Assert.NotNull(hostDc.Control.Reference);

            // Inherited 子级共享同一对象：原值沿父链延续。
            var child = await FindNodeAsync(instance, "sensitiveDcChildBlock");
            var childDc = await DataContextAsync(instance, child.Id);
            Assert.Equal("Inherited", childDc.Source);
            Assert.Equal("Scalar", childDc.Context.Value.Kind);
            Assert.Equal("ordinary-token-text", childDc.Context.Value.Value);
            Assert.Equal("Scalar", childDc.ValueEvidence.Effective.Kind);
            // 比较基于原始对象身份，仍能证明同引用；父级上下文同样保留原值。
            Assert.Equal("SameReference", childDc.ParentComparison);
            Assert.Equal("Scalar", childDc.ParentContext!.Value.Kind);

            // PasswordChar 不再控制控件对象隐藏。
            var secretBox = await FindNodeAsync(instance, "secretBox");
            var secretInspect = await ObjectInspectAsync(instance, new(NodeId: secretBox.Id));
            Assert.Equal("Inspected", secretInspect.State);
            Assert.NotNull(secretInspect.Members);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 对象检查与主动读取按控件节点与上下文引用闭环(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            var dc = await DataContextAsync(instance, nameBox.Id);
            var vmRef = Assert.IsType<string>(dc.Context.Reference);

            // 按节点：对象是控件本身的 CLR 对象（不是 DataContext）。
            var control = await ObjectInspectAsync(instance, new(NodeId: nameBox.Id));
            Assert.Equal("Inspected", control.State);
            Assert.Contains("TextBox", control.Type!.Name);
            Assert.False(string.IsNullOrEmpty(control.Module!.Mvid));
            Assert.NotNull(control.Self!.Reference);
            Assert.Contains(control.Notes!, note => note.Contains("不执行属性 Getter"));
            // 继承成员超过单页上限：按分页游标查到目标属性（顺带验证受控分页）。
            var textMember = await FindMemberAsync(instance, nameBox.Id, "property", "Text");
            Assert.NotNull(textMember);
            Assert.Equal("Avalonia.Controls.TextBox", textMember!.DeclaringType);

            // 按引用：业务对象的声明形状与通知能力（元数据不读任何值）。
            var vm = await ObjectInspectAsync(instance, new(Reference: vmRef));
            Assert.Equal("Inspected", vm.State);
            Assert.Null(vm.NodeId);
            Assert.Contains("SampleViewModel", vm.Type!.Name);
            Assert.True(vm.Capabilities!.NotifyPropertyChanged);
            Assert.False(vm.Capabilities.NotifyCollectionChanged);
            Assert.False(vm.Capabilities.IsCommand);
            Assert.Contains(vm.Members!, m => m.Kind == "property" && m.Name == "Name");
            Assert.Contains(vm.Members!, m => m.Kind == "event" && m.Name == "PropertyChanged");

            // 主动读取：路径、索引、显式实例字段与缺失段各有机制证据。
            var city = await ObjectReadAsync(instance, new(vmRef, Path: "Profile.City"));
            Assert.Equal("Read", city.State);
            Assert.Equal("Path", city.Mechanism);
            Assert.Equal("Hangzhou", city.Value!.Value.Value);
            var tag = await ObjectReadAsync(instance, new(vmRef, Path: "Tags[1]"));
            Assert.Equal("beta", tag.Value!.Value.Value);
            var field = await ObjectReadAsync(instance, new(vmRef, Field: "_name"));
            Assert.Equal("Read", field.State);
            Assert.Equal("Field", field.Mechanism);
            Assert.Equal("Alice", field.Value!.Value.Value);
            Assert.Contains(field.Notes!, note => note.Contains("非公开"));
            var missing = await ObjectReadAsync(instance, new(vmRef, Path: "Profile.Nope"));
            Assert.Equal("MemberNotFound", missing.State);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 对象观察按节点数据上下文与引用属性分别建立(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var child = await FindNodeAsync(instance, "dcChildBlock");
            var toggle = await FindNodeAsync(instance, "dcToggleButton");

            // 节点观察必须是 datacontext：框架事件携带新旧值，观察期内的真实切换入账。
            var dcWatchTask = ObjectWatchAsync(instance,
                new(NodeId: child.Id, Kind: "datacontext", DurationMilliseconds: 2500));
            await Task.Delay(400, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(toggle.Id, "raise-click", null, 0, null, null));
            var dcWatch = await dcWatchTask;
            Assert.Equal("datacontext", dcWatch.Kind);
            Assert.Equal(child.Id, dcWatch.NodeId);
            Assert.Equal("Elapsed", dcWatch.StopReason);
            Assert.Equal("Removed", dcWatch.Cleanup);
            Assert.True(dcWatch.Total >= 1, "观察期内切换 DataContext 必须入账。");
            Assert.Contains(dcWatch.Changes, change => change.Property == "DataContext"
                && change.NewValue!.Type is not null
                && change.NewValue!.Type.Contains("ProfileInfo"));

            // 引用观察：业务 INPC 不带旧/新值，只记属性名与通知线程证据。
            var nameBox = await FindNodeAsync(instance, "nameBox");
            var vmRef = (await DataContextAsync(instance, nameBox.Id)).Context.Reference!;
            var bump = await FindNodeAsync(instance, "bumpButton");
            var vmWatchTask = ObjectWatchAsync(instance,
                new(Reference: vmRef, Kind: "property", Property: "Name", DurationMilliseconds: 2500));
            await Task.Delay(400, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(bump.Id, "raise-click", null, 0, null, null));
            var vmWatch = await vmWatchTask;
            Assert.Equal("property", vmWatch.Kind);
            Assert.Equal("Name", vmWatch.Property);
            Assert.Contains(vmWatch.Changes, change => change.Property == "Name"
                && change.OldValue is null && change.NewValue is null);
            Assert.All(vmWatch.Changes, change => Assert.True(change.ThreadId > 0));

            // 域与 kind 不匹配：明确拒绝（节点观察只认 datacontext）。
            var wrongKind = await ExpectObjectWatchErrorAsync(instance, new(NodeId: child.Id, Kind: "property"));
            Assert.Equal(AgentOutcome.Rejected, wrongKind.Outcome);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 命令检查按票据执行并保持一次性与类型化失败证据(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var saveButton = await FindNodeAsync(instance, "saveButton");

            // 默认发现：公开 StyledProperty 读取实际命令与参数；未请求时无票据。
            var listing = await CommandInspectAsync(instance, new(NodeId: saveButton.Id));
            var info = Assert.Single(listing.Commands);
            Assert.Equal("Command", info.Name);
            Assert.Equal("ICommand", info.Mechanism);
            Assert.Equal("NotApplicable", info.TargetEvidence);
            Assert.Null(info.Target);
            Assert.Equal("ControlCurrent", listing.ParameterEvidence);
            Assert.Equal("save-parameter", info.Parameter.Value.Value);
            Assert.NotNull(info.Owner?.Reference);
            Assert.NotNull(info.Command.Reference);
            Assert.NotNull(info.ExecuteMethod?.Mvid);   // 代码身份：实现方法的模块定位
            Assert.Null(listing.Ticket);
            Assert.Null(listing.CanExecute);

            // CanExecute 是显式选择：只查询不执行。
            var queried = await CommandInspectAsync(instance,
                new(NodeId: saveButton.Id, Name: "Command", CanExecute: true));
            Assert.True(queried.CanExecute);
            Assert.Equal("CanExecuteReturned", queried.QueryOutcome);
            Assert.Null(queried.Ticket);

            // 准备执行 → 一次性票据 → 真实参数与次数的业务读数。
            var prepared = await CommandInspectAsync(instance,
                new(NodeId: saveButton.Id, Name: "Command", PrepareExecution: true));
            Assert.NotNull(prepared.Ticket);
            var executed = await CommandExecuteAsync(instance, prepared.Ticket!);
            Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
            Assert.Equal("ExecuteReturned", executed.Stage);
            Assert.Equal("ICommand", executed.Mechanism);
            await WaitValueAsync(instance, "saveRead", "保存:1:save-parameter");

            // 票据一次性：重放不执行，业务读数不变。
            var replay = await CommandExecuteAsync(instance, prepared.Ticket!);
            Assert.Equal(AgentOutcome.NotExecuted, replay.Outcome);
            await WaitValueAsync(instance, "saveRead", "保存:1:save-parameter");

            // 准备后更换控件 CommandParameter：槽位关联失效，票据不执行，业务计数不变。
            var paramPrepared = await CommandInspectAsync(instance,
                new(NodeId: saveButton.Id, Name: "Command", PrepareExecution: true));
            Assert.NotNull(paramPrepared.Ticket);
            var changeParam = await FindNodeAsync(instance, "changeParamButton");
            await ActionAsync(instance, new AgentActionRequest(changeParam.Id, "raise-click", null, 0, null, null));
            var associationLost = await CommandExecuteAsync(instance, paramPrepared.Ticket!);
            Assert.Equal(AgentOutcome.NotExecuted, associationLost.Outcome);
            Assert.Equal("AssociationChanged", associationLost.Stage);
            await WaitValueAsync(instance, "saveRead", "保存:1:save-parameter");

            // CanExecute=false：显式查询为 false，签发票据的执行被拒。
            var rejectButton = await FindNodeAsync(instance, "rejectButton");
            var rejected = await CommandInspectAsync(instance,
                new(NodeId: rejectButton.Id, Name: "Command", CanExecute: true, PrepareExecution: true));
            Assert.False(rejected.CanExecute);
            var rejectedExec = await CommandExecuteAsync(instance, rejected.Ticket!);
            Assert.Equal(AgentOutcome.Rejected, rejectedExec.Outcome);
            Assert.Equal("CanExecuteRejected", rejectedExec.Stage);
            Assert.False(rejectedExec.CanExecute);

            // 无参数槽的按钮：公开参数属性存在，实际 null 仍算参数已知。
            var throwButton = await FindNodeAsync(instance, "throwButton");
            var throwListing = await CommandInspectAsync(instance, new(NodeId: throwButton.Id));
            Assert.Equal("Null", Assert.Single(throwListing.Commands).Parameter.Value.Kind);

            // 执行抛业务异常：报告异常类型与有界消息（不因敏感内容隐藏）。
            var throwPrepared = await CommandInspectAsync(instance,
                new(NodeId: throwButton.Id, Name: "Command", PrepareExecution: true));
            var throwExec = await CommandExecuteAsync(instance, throwPrepared.Ticket!);
            Assert.Equal(AgentOutcome.Failed, throwExec.Outcome);
            Assert.Equal("ExecuteThrew", throwExec.Stage);
            Assert.Equal(nameof(InvalidOperationException), throwExec.FailureType);
            Assert.Equal("phase02-secret-probe", throwExec.FailureMessage);
            Assert.Contains("phase02-secret-probe", AgentJson.Serialize(throwExec));

            // ui_action 显式执行路径同样带异常类型与有界消息。
            var actionFailure = await ExpectActionErrorAsync(instance, throwButton.Id, "command");
            Assert.Contains("InvalidOperationException", actionFailure.Message);
            Assert.Contains("phase02-secret-probe", actionFailure.Message);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 控件命令所有者移出树后旧票据不能执行(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var button = await FindNodeAsync(instance, "saveButton");
            var prepared = await CommandInspectAsync(instance,
                new(NodeId: button.Id, Name: "Command", PrepareExecution: true));

            var detach = await FindNodeAsync(instance, "detachCommandButton");
            await ActionAsync(instance, new AgentActionRequest(detach.Id, "raise-click", null, 0, null, null));
            var executed = await CommandExecuteAsync(instance, prepared.Ticket!);

            Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
            Assert.Equal("Detached", executed.Stage);
            await WaitValueAsync(instance, "saveRead", "保存:0");
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 等待采样跟踪节点脱树后按失效处理不冒用其它节点(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var tempBox = await FindNodeAsync(instance, "tempBox");
            var attached = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest(null, null, null, null, tempBox.Id, null));
            Assert.Equal(1, attached.MatchCount);
            Assert.Equal(tempBox.Id, attached.NodeId);
            Assert.True(attached.ScanComplete);

            // 移出视觉树但保持强引用：弱引用仍存活，必须凭附着判定为失效而非继续命中。
            var remove = await FindNodeAsync(instance, "removeButton");
            await ActionAsync(instance, new AgentActionRequest(remove.Id, "raise-click", null, 0, null, null));

            var detached = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest(null, null, null, null, tempBox.Id, null));
            Assert.Equal(0, detached.MatchCount);
            Assert.Contains("已失效", detached.Reason);
            Assert.True(detached.ScanComplete);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 命令检查保留参数并按名消歧候选与不可知参数(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            // Former敏感参数：绑定 Former敏感段的普通自由文本 → 参数值原样可观测。
            var secretButton = await FindNodeAsync(instance, "secretParamButton");
            var secretListing = await CommandInspectAsync(instance, new(NodeId: secretButton.Id));
            var secretInfo = Assert.Single(secretListing.Commands);
            Assert.Equal("Scalar", secretInfo.Parameter.Value.Kind);
            Assert.Equal("ordinary-token-text", secretInfo.Parameter.Value.Value);
            Assert.Equal("Object", secretInfo.Owner!.Value.Kind);
            Assert.Equal("Object", secretInfo.Command.Value.Kind);
            Assert.NotNull(secretInfo.ExecuteMethod);
            // 仍可用控件当前参数做显式 CanExecute（不换参）。
            var secretQueried = await CommandInspectAsync(instance,
                new(NodeId: secretButton.Id, Name: "Command", CanExecute: true));
            Assert.True(secretQueried.CanExecute);

            // 多槽：先列清单；准备执行必须按名消歧。
            var dual = await FindNodeAsync(instance, "dualCommandTarget");
            var dualListing = await CommandInspectAsync(instance, new(NodeId: dual.Id));
            Assert.Equal(2, dualListing.Commands.Count);
            Assert.Contains(dualListing.Commands, c => c.Name == "LeftCommand");
            Assert.Contains(dualListing.Commands, c => c.Name == "RightCommand");
            var ambiguous = await ExpectCommandInspectErrorAsync(instance, new(NodeId: dual.Id, PrepareExecution: true));
            Assert.Equal(AgentOutcome.Rejected, ambiguous.Outcome);
            var left = await CommandInspectAsync(instance,
                new(NodeId: dual.Id, Name: "LeftCommand", PrepareExecution: true));
            Assert.Equal("left-parameter", left.Commands[0].Parameter.Value.Value);
            Assert.Equal(AgentOutcome.Dispatched,
                (await CommandExecuteAsync(instance, left.Ticket!)).Outcome);
            await WaitValueAsync(instance, "dualRead", "左:left-parameter");

            // 无可安全读取的参数槽：参数不可知 → Core 要求显式参数形式，不擅自填空。
            var bare = await FindNodeAsync(instance, "bareCommandTarget");
            var bareListing = await CommandInspectAsync(instance, new(NodeId: bare.Id));
            Assert.Equal("Unknown", Assert.Single(bareListing.Commands).Parameter.Value.Kind);
            var bareAuto = await ExpectCommandInspectErrorAsync(instance,
                new(NodeId: bare.Id, Name: "BareCommand", PrepareExecution: true));
            Assert.Equal(AgentOutcome.Rejected, bareAuto.Outcome);
            var bareNull = await CommandInspectAsync(instance,
                new(NodeId: bare.Id, Name: "BareCommand", ParameterMode: "null", PrepareExecution: true));
            Assert.Equal("ExplicitNull", bareNull.ParameterEvidence);
            Assert.Equal(AgentOutcome.Dispatched,
                (await CommandExecuteAsync(instance, bareNull.Ticket!)).Outcome);
            await WaitValueAsync(instance, "bareRead", "bare:null");

            // 候选槽：发现不读值 → 实际槽为空；名录如实标候选；显式 ui_action 保留原执行能力。
            var direct = await FindNodeAsync(instance, "directCommandTarget");
            Assert.NotNull(direct.Commands);
            Assert.Contains(direct.Commands!, name => name.Contains("DirectCommand") && name.Contains("候选"));
            var directListing = await CommandInspectAsync(instance, new(NodeId: direct.Id));
            Assert.Empty(directListing.Commands);
            Assert.Equal("Unknown", directListing.ParameterEvidence);
            var directAction = await ActionAsync(instance,
                new AgentActionRequest(direct.Id, "command", null, 0, null, null));
            Assert.Equal("ExecuteReturned", directAction.Stage);
            await WaitValueAsync(instance, "directRead", "direct:");

            var clr = await FindNodeAsync(instance, "clrSourceTarget");
            Assert.NotNull(clr.Commands);
            Assert.Contains(clr.Commands!, name => name.Contains("Command") && name.Contains("候选"));
            var clrAction = await ActionAsync(instance,
                new AgentActionRequest(clr.Id, "command", null, 0, null, null));
            Assert.Equal("ExecuteReturned", clrAction.Stage);
            await WaitValueAsync(instance, "clrRead", "clr:clr-parameter");
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 命令执行按真实IPC计数CanExecute与Execute并入账业务读数(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var target = await FindNodeAsync(instance, "countingCommandTarget");

            // 非按钮控件上框架不自动查询 CanExecute：基线读数为零。
            Assert.Equal("can:0,exec:0", await ReadValueAsync(instance, "countingProbeRead"));

            // 主动 CanExecute：恰好一次真实查询，只查询不执行。
            var queried = await CommandInspectAsync(instance,
                new(NodeId: target.Id, Name: "LeftCommand", CanExecute: true));
            Assert.Equal("CanExecuteReturned", queried.QueryOutcome);
            Assert.True(queried.CanExecute);
            Assert.Null(queried.Ticket);
            Assert.Equal("can:1,exec:0", await ReadValueAsync(instance, "countingProbeRead"));

            // prepare 只签发票据，不调用 CanExecute。
            var prepared = await CommandInspectAsync(instance,
                new(NodeId: target.Id, Name: "LeftCommand", PrepareExecution: true));
            Assert.NotNull(prepared.Ticket);
            Assert.Equal("can:1,exec:0", await ReadValueAsync(instance, "countingProbeRead"));

            // 消费：CanExecute 与 Execute 各一次，业务读数入账真实参数与次数。
            var executed = await CommandExecuteAsync(instance, prepared.Ticket!);
            Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
            Assert.Equal("ExecuteReturned", executed.Stage);
            await WaitValueAsync(instance, "countingRead", "count:1:count-parameter");
            Assert.Equal("can:2,exec:1", await ReadValueAsync(instance, "countingProbeRead"));

            // 票据一次性：重放不执行，计数与业务读数都不变。
            var replay = await CommandExecuteAsync(instance, prepared.Ticket!);
            Assert.Equal(AgentOutcome.NotExecuted, replay.Outcome);
            Assert.Equal("can:2,exec:1", await ReadValueAsync(instance, "countingProbeRead"));
            Assert.Equal("count:1:count-parameter", await ReadValueAsync(instance, "countingRead"));
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 主动查询与ui_action对已脱树命令控件拒绝且不调用命令(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var target = await FindNodeAsync(instance, "countingCommandTarget");
            var detach = await FindNodeAsync(instance, "detachCountingButton");
            await ActionAsync(instance, new AgentActionRequest(detach.Id, "raise-click", null, 0, null, null));

            // 主动 CanExecute：已脱树 → QueryOutcome=Detached、无票据，且不调用 CanExecute。
            var queried = await CommandInspectAsync(instance,
                new(NodeId: target.Id, Name: "LeftCommand", CanExecute: true));
            Assert.Equal("Detached", queried.QueryOutcome);
            Assert.Null(queried.Ticket);
            Assert.Equal("can:0,exec:0", await ReadValueAsync(instance, "countingProbeRead"));

            // 主动 prepare：同样不签发票据。
            var prepared = await CommandInspectAsync(instance,
                new(NodeId: target.Id, Name: "LeftCommand", PrepareExecution: true));
            Assert.Equal("Detached", prepared.QueryOutcome);
            Assert.Null(prepared.Ticket);
            Assert.Equal("can:0,exec:0", await ReadValueAsync(instance, "countingProbeRead"));

            // ui_action command：拒绝执行，业务读数保持不变。
            var actionError = await ExpectActionErrorAsync(instance, target.Id, "command");
            Assert.Equal(AgentOutcome.Rejected, actionError.Outcome);
            Assert.Equal("can:0,exec:0", await ReadValueAsync(instance, "countingProbeRead"));
            Assert.Equal("count:0", await ReadValueAsync(instance, "countingRead"));
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task CanExecute内脱树的票据与ui_action都在Execute前中止(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            // 票据：prepare 不触发 CanExecute；消费时 CanExecute 查询触发脱树 → NotExecuted/Detached。
            var target = await FindNodeAsync(instance, "ticketDetachTarget");
            var prepared = await CommandInspectAsync(instance,
                new(NodeId: target.Id, Name: "LeftCommand", PrepareExecution: true));
            Assert.NotNull(prepared.Ticket);
            Assert.Equal("can:0,exec:0", await ReadValueAsync(instance, "ticketDetachRead"));
            var executed = await CommandExecuteAsync(instance, prepared.Ticket!);
            Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
            Assert.Equal("Detached", executed.Stage);
            Assert.Equal("can:1,exec:0", await ReadValueAsync(instance, "ticketDetachRead"));

            // ui_action：执行路径的 CanExecute 触发脱树 → 拒绝，Execute 未被调用。
            var actionTarget = await FindNodeAsync(instance, "actionDetachTarget");
            var actionError = await ExpectActionErrorAsync(instance, actionTarget.Id, "command");
            Assert.Equal(AgentOutcome.Rejected, actionError.Outcome);
            Assert.Equal("can:1,exec:0", await ReadValueAsync(instance, "actionDetachRead"));
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task ui_action命令在CanExecute期间截止后不进入Execute(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var target = await FindNodeAsync(instance, "countingCommandTarget");
            var arm = await FindNodeAsync(instance, "armCountingBlock");
            await ActionAsync(instance, new AgentActionRequest(arm.Id, "raise-click", null, 0, null, null));

            // CanExecute 阻塞 4s，请求截止先到；客户端只等到截止（OutcomeUnknown）。
            var deadline = DateTime.UtcNow.AddSeconds(2);
            var error = await Assert.ThrowsAsync<AgentCallException>(() =>
                AgentClient.InvokeUntilAsync<AgentActionResult>(instance, AgentProtocol.MethodAction,
                    new AgentActionRequest(target.Id, "command", null, 0, null, null),
                    deadline, TestContext.Current.CancellationToken));
            Assert.Equal(AgentOutcome.OutcomeUnknown, error.Outcome);

            // CanExecute 返回后、Execute 前按截止/取消中止：CanExecute 有副作用，业务不执行。
            var until = DateTime.UtcNow.AddSeconds(15);
            var last = "";
            while (DateTime.UtcNow < until)
            {
                last = await ReadValueAsync(instance, "countingProbeRead");
                if (!string.Equals(last, "can:0,exec:0", StringComparison.Ordinal)) break;
                await Task.Delay(150, TestContext.Current.CancellationToken);
            }
            Assert.Equal("can:1,exec:0", last);
            Assert.Equal("count:0", await ReadValueAsync(instance, "countingRead"));
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 迁移到新窗口后旧票据按根变化拒绝且新根可执行(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var button = await FindNodeAsync(instance, "saveButton");
            var prepared = await CommandInspectAsync(instance,
                new(NodeId: button.Id, Name: "Command", PrepareExecution: true));
            Assert.NotNull(prepared.Ticket);

            var migrate = await FindNodeAsync(instance, "migrateCommandButton");
            await ActionAsync(instance, new AgentActionRequest(migrate.Id, "raise-click", null, 0, null, null));
            var executed = await CommandExecuteAsync(instance, prepared.Ticket!);

            // 根变化：旧票据按操作检查点的根比较被拒绝，业务不执行。
            Assert.Equal(AgentOutcome.NotExecuted, executed.Outcome);
            Assert.Equal("AttachmentChanged", executed.Stage);
            Assert.Equal("保存:0", await ReadValueAsync(instance, "saveRead"));

            // 无代次历史：同一对象在新根上重新准备的票据照常执行。
            var migrated = await FindNodeAsync(instance, "saveButton", allRoots: true);
            var fresh = await CommandInspectAsync(instance,
                new(NodeId: migrated.Id, Name: "Command", PrepareExecution: true));
            Assert.NotNull(fresh.Ticket);
            var ok = await CommandExecuteAsync(instance, fresh.Ticket!);
            Assert.Equal(AgentOutcome.Dispatched, ok.Outcome);
            await WaitValueAsync(instance, "saveRead", "保存:1:save-parameter");
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 同一根脱树后重新挂载旧票据仍执行(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var button = await FindNodeAsync(instance, "saveButton");
            var prepared = await CommandInspectAsync(instance,
                new(NodeId: button.Id, Name: "Command", PrepareExecution: true));
            Assert.NotNull(prepared.Ticket);

            var detach = await FindNodeAsync(instance, "detachCommandButton");
            await ActionAsync(instance, new AgentActionRequest(detach.Id, "raise-click", null, 0, null, null));
            var reattach = await FindNodeAsync(instance, "reattachCommandButton");
            await ActionAsync(instance, new AgentActionRequest(reattach.Id, "raise-click", null, 0, null, null));

            // 同一对象回到同一根：仅比较操作检查点的当前根，无代次历史。
            var back = await FindNodeAsync(instance, "saveButton");
            Assert.Equal(button.Id, back.Id);
            var executed = await CommandExecuteAsync(instance, prepared.Ticket!);
            Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
            Assert.Equal("ExecuteReturned", executed.Stage);
            await WaitValueAsync(instance, "saveRead", "保存:1:save-parameter");
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 弹层与独立对象命令保留执行(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            // 弹层内命令：Popup 根上签发并消费，附件判定不误伤有效弹层。
            var openPopup = await FindNodeAsync(instance, "openPopupButton");
            await ActionAsync(instance, new AgentActionRequest(openPopup.Id, "raise-click", null, 0, null, null));
            var popupSave = await FindNodeAsync(instance, "popupSaveButton", allRoots: true);
            var popupTicket = await CommandInspectAsync(instance,
                new(NodeId: popupSave.Id, Name: "Command", PrepareExecution: true));
            Assert.NotNull(popupTicket.Ticket);
            var popupExecuted = await CommandExecuteAsync(instance, popupTicket.Ticket!);
            Assert.Equal(AgentOutcome.Dispatched, popupExecuted.Outcome);
            await WaitValueAsync(instance, "popupCommandRead", "popup:1:popup-parameter");

            // 独立对象命令：引用路径不带控件节点，票据不受附件判定影响。
            var saveButton = await FindNodeAsync(instance, "saveButton");
            var listing = await CommandInspectAsync(instance, new(NodeId: saveButton.Id));
            var commandRef = Assert.Single(listing.Commands).Command.Reference;
            Assert.NotNull(commandRef);
            var first = await CommandInspectAsync(instance,
                new(Reference: commandRef, ParameterMode: "null", PrepareExecution: true));
            Assert.NotNull(first.Ticket);
            var firstExecuted = await CommandExecuteAsync(instance, first.Ticket!);
            Assert.Equal(AgentOutcome.Dispatched, firstExecuted.Outcome);
            await WaitValueAsync(instance, "saveRead", "保存:1:");

            // 控件脱树后引用票据照常执行：独立对象命令保留。
            var detach = await FindNodeAsync(instance, "detachCommandButton");
            await ActionAsync(instance, new AgentActionRequest(detach.Id, "raise-click", null, 0, null, null));
            var second = await CommandInspectAsync(instance,
                new(Reference: commandRef, ParameterMode: "null", PrepareExecution: true));
            Assert.NotNull(second.Ticket);
            var secondExecuted = await CommandExecuteAsync(instance, second.Ticket!);
            Assert.Equal(AgentOutcome.Dispatched, secondExecuted.Outcome);
            await WaitValueAsync(instance, "saveRead", "保存:2:");
        }
        finally { Kill(app); }
    }

    // ===== 夹具/调用帮助 =====

    private static string SampleExe(string avaloniaVersion)
    {
        // 与 build-binding-diagnostic-fixtures.ps1 的 -ArtifactsPath 布局一致；启动前经来源收据拒绝缺证/陈旧产物。
        var exe = $"avalonia/{avaloniaVersion}/bin/AvaloniaBindingSample/release/AvaloniaBindingSample.exe";
        return BindingFixtureProvenance.RequireVerifiedExe($"avalonia/{avaloniaVersion}", exe);
    }

    private static Process Launch(string exe)
    {
        var process = Process.Start(new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static void Kill(Process process)
    {
        if (process.HasExited) return;
        process.Kill(entireProcessTree: true);
        Assert.True(process.WaitForExit(5000), "测试目标进程未在 5 秒内退出。");
    }

    private static async Task<AgentInstance> WaitInstanceAsync(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var instance = AgentClient.Discover().FirstOrDefault(i => i.Pid == pid);
                if (instance is not null) return instance;
            }
            catch (Exception) { }
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"pid={pid} 在 60s 内未暴露运行时 Agent 发现文件。");
        throw new InvalidOperationException();
    }

    private static async Task<AgentFindResult> FindAsync(AgentInstance instance, string? automationId, bool allRoots = false)
    {
        var request = new AgentFindRequest(
            Title: null, Text: null, Type: null, AutomationId: automationId,
            Limit: 500, Depth: 0, ScopeNodeId: null, Tree: AgentTreeKind.Visual, AllRoots: allRoots);
        return await AgentClient.InvokeAsync<AgentFindResult>(
            instance, AgentProtocol.MethodFind, request, 10, TestContext.Current.CancellationToken);
    }

    private static async Task<AgentNode> FindNodeAsync(AgentInstance instance, string automationId, bool allRoots = false)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        AgentFindResult? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await FindAsync(instance, automationId, allRoots);
            var node = last.Nodes.FirstOrDefault(n =>
                string.Equals(n.AutomationId, automationId, StringComparison.OrdinalIgnoreCase));
            if (node is not null) return node;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"未找到 AutoId={automationId}。最近 total={last?.Total}。");
        throw new InvalidOperationException();
    }

    private static Task<AgentDataContextResult> DataContextAsync(AgentInstance instance, int nodeId)
        => AgentClient.InvokeAsync<AgentDataContextResult>(instance, AgentProtocol.MethodDataContext,
            new AgentDataContextRequest(nodeId), 10, TestContext.Current.CancellationToken);

    private static Task<AgentObjectInspectResult> ObjectInspectAsync(
        AgentInstance instance, AgentObjectInspectRequest request)
        => AgentClient.InvokeAsync<AgentObjectInspectResult>(instance, AgentProtocol.MethodObjectInspect,
            request, 10, TestContext.Current.CancellationToken);

    private static Task<AgentObjectReadResult> ObjectReadAsync(
        AgentInstance instance, AgentObjectReadRequest request)
        => AgentClient.InvokeAsync<AgentObjectReadResult>(instance, AgentProtocol.MethodObjectRead,
            request, 10, TestContext.Current.CancellationToken);

    private static Task<AgentObjectWatchResult> ObjectWatchAsync(
        AgentInstance instance, AgentObjectWatchRequest request)
        => AgentClient.InvokeAsync<AgentObjectWatchResult>(instance, AgentProtocol.MethodObjectWatch,
            request, Math.Max(15, request.DurationMilliseconds / 1000 + 10),
            TestContext.Current.CancellationToken);

    private static Task<AgentCommandInspectResult> CommandInspectAsync(
        AgentInstance instance, AgentCommandInspectRequest request)
        => AgentClient.InvokeAsync<AgentCommandInspectResult>(instance, AgentProtocol.MethodCommandInspect,
            request, 10, TestContext.Current.CancellationToken);

    private static Task<AgentCommandExecutionResult> CommandExecuteAsync(AgentInstance instance, string ticket)
        => AgentClient.InvokeAsync<AgentCommandExecutionResult>(instance, AgentProtocol.MethodCommandExecute,
            new AgentCommandExecuteRequest(ticket), 10, TestContext.Current.CancellationToken);

    private static async Task<AgentActionResult> ActionAsync(AgentInstance instance, AgentActionRequest request)
        => await AgentClient.InvokeAsync<AgentActionResult>(instance, AgentProtocol.MethodAction, request, 10,
            TestContext.Current.CancellationToken);

    private static Task<AgentWaitSampleResult> WaitSampleAsync(AgentInstance instance, AgentWaitSampleRequest request)
        => AgentClient.InvokeAsync<AgentWaitSampleResult>(instance, AgentProtocol.MethodWaitSample, request, 10,
            TestContext.Current.CancellationToken);

    private static Task<AgentGetResult> GetValueAsync(AgentInstance instance, int nodeId)
        => AgentClient.InvokeAsync<AgentGetResult>(instance, AgentProtocol.MethodGet,
            new AgentGetRequest(nodeId, "value"), 10, TestContext.Current.CancellationToken);

    private static async Task WaitValueAsync(AgentInstance instance, string automationId, string expected, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            var node = (await FindAsync(instance, automationId)).Nodes.FirstOrDefault(n =>
                string.Equals(n.AutomationId, automationId, StringComparison.OrdinalIgnoreCase));
            if (node is not null)
            {
                last = (await GetValueAsync(instance, node.Id)).Value;
                if (last.Contains(expected, StringComparison.Ordinal)) return;
            }
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"AutoId={automationId} 在 {seconds}s 内未变为包含「{expected}」。最近：{last}");
    }

    /// <summary>读取 AutoId 节点的当前值并精确匹配（计数类断言不能用包含匹配）。</summary>
    private static async Task<string> ReadValueAsync(AgentInstance instance, string automationId, bool allRoots = false)
    {
        var node = (await FindAsync(instance, automationId, allRoots)).Nodes.FirstOrDefault(n =>
            string.Equals(n.AutomationId, automationId, StringComparison.OrdinalIgnoreCase));
        Assert.True(node is not null, $"未找到 AutoId={automationId}。");
        return (await GetValueAsync(instance, node!.Id)).Value;
    }

    /// <summary>按分页游标查找声明成员（成员按 kind/名称排序，单页上限 100，继承成员可能跨页）。</summary>
    private static async Task<AgentObjectMember?> FindMemberAsync(
        AgentInstance instance, int nodeId, string kind, string name)
    {
        var offset = 0;
        for (var page = 0; page < 10; page++)
        {
            var result = await ObjectInspectAsync(instance,
                new(NodeId: nodeId, Kind: kind, Offset: offset, Limit: 100));
            var hit = result.Members?.FirstOrDefault(m => m.Name == name);
            if (hit is not null) return hit;
            if (result.Paging is not { HasMore: true }) return null;
            offset += 100;
        }
        return null;
    }

    private static async Task<AgentCallException> ExpectDataContextErrorAsync(AgentInstance instance, int nodeId)
    {
        try
        {
            var result = await DataContextAsync(instance, nodeId);
            Assert.Fail($"预期 data-context 被拒绝，但实际成功：source={result.Source}");
        }
        catch (AgentCallException ex) { return ex; }
        throw new InvalidOperationException();
    }

    private static async Task<AgentCallException> ExpectCommandInspectErrorAsync(
        AgentInstance instance, AgentCommandInspectRequest request)
    {
        try
        {
            var result = await CommandInspectAsync(instance, request);
            Assert.Fail($"预期命令检查被拒绝，但实际成功：count={result.Commands.Count}");
        }
        catch (AgentCallException ex) { return ex; }
        throw new InvalidOperationException();
    }

    private static async Task<AgentCallException> ExpectObjectWatchErrorAsync(
        AgentInstance instance, AgentObjectWatchRequest request)
    {
        try
        {
            var result = await ObjectWatchAsync(instance, request);
            Assert.Fail($"预期对象观察被拒绝，但实际成功：total={result.Total}");
        }
        catch (AgentCallException ex) { return ex; }
        throw new InvalidOperationException();
    }

    private static async Task<AgentCallException> ExpectActionErrorAsync(AgentInstance instance, int nodeId, string verb)
    {
        try
        {
            await ActionAsync(instance, new AgentActionRequest(nodeId, verb, null, 0, null, null));
            Assert.Fail($"预期 {verb} 失败，但实际成功。");
        }
        catch (AgentCallException ex) { return ex; }
        throw new InvalidOperationException();
    }
}
