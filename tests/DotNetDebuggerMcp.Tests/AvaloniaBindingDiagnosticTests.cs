using System.Diagnostics;
using SharpSight.Agent.Core;
using SharedTestSupport;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 01 Avalonia 绑定/属性诊断真实业务回归。夹具是独立 AvaloniaBindingSample
/// （WinExe、无控制台、ShowActivated=false），按 11.3.0/12.0.0/12.2.1 三个目标版本分别构建。
/// 断言只围绕各版本公开 API 证据：表达式存在性（BindingOperations.GetBindingExpressionBase）与
/// 公开 IDescription 原文、GetDiagnostic/GetBaseValue 的值与优先级、DataContext 独立报告、
/// DataValidationErrors 控件级验证、UpdateSource/UpdateTarget 只承诺 Dispatched、
/// 公开 PropertyChanged 观察与脱离树的拒绝/结束。
/// 两条边界必须显式保留：① GetExpression 未观察到表达式（动画/样式等非表达式条目可能遮挡）
/// 不等于断言「无任何绑定」；② Direct 属性 GetDiagnostic 报 LocalValue 是框架约定值，
/// 不代表存在本地 setter。实际绑定源、路径、模式缺少公开证据时一律 Unknown，
/// DataContext 只作为控件属性读数，严禁推断成实际源。
/// </summary>
[Collection("UiTools")]
public sealed class AvaloniaBindingDiagnosticTests
{
    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task PropertySourceReturnsRawTextWhenTheBindingOriginCannotBeRead(string avaloniaVersion)
    {
        var relativeExe = $"avalonia/{avaloniaVersion}/bin/AvaloniaBindingSample/release/AvaloniaBindingSample.exe";
        using var app = Launch(BindingFixtureProvenance.RequireVerifiedExe($"avalonia/{avaloniaVersion}", relativeExe));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var target = await FindNodeAsync(instance, "secretBlock");
            var result = await AgentClient.InvokeAsync<AgentVisualPropertyResult>(instance, AgentProtocol.MethodVisualProperty,
                new AgentVisualPropertyRequest(target.Id, "Text"), 5, TestContext.Current.CancellationToken);
            Assert.Equal("LocalValue", result.Priority);
            Assert.Equal("Scalar", result.Effective.Kind);
            Assert.Equal("s3cret-value", result.Effective.Value);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Inspect_ReportsOnlyPublicEvidence_AndKeepsUnknowns(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            // 首次 runtime 证明：发现记录的 FrameworkVersion（typeof(AvaloniaObject).Assembly.GetName 公开值）
            // 必须是三段且与 Theory 参数一致，确认夹具确实运行在目标 Avalonia 版本上。
            Assert.Equal(avaloniaVersion, instance.FrameworkVersion);

            // 能力声明：宿主只凭 Features 判断能否调用新方法。
            Assert.Contains(AgentProtocol.MethodBindingInspect, instance.Capabilities);
            Assert.Contains(AgentProtocol.MethodBindingUpdate, instance.Capabilities);
            Assert.Contains(AgentProtocol.MethodPropertyWatch, instance.Capabilities);

            var nameBox = await FindNodeAsync(instance, "nameBox");
            var plainBox = await FindNodeAsync(instance, "plainBox");

            // 1) TwoWay 绑定的 Text：表达式存在性 + 框架原文描述 + 值证据。
            var bound = await InspectAsync(instance, nameBox.Id, "Text", readSourceValue: true);
            Assert.Equal("Expression", bound.Binding.Presence);
            // 表达式存在与公开 IDescription 都不能证明 IsRunning/Active（IsRunning 只在 [PrivateApi] 类型）：
            // 三个目标版本没有其他真实可跨版本的公开状态证据，Status 契约固定 Unknown。
            // 绑定是否真的生效由 Update/Watch 的源侧与目标侧真实值变化测试单独证明。
            Assert.Equal("Unknown", bound.Binding.Status);
            Assert.True(bound.Value.IsExpression, "已观察到绑定表达式，IsExpression 必须为 true。");
            Assert.False(string.IsNullOrWhiteSpace(bound.Binding.Description),
                "公开 IDescription 应提供框架原文描述。");
            Assert.Equal("Scalar", bound.Value.Effective.Kind);
            Assert.Equal("Alice", bound.Value.Effective.Value);
            Assert.Equal("LocalValue", bound.Value.Priority);

            // DataContext 是控件属性读数，与实际绑定源严格分开。
            Assert.Equal("Object", bound.Binding.Source.DataContext.Kind);
            Assert.Contains("SampleViewModel", bound.Binding.Source.DataContext.Type ?? "");
            Assert.Equal("Unknown", bound.Binding.Source.ActualSource.Kind);
            Assert.Equal("Unknown", bound.Binding.Source.ResolvedOwner.Kind);
            Assert.Equal("Unknown", bound.Binding.Path);
            Assert.Equal("Unknown", bound.Binding.Mode);
            Assert.Equal("Unknown", bound.Binding.Trigger);
            // ReadSourceValue 请求下仍无源身份可读：源值保持 Unknown，且不把 DataContext 当源。
            Assert.Equal("Unknown", bound.Binding.Source.SourceValue.Kind);
            Assert.NotNull(bound.Binding.Source.ReadEvidence);
            Assert.Null(bound.Binding.Declaration);

            // 2) 仅继承 DataContext、无绑定表达式的本地 Text：
            //    未观察到表达式 ≠ 断言无绑定（可能被更高优先级条目遮挡），DataContext 不得被推断成实际源。
            var plain = await InspectAsync(instance, plainBox.Id, "Text");
            Assert.Equal("NotObserved", plain.Binding.Presence);
            Assert.Equal("Unknown", plain.Binding.Status);
            Assert.Null(plain.Value.IsExpression);
            Assert.Null(plain.Binding.Description);
            Assert.Equal("Object", plain.Binding.Source.DataContext.Kind);
            Assert.Equal("Unknown", plain.Binding.Source.ActualSource.Kind);
            Assert.Equal("Unknown", plain.Binding.Source.SourceValue.Kind);
            // 无表达式、有效值来自 LocalValue 且未被 SetCurrentValue 覆盖：局部值有直接证据。
            // （TextBox 内部可能以 current value 写入 Text，此时本地/当前不可分，只断言 Effective。）
            Assert.Equal("Scalar", plain.Value.Effective.Kind);
            Assert.Equal("local-plain", plain.Value.Effective.Value);

            var plainBlock = await FindNodeAsync(instance, "plainBlock");
            var plainText = await InspectAsync(instance, plainBlock.Id, "Text");
            Assert.Equal("NotObserved", plainText.Binding.Presence);
            Assert.Null(plainText.Value.IsExpression);
            Assert.False(plainText.Value.IsCurrent);
            Assert.Equal("Scalar", plainText.Value.Local.Kind);
            Assert.Equal("plain-text", plainText.Value.Local.Value);

            // 3) Direct 属性：GetDiagnostic 报 LocalValue 是框架约定值，不构成本地 setter 证据。
            var direct = await InspectAsync(instance, nameBox.Id, "Bounds");
            Assert.Equal("LocalValue", direct.Value.Priority);
            Assert.Equal("Unknown", direct.Value.Local.Kind);
            Assert.Null(direct.Value.IsCurrent);
            Assert.Null(direct.Value.IsAnimated);

            // 4) 显式 DataContextPath：对节点实际 DataContext 做独立 CLR 探测（嵌套 + 整数索引），
            //    探测证据与绑定证据严格分开——ActualSource/Path 仍保持 Unknown。
            var probeNested = await InspectAsync(instance, nameBox.Id, "Text", dataContextPath: "Profile.City");
            Assert.NotNull(probeNested.DataContextProbe);
            Assert.Equal("Read", probeNested.DataContextProbe!.State);
            Assert.Equal("Hangzhou", probeNested.DataContextProbe.Value.Value);
            Assert.Equal("Unknown", probeNested.Binding.Path);
            Assert.Equal("Unknown", probeNested.Binding.Source.ActualSource.Kind);

            var probeIndex = await InspectAsync(instance, nameBox.Id, "Text", dataContextPath: "Tags[1]");
            Assert.Equal("Read", probeIndex.DataContextProbe!.State);
            Assert.Equal("beta", probeIndex.DataContextProbe.Value.Value);

            var probeMissing = await InspectAsync(instance, nameBox.Id, "Text", dataContextPath: "Profile.Nope");
            Assert.Equal("MemberNotFound", probeMissing.DataContextProbe!.State);
            Assert.Equal("Unknown", probeMissing.DataContextProbe.Value.Kind);
            Assert.Equal("Unknown", probeMissing.Binding.Source.ActualSource.Kind);

            // 5) 颜色摘要：本地蓝与样式红都必须给出可读分量值，而不是只报 Brush 对象类型。
            var colorLocal = await InspectAsync(instance, (await FindNodeAsync(instance, "colorLocalButton")).Id, "Background");
            Assert.Equal("Scalar", colorLocal.Value.Effective.Kind);
            Assert.Equal("#FF0000FF", colorLocal.Value.Effective.Value);
            // Button 主题可能带低优先级模板/主题绑定：表达式仍可见，Local 保持 Unknown（不可断言本地值）。
            Assert.Equal("Unknown", colorLocal.Value.Local.Kind);

            // Border 无主题绑定：真正的纯本地值必须给出可读分量。
            var colorBorder = await InspectAsync(instance, (await FindNodeAsync(instance, "colorLocalBorder")).Id, "Background");
            Assert.Equal("Scalar", colorBorder.Value.Effective.Kind);
            Assert.Equal("#FF0000FF", colorBorder.Value.Effective.Value);
            Assert.False(colorBorder.Value.IsCurrent);
            Assert.Equal("Scalar", colorBorder.Value.Local.Kind);
            Assert.Equal("#FF0000FF", colorBorder.Value.Local.Value);

            // 普通控件绑定 Secret：值原样可观测，描述保留框架原文。
            var secretBlock = await FindNodeAsync(instance, "secretBlock");
            var plainSecret = await InspectAsync(instance, secretBlock.Id, "Text");
            Assert.Equal("Expression", plainSecret.Binding.Presence);
            Assert.Equal("Scalar", plainSecret.Value.Effective.Kind);
            Assert.Equal("s3cret-value", plainSecret.Value.Effective.Value);
            Assert.NotNull(plainSecret.Binding.Description);
            Assert.Contains("Secret", plainSecret.Binding.Description, StringComparison.OrdinalIgnoreCase);

            var colorStyled = await InspectAsync(instance, (await FindNodeAsync(instance, "colorStyledButton")).Id, "Background");
            Assert.Equal("Scalar", colorStyled.Value.Effective.Kind);
            Assert.Equal("#FFFF0000", colorStyled.Value.Effective.Value);
            // 样式来源没有本地 setter：局部值为 Unset（框架证据），不是对象类型占位。
            Assert.Equal("Unset", colorStyled.Value.Local.Kind);
            Assert.Null(colorStyled.Value.IsExpression);

            // 6) 未注册属性名：明确拒绝。
            var missing = await ExpectCallErrorAsync(instance,
                new AgentBindingRequest(nameBox.Id, "NoSuchProperty"));
            Assert.Equal(AgentOutcome.Rejected, missing.Outcome);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Inspect_ReportsControlScopedValidation(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            var errorButton = await FindNodeAsync(instance, "errorButton");
            var errorRead = await FindNodeAsync(instance, "errorRead");

            var clean = await InspectAsync(instance, nameBox.Id, "Text");
            Assert.Empty(clean.Validation);

            // INotifyDataErrorInfo 错误经绑定推送到控件，DataValidationErrors.GetErrors 可公开观察。
            await ActionAsync(instance, new AgentActionRequest(errorButton.Id, "invoke", null, 0, null, null, false));
            await WaitValueAsync(instance, errorRead.Id, "错误:1");

            var dirty = await InspectAsync(instance, nameBox.Id, "Text");
            var issue = Assert.Single(dirty.Validation);
            Assert.Equal("Control", issue.Scope);
            Assert.Equal("DataValidation", issue.Kind);
            Assert.False(string.IsNullOrWhiteSpace(issue.Message));
            Assert.Contains("名称不合法", issue.Message!, StringComparison.Ordinal);
            Assert.NotEqual("PathError", dirty.Binding.Status);

            // 错误清除后验证列表回落为空。
            await ActionAsync(instance, new AgentActionRequest(errorButton.Id, "invoke", null, 0, null, null, false));
            await WaitValueAsync(instance, errorRead.Id, "错误:0");
            var cleared = await InspectAsync(instance, nameBox.Id, "Text");
            Assert.Empty(cleared.Validation);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Update_PromisesOnlyDispatched_AndEffectsAreObservable(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            var nameBlock = await FindNodeAsync(instance, "nameBlock");
            var plainBox = await FindNodeAsync(instance, "plainBox");

            // 夹具绑定 UpdateSourceTrigger=Explicit：写目标不会自动回写源。
            await InputAsync(instance, nameBox.Id, "Carol", commit: false);
            Assert.Equal("Carol", (await GetValueAsync(instance, nameBox.Id)).Value);
            Assert.Equal("Alice", (await GetValueAsync(instance, nameBlock.Id)).Value);

            // direction=source：只承诺 Dispatched；源是否生效由源侧读数（nameBlock）核验。
            // Before 是更新调用时点的快照：目标已被 input 写成 Carol，源仍是 Alice（Explicit 不自动回写）。
            var toSource = await UpdateAsync(instance, nameBox.Id, "Text", "source");
            Assert.Equal(AgentOutcome.Dispatched, toSource.Outcome);
            Assert.Equal("source", toSource.Direction);
            Assert.Equal("Carol", (await GetValueAsync(instance, nameBlock.Id)).Value);
            Assert.Equal("Carol", toSource.Before.Value.Effective.Value);
            Assert.Equal("Carol", toSource.After.Value.Effective.Value);

            // direction=target：源静默变化（不触发通知）后，UpdateTarget 必须真实重新读取源并刷新目标。
            var silentBlock = await FindNodeAsync(instance, "silentBlock");
            var silentButton = await FindNodeAsync(instance, "silentButton");
            Assert.Equal("Alpha", (await GetValueAsync(instance, silentBlock.Id)).Value);
            await ActionAsync(instance, new AgentActionRequest(silentButton.Id, "invoke", null, 0, null, null, false));
            Assert.Equal("Alpha", (await GetValueAsync(instance, silentBlock.Id)).Value);   // 无通知，目标未变
            var toTarget = await UpdateAsync(instance, silentBlock.Id, "Text", "target");
            Assert.Equal(AgentOutcome.Dispatched, toTarget.Outcome);
            Assert.Equal("Beta", (await GetValueAsync(instance, silentBlock.Id)).Value);
            Assert.Equal("Alpha", toTarget.Before.Value.Effective.Value);
            Assert.Equal("Beta", toTarget.After.Value.Effective.Value);

            // 未观察到表达式的属性拒绝更新（不冒充成功）。
            var noBinding = await ExpectUpdateErrorAsync(instance, plainBox.Id, "Text", "source");
            Assert.Equal(AgentOutcome.Rejected, noBinding.Outcome);

            // 未覆盖公开 UpdateSource/UpdateTarget 的表达式（MultiBinding，基类是空方法）：Unsupported。
            var multiBox = await FindNodeAsync(instance, "multiBox");
            var noOverride = await ExpectUpdateErrorAsync(instance, multiBox.Id, "Text", "source");
            Assert.Equal(AgentOutcome.Unsupported, noOverride.Outcome);
            Assert.Contains("UpdateSource", noOverride.Message, StringComparison.Ordinal);
            var noOverrideTarget = await ExpectUpdateErrorAsync(instance, multiBox.Id, "Text", "target");
            Assert.Equal(AgentOutcome.Unsupported, noOverrideTarget.Outcome);

            // 方向必须显式 source/target（服务端参数层拒绝）。
            var badDirection = await ExpectUpdateErrorAsync(instance, nameBox.Id, "Text", "sideways");
            Assert.Equal(AgentOutcome.Rejected, badDirection.Outcome);

            // 显式更新同步作用域内捕获归属明确的框架绑定日志（级别 + 模板失败位置）：
            // 源已静默变为 Beta，UpdateTarget 重读时 Convert 抛错，框架在作用域内留下 Warning。
            var logBox = await FindNodeAsync(instance, "logBox");
            Assert.Equal("Alpha", (await GetValueAsync(instance, logBox.Id)).Value);
            var withLog = await UpdateAsync(instance, logBox.Id, "Text", "target");
            Assert.Equal(AgentOutcome.Dispatched, withLog.Outcome);
            Assert.NotNull(withLog.FrameworkLogEvidence);
            Assert.Contains(withLog.FrameworkLogEvidence!,
                e => e.StartsWith("Warning", StringComparison.Ordinal) || e.StartsWith("Error", StringComparison.Ordinal));
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Watch_RecordsPublicPropertyChanges_AndStopsOnElapsed(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            var bumpButton = await FindNodeAsync(instance, "bumpButton");

            var watch = WatchAsync(instance, nameBox.Id, "Text", durationMilliseconds: 2500);
            // 观察是长请求且协议没有 started 回执：先留出 UI 线程完成订阅的时间，再触发业务变化。
            await Task.Delay(500, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(bumpButton.Id, "invoke", null, 0, null, null, false));
            await Task.Delay(400, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(bumpButton.Id, "invoke", null, 0, null, null, false));
            var result = await watch;

            Assert.Equal("Elapsed", result.StopReason);
            Assert.Equal("Alice", result.Initial.Value);
            Assert.Equal("Name-2", result.Current.Value);
            Assert.True(result.Total >= 2, $"Total={result.Total}，两次改名都应被记录。");
            var first = result.Changes[0];
            Assert.Equal("Alice", first.OldValue.Value);
            Assert.Equal("Name-1", first.NewValue.Value);
            var last = result.Changes[^1];
            Assert.Equal("Name-1", last.OldValue.Value);
            Assert.Equal("Name-2", last.NewValue.Value);
            // 修改者缺少公开证据：Origin 保持 Unknown。
            Assert.Equal("Unknown", last.Origin);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Watch_EndsOnDetach_RejectsDetachedAndDuplicateTargets(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var tempBox = await FindNodeAsync(instance, "tempBox");
            var removeButton = await FindNodeAsync(instance, "removeButton");
            var nameBlock = await FindNodeAsync(instance, "nameBlock");

            // 控件脱离视觉树：观察以 Detached 结束（窗口/面板移除同路径）。
            var detached = WatchAsync(instance, tempBox.Id, "Text", durationMilliseconds: 8000);
            await Task.Delay(500, TestContext.Current.CancellationToken);   // 等订阅完成
            await ActionAsync(instance, new AgentActionRequest(removeButton.Id, "invoke", null, 0, null, null, false));
            var stopped = await detached;
            Assert.Equal("Detached", stopped.StopReason);

            // 已脱离树的目标拒绝新的观察（节点仍存活，仅失去附着）。
            var rejectDetached = await ExpectWatchErrorAsync(instance, tempBox.Id, "Text", 500);
            Assert.Equal(AgentOutcome.Rejected, rejectDetached.Outcome);
            Assert.Contains("脱离", rejectDetached.Message, StringComparison.Ordinal);

            // 同一节点+属性并发观察去重（Core 上限与去重在目标之前生效）。
            var first = WatchAsync(instance, nameBlock.Id, "Text", durationMilliseconds: 2000);
            await Task.Delay(300, TestContext.Current.CancellationToken);   // 确保第一路已占键
            var duplicate = await ExpectWatchErrorAsync(instance, nameBlock.Id, "Text", 2000);
            Assert.Equal(AgentOutcome.Rejected, duplicate.Outcome);
            var completed = await first;
            Assert.Equal("Elapsed", completed.StopReason);

            // 观察结束后同键可再次开始：释放与 UI 线程清理路径没有悬挂。
            var again = await WatchAsync(instance, nameBlock.Id, "Text", 500);
            Assert.Equal("Elapsed", again.StopReason);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task FormerSensitiveTargetsKeepRawValues(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var secretBox = await FindNodeAsync(instance, "secretBox");
            var passwordNameBox = await FindNodeAsync(instance, "passwordNameBox");

            // PasswordChar：有效值与 CLR 探测全部返回原值。
            var secret = await InspectAsync(instance, secretBox.Id, "Text", readSourceValue: true,
                dataContextPath: "Profile.City");
            Assert.Equal("Scalar", secret.Value.Effective.Kind);
            Assert.Equal("s3cret-value", secret.Value.Effective.Value);
            Assert.NotNull(secret.Binding.Description);
            Assert.Contains("Secret", secret.Binding.Description);
            Assert.NotNull(secret.DataContextProbe);
            Assert.Equal("Read", secret.DataContextProbe!.State);
            Assert.Equal("Hangzhou", secret.DataContextProbe.Value.Value);
            Assert.Equal("Unknown", secret.Binding.Source.SourceValue.Kind);

            // 控件 Name="Password"（非 PasswordChar）同样返回原值。
            var byName = await InspectAsync(instance, passwordNameBox.Id, "Text");
            Assert.Equal("Scalar", byName.Value.Effective.Kind);
            Assert.Equal("Alice", byName.Value.Effective.Value);

            // 观察的初始值与变化样本均携带原值。
            var watch = WatchAsync(instance, secretBox.Id, "Text", durationMilliseconds: 2500);
            await Task.Delay(500, TestContext.Current.CancellationToken);
            await InputAsync(instance, secretBox.Id, "rotated-pass", commit: false);
            var result = await watch;
            Assert.Equal("Elapsed", result.StopReason);
            Assert.Equal("Scalar", result.Initial.Kind);
            Assert.Equal("s3cret-value", result.Initial.Value);
            Assert.Equal("Scalar", result.Current.Kind);
            Assert.Equal("rotated-pass", result.Current.Value);
            var change = result.Changes[^1];
            Assert.Equal("Scalar", change.OldValue.Kind);
            Assert.Equal("s3cret-value", change.OldValue.Value);
            Assert.Equal("Scalar", change.NewValue.Kind);
            Assert.Equal("rotated-pass", change.NewValue.Value);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Watch_RecordsRawValuesAcrossRebinding(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var rebindBox = await FindNodeAsync(instance, "rebindBox");
            var rebindButton = await FindNodeAsync(instance, "rebindButton");
            var unbindButton = await FindNodeAsync(instance, "unbindButton");

            // 观察期重绑：每次变化都保留原值。
            var watch = WatchAsync(instance, rebindBox.Id, "Text", durationMilliseconds: 8000);
            await Task.Delay(500, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(rebindButton.Id, "invoke", null, 0, null, null, false));   // Name → Secret
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(unbindButton.Id, "invoke", null, 0, null, null, false));  // 解除绑定 + 本地值
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(rebindButton.Id, "invoke", null, 0, null, null, false));  // 绑回 Name
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(rebindButton.Id, "invoke", null, 0, null, null, false));  // 再切 Secret
            var result = await watch;

            Assert.Equal("Elapsed", result.StopReason);
            Assert.Equal("Scalar", result.Initial.Kind);
            Assert.Equal("Alice", result.Initial.Value);
            Assert.True(result.Changes.Count >= 5,
                $"Changes={result.Changes.Count}，重绑与解除应留下至少五条记录。");
            Assert.Contains(result.Changes,
                change => change.NewValue.Kind == AgentDiagnosticLabels.Scalar
                    && change.NewValue.Value == "s3cret-value");
            Assert.Equal("Scalar", result.Current.Kind);
            Assert.Equal("s3cret-value", result.Current.Value);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Watch_RecordsRawValuesWhenPasswordCharOrAutomationIdChange(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var pwdBox = await FindNodeAsync(instance, "dynamicPwdBox");
            var autoIdBox = await FindNodeAsync(instance, "dynamicAutoIdBox");
            var pwdButton = await FindNodeAsync(instance, "pwdCharButton");
            var autoIdButton = await FindNodeAsync(instance, "autoIdToggleButton");
            var bumpButton = await FindNodeAsync(instance, "bumpButton");

            // 两路并发观察（Core 上限 4，键为节点+属性）：初值都是 Name 绑定的明文。
            var pwdWatch = WatchAsync(instance, pwdBox.Id, "Text", durationMilliseconds: 5000);
            var autoIdWatch = WatchAsync(instance, autoIdBox.Id, "Text", durationMilliseconds: 5000);
            await Task.Delay(500, TestContext.Current.CancellationToken);

            // 观察期动态开启 PasswordChar / AutomationId；Name 入树后不可改。
            await ActionAsync(instance, new AgentActionRequest(pwdButton.Id, "invoke", null, 0, null, null, false));
            await ActionAsync(instance, new AgentActionRequest(autoIdButton.Id, "invoke", null, 0, null, null, false));
            await Task.Delay(300, TestContext.Current.CancellationToken);
            // 一次改名同时触发两个目标的 Text 变化。
            await ActionAsync(instance, new AgentActionRequest(bumpButton.Id, "invoke", null, 0, null, null, false));

            foreach (var watch in new[] { pwdWatch, autoIdWatch })
            {
                var result = await watch;
                Assert.Equal("Elapsed", result.StopReason);
                Assert.Equal("Scalar", result.Initial.Kind);
                Assert.Equal("Alice", result.Initial.Value);
                var change = Assert.Single(result.Changes);
                Assert.Equal("Scalar", change.OldValue.Kind);
                Assert.Equal("Alice", change.OldValue.Value);
                Assert.Equal("Scalar", change.NewValue.Kind);
                Assert.Equal("Name-1", change.NewValue.Value);
                Assert.Equal("Scalar", result.Current.Kind);
            }
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Update_RejectsStaleTargets_AndAcceptsAttachedMultiWindowAndPopup(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var tempBox = await FindNodeAsync(instance, "tempBox");
            var removeButton = await FindNodeAsync(instance, "removeButton");
            var openSecond = await FindNodeAsync(instance, "openSecondButton");
            var closeSecond = await FindNodeAsync(instance, "closeSecondButton");
            var openPopup = await FindNodeAsync(instance, "openPopupButton");

            // 已脱离视觉树的旧节点：更新必须拒绝，不得对失效目标执行更新。
            await ActionAsync(instance, new AgentActionRequest(removeButton.Id, "invoke", null, 0, null, null, false));
            // 先等树枚举确认节点消失（独立于产品保护的可观察脱树信号），再做拒绝断言。
            await WaitUntilAbsentAsync(instance, "tempBox");
            var detached = await ExpectUpdateErrorAsync(instance, tempBox.Id, "Text", "source");
            Assert.Equal(AgentOutcome.Rejected, detached.Outcome);
            Assert.Contains("脱离", detached.Message, StringComparison.Ordinal);

            // 多窗口正常场景：第二窗口内已附着节点的更新照常受理。
            await ActionAsync(instance, new AgentActionRequest(openSecond.Id, "invoke", null, 0, null, null, false));
            var secondBox = await FindNodeAsync(instance, "secondBox", allRoots: true);
            var multiWindow = await UpdateAsync(instance, secondBox.Id, "Text", "source");
            Assert.Equal(AgentOutcome.Dispatched, multiWindow.Outcome);

            // 窗口关闭后旧节点失效：更新必须拒绝。
            await ActionAsync(instance, new AgentActionRequest(closeSecond.Id, "invoke", null, 0, null, null, false));
            await WaitUntilAbsentAsync(instance, "secondBox", allRoots: true);
            var closed = await ExpectUpdateErrorAsync(instance, secondBox.Id, "Text", "source");
            Assert.Equal(AgentOutcome.Rejected, closed.Outcome);
            Assert.Contains("脱离", closed.Message, StringComparison.Ordinal);

            // Popup 正常场景：弹层打开时子内容已附着，更新照常受理。
            await ActionAsync(instance, new AgentActionRequest(openPopup.Id, "invoke", null, 0, null, null, false));
            var popupBox = await FindNodeAsync(instance, "popupBox", allRoots: true);
            var popupUpdate = await UpdateAsync(instance, popupBox.Id, "Text", "source");
            Assert.Equal(AgentOutcome.Dispatched, popupUpdate.Outcome);

            // 关闭 Popup：子内容脱离，更新同样必须拒绝。
            var closePopup = await FindNodeAsync(instance, "closePopupButton");
            await ActionAsync(instance, new AgentActionRequest(closePopup.Id, "invoke", null, 0, null, null, false));
            await WaitUntilAbsentAsync(instance, "popupBox", allRoots: true);
            var popupClosed = await ExpectUpdateErrorAsync(instance, popupBox.Id, "Text", "source");
            Assert.Equal(AgentOutcome.Rejected, popupClosed.Outcome);
            Assert.Contains("脱离", popupClosed.Message, StringComparison.Ordinal);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Watch_EndsWhenWindowCloses_AndObservesPopupValues(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var openSecond = await FindNodeAsync(instance, "openSecondButton");
            var closeSecond = await FindNodeAsync(instance, "closeSecondButton");

            // 多窗口正常场景：第二窗口内观察正常工作。
            await ActionAsync(instance, new AgentActionRequest(openSecond.Id, "invoke", null, 0, null, null, false));
            var secondBox = await FindNodeAsync(instance, "secondBox", allRoots: true);
            var watch = WatchAsync(instance, secondBox.Id, "Text", durationMilliseconds: 6000);
            await Task.Delay(500, TestContext.Current.CancellationToken);

            // 窗口关闭：观察以 Detached 结束（与控件移除同路径）。
            await ActionAsync(instance, new AgentActionRequest(closeSecond.Id, "invoke", null, 0, null, null, false));
            var stopped = await watch;
            Assert.Equal("Detached", stopped.StopReason);

            // Popup 正常场景：弹层打开时观察可开始并记录真实变化。
            var openPopup = await FindNodeAsync(instance, "openPopupButton");
            await ActionAsync(instance, new AgentActionRequest(openPopup.Id, "invoke", null, 0, null, null, false));
            var popupBox = await FindNodeAsync(instance, "popupBox", allRoots: true);
            var bumpButton = await FindNodeAsync(instance, "bumpButton");
            var popupWatch = WatchAsync(instance, popupBox.Id, "Text", durationMilliseconds: 3000);
            await Task.Delay(500, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(bumpButton.Id, "invoke", null, 0, null, null, false));
            var popupResult = await popupWatch;
            Assert.Equal("Elapsed", popupResult.StopReason);
            Assert.True(popupResult.Total >= 1, $"Total={popupResult.Total}，弹层内的改名应被记录。");
            Assert.Equal("Scalar", popupResult.Initial.Kind);
        }
        finally { Kill(app); }
    }

    [Fact]
    public async Task RestartInvalidatesOldInstanceAndNodeReferences()
    {
        // 重启边界属宿主/发现层，与框架版本无关：固定用 12.2.1 夹具单跑一次。
        var app = Launch(SampleExe("12.2.1"));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            Kill(app);

            // 旧实例上的更新与观察都必须失败并可信地报告未执行，不得冒充成功。
            var updateFailure = await Assert.ThrowsAsync<AgentCallException>(
                () => UpdateAsync(instance, nameBox.Id, "Text", "source"));
            Assert.Equal(AgentOutcome.NotExecuted, updateFailure.Outcome);
            var watchFailure = await Assert.ThrowsAsync<AgentCallException>(
                () => WatchAsync(instance, nameBox.Id, "Text", 500));
            Assert.Equal(AgentOutcome.NotExecuted, watchFailure.Outcome);

            // 重启后新实例、新节点引用照常工作。
            var relaunched = Launch(SampleExe("12.2.1"));
            try
            {
                var newInstance = await WaitInstanceAsync(relaunched.Id);
                var newNameBox = await FindNodeAsync(newInstance, "nameBox");
                var updated = await UpdateAsync(newInstance, newNameBox.Id, "Text", "source");
                Assert.Equal(AgentOutcome.Dispatched, updated.Outcome);
            }
            finally { Kill(relaunched); }
        }
        finally { Kill(app); }
    }

    /// <summary>
    /// 三版本公开描述格式固化（复审实证）：路径型描述是框架路径构建产物（单段 "Name"、多段 "Profile.City"）；
    /// MultiBinding 给固定常量；Observable 绑定在三个目标版本都取不到表达式（NotObserved、无描述）。
    /// 这是「可证实路径才能解除屏蔽」判定的证据基础。
    /// </summary>
    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task BindingDescriptions_AreVerifiablePathsOrConstants(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            var nameBox = await InspectAsync(instance, (await FindNodeAsync(instance, "nameBox")).Id, "Text");
            Assert.Equal("Name", nameBox.Binding.Description);

            var pathProbe = await InspectAsync(instance, (await FindNodeAsync(instance, "pathProbe")).Id, "Text");
            Assert.Equal("Profile.City", pathProbe.Binding.Description);

            var multiBox = await InspectAsync(instance, (await FindNodeAsync(instance, "multiBox")).Id, "Text");
            Assert.Equal("MultiBinding", multiBox.Binding.Description);

            // Observable 绑定取不到公开表达式：无描述证据，走缺证据保守，不构成降级依据。
            var observableBox = await InspectAsync(instance, (await FindNodeAsync(instance, "observableBox")).Id, "Text");
            Assert.Equal("NotObserved", observableBox.Binding.Presence);
            Assert.Null(observableBox.Binding.Description);

            // 敏感路径描述保留框架原文，标识符原样可见。
            var secretBlock = await InspectAsync(instance, (await FindNodeAsync(instance, "secretBlock")).Id, "Text");
            Assert.NotNull(secretBlock.Binding.Description);
            Assert.Contains("Secret", secretBlock.Binding.Description, StringComparison.Ordinal);
        }
        finally { Kill(app); }
    }

    /// <summary>
    /// 复审中危回归：原敏感值重绑到「子路径不可公开读」的 MultiBinding/Observable 时，
    /// 常量描述（"MultiBinding"）与无表达式（Observable）都不可证实为路径，不得作为解除屏蔽的证据；
    /// 重绑回可证实路径的 Name 才恢复明文（保留简单 Secret→Name 行为）。
    /// </summary>
    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Watch_RecordsRawValuesForUnverifiableBindingDescriptions(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var rebindBox = await FindNodeAsync(instance, "rebindBox");
            var rebindButton = await FindNodeAsync(instance, "rebindButton");
            var unverifiableButton = await FindNodeAsync(instance, "unverifiableButton");

            var watch = WatchAsync(instance, rebindBox.Id, "Text", durationMilliseconds: 9000);
            await Task.Delay(500, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(rebindButton.Id, "invoke", null, 0, null, null, false));   // Name → Secret
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(unverifiableButton.Id, "invoke", null, 0, null, null, false)); // → MultiBinding
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(unverifiableButton.Id, "invoke", null, 0, null, null, false)); // → Observable
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await ActionAsync(instance, new AgentActionRequest(unverifiableButton.Id, "invoke", null, 0, null, null, false)); // → Name
            var result = await watch;

            Assert.Equal("Elapsed", result.StopReason);
            Assert.True(result.Total >= 6, $"Total={result.Total}，重绑/解除的分步变化都应被记录。");
            Assert.Equal("Scalar", result.Initial.Kind);
            Assert.Equal("Alice", result.Initial.Value);
            Assert.Equal("Scalar", result.Current.Kind);
            Assert.Equal("Alice", result.Current.Value);
            // MultiBinding 组合文本与 Observable 业务文本同样作为原值出现。
            Assert.Contains(result.Changes,
                change => change.NewValue.Value == "Alice|s3cret-value");
            Assert.Contains(result.Changes,
                change => change.NewValue.Value == "obs-initial");
        }
        finally { Kill(app); }
    }

    // ===== 夹具/调用帮助 =====

    private static string SampleExe(string avaloniaVersion)
    {
        // 共同根与 tests/Fixtures/build-binding-diagnostic-fixtures.ps1 的 -ArtifactsPath 一致。
        var root = Environment.GetEnvironmentVariable("SHARPSIGHT_BINDING_FIXTURES");
        var artifacts = string.IsNullOrWhiteSpace(root)
            ? Path.Combine(TestDataPaths.RepositoryRoot, "tests", "TestData", "BindingDiagnostics")
            : root;
        return Path.Combine(artifacts, "avalonia", avaloniaVersion, "bin", "AvaloniaBindingSample", "release",
            "AvaloniaBindingSample.exe");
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

    private static async Task<AgentFindResult> FindAsync(AgentInstance instance, string automationId, bool allRoots = false)
    {
        var request = new AgentFindRequest(
            Title: null, Text: null, Type: null, AutomationId: automationId,
            Limit: 500, Depth: 0, ScopeNodeId: null, Tree: AgentTreeKind.Visual, AllRoots: allRoots);
        return await AgentClient.InvokeAsync<AgentFindResult>(
            instance, AgentProtocol.MethodFind, request, 10, TestContext.Current.CancellationToken);
    }

    private static async Task<AgentNode> FindNodeAsync(AgentInstance instance, string automationId, int timeoutSeconds = 15, bool allRoots = false)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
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

    /// <summary>有界等待节点从树枚举中消失（独立于观察/更新产品保护的可观察脱树信号）。</summary>
    private static async Task WaitUntilAbsentAsync(AgentInstance instance, string automationId, bool allRoots = false, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            var result = await FindAsync(instance, automationId, allRoots);
            if (result.Total == 0) return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"节点 AutoId={automationId} 在 {seconds}s 内未从树中消失。");
    }

    private static Task<AgentBindingDiagnosticResult> InspectAsync(
        AgentInstance instance, int nodeId, string property, bool readSourceValue = false,
        string? dataContextPath = null)
        => AgentClient.InvokeAsync<AgentBindingDiagnosticResult>(
            instance, AgentProtocol.MethodBindingInspect,
            new AgentBindingRequest(nodeId, property, readSourceValue, dataContextPath), 10,
            TestContext.Current.CancellationToken);

    private static Task<AgentBindingUpdateResult> UpdateAsync(
        AgentInstance instance, int nodeId, string property, string direction)
        => AgentClient.InvokeAsync<AgentBindingUpdateResult>(
            instance, AgentProtocol.MethodBindingUpdate,
            new AgentBindingUpdateRequest(nodeId, property, direction), 10, TestContext.Current.CancellationToken);

    private static Task<AgentPropertyWatchResult> WatchAsync(
        AgentInstance instance, int nodeId, string property, int durationMilliseconds)
        => AgentClient.InvokeAsync<AgentPropertyWatchResult>(
            instance, AgentProtocol.MethodPropertyWatch,
            new AgentPropertyWatchRequest(nodeId, property, durationMilliseconds),
            Math.Max(15, durationMilliseconds / 1000 + 10), TestContext.Current.CancellationToken);

    private static async Task<AgentActionResult> ActionAsync(AgentInstance instance, AgentActionRequest request)
        => await AgentClient.InvokeAsync<AgentActionResult>(
            instance, AgentProtocol.MethodAction, request, 10, TestContext.Current.CancellationToken);

    private static async Task<AgentInputResult> InputAsync(AgentInstance instance, int nodeId, string value, bool commit)
        => await AgentClient.InvokeAsync<AgentInputResult>(
            instance, AgentProtocol.MethodInput, new AgentInputRequest(nodeId, value, commit), 10,
            TestContext.Current.CancellationToken);

    private static async Task<AgentGetResult> GetValueAsync(AgentInstance instance, int nodeId)
        => await AgentClient.InvokeAsync<AgentGetResult>(
            instance, AgentProtocol.MethodGet, new AgentGetRequest(nodeId, "value"), 10,
            TestContext.Current.CancellationToken);

    private static async Task WaitValueAsync(AgentInstance instance, int nodeId, string expected, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = (await GetValueAsync(instance, nodeId)).Value;
            if (last.Contains(expected, StringComparison.Ordinal)) return;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"节点 {nodeId} 在 {seconds}s 内未变为「{expected}」。最近：{last}");
    }

    private static async Task<AgentCallException> ExpectCallErrorAsync(
        AgentInstance instance, AgentBindingRequest request)
    {
        try
        {
            var result = await InspectAsync(instance, request.NodeId, request.Property, request.ReadSourceValue);
            Assert.Fail($"预期检查被拒绝，但实际成功：presence={result.Binding.Presence} status={result.Binding.Status}");
        }
        catch (AgentCallException ex) { return ex; }
        throw new InvalidOperationException();
    }

    private static async Task<AgentCallException> ExpectUpdateErrorAsync(
        AgentInstance instance, int nodeId, string property, string direction)
    {
        try
        {
            var result = await UpdateAsync(instance, nodeId, property, direction);
            Assert.Fail($"预期更新被拒绝，但实际成功：outcome={result.Outcome} observation={result.Observation}");
        }
        catch (AgentCallException ex) { return ex; }
        throw new InvalidOperationException();
    }

    private static async Task<AgentCallException> ExpectWatchErrorAsync(
        AgentInstance instance, int nodeId, string property, int durationMilliseconds)
    {
        try
        {
            var result = await WatchAsync(instance, nodeId, property, durationMilliseconds);
            Assert.Fail($"预期观察被拒绝，但实际成功：stop={result.StopReason} total={result.Total}");
        }
        catch (AgentCallException ex) { return ex; }
        throw new InvalidOperationException();
    }
}
