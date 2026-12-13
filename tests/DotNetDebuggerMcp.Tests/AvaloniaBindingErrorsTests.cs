using System.Diagnostics;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 01 持续绑定错误采集（binding-errors）真实框架回归。夹具是独立 AvaloniaBindingSample
/// （WinExe、无控制台、ShowActivated=false），按 11.3.0/12.0.0/12.2.1 三个目标版本分别构建，
/// 探针控件在主窗口内（ui_find 默认范围即可发现）。
/// 覆盖：真实路径/索引器/转换/回写错误的采集与有限 Reason 分类；历史与当前状态独立；
/// 安装前不补录、setter 吞错与验证错误不发日志的框架边界；原 sink 接受/拒绝分支与转发；
/// 应用包装/替换/恢复下的 Inactive/Active/Replaced 状态机；嵌套显式更新作用域；公开模板的
/// 路径与失败位置按原样保留，异常消息/原始值绝不入库；未发现节点经目标身份聚合后补挂 NodeId。
/// </summary>
[Collection("UiTools")]
public sealed class AvaloniaBindingErrorsTests
{
    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task Start_CapturesRealFrameworkErrors_AndHistorySurvivesRecovery(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            Assert.Equal(avaloniaVersion, instance.FrameworkVersion);
            Assert.Contains(AgentProtocol.MethodBindingErrors, instance.Capabilities);

            var slider = await FindNodeAsync(instance, "errTriggerSlider");
            var nullBox = await FindNodeAsync(instance, "errNullBox");
            var convBox = await FindNodeAsync(instance, "errConvBox");

            // 未启动：状态 Inactive、无开始时间、无记录（安装前的框架错误无法补录）。
            var idle = await QueryAsync(instance);
            Assert.Equal("Inactive", idle.State.Status);
            Assert.Equal("Logger.Sink", idle.State.Channel);
            Assert.Equal("None", idle.State.Coverage);
            Assert.Null(idle.State.StartedAtUtc);
            Assert.Equal("Avalonia", idle.Framework);
            Assert.Equal(instance.InstanceId, idle.InstanceId);
            Assert.Equal(AgentProtocol.BindingErrorCapacity, idle.Capacity);
            Assert.Empty(idle.Records);

            await InvokeAsync(instance, "errTriggerButton");
            Assert.Empty((await QueryAsync(instance)).Records);

            var started = await StartAsync(instance);
            Assert.Equal("Active", started.State.Status);
            Assert.Equal("LogArea.Binding:Warning+", started.State.Coverage);
            Assert.NotNull(started.State.StartedAtUtc);

            // 源链断裂：固定文案归 SourceUnavailable，失败位置是框架模板已给的失败位置（Child 属性段）。
            await InvokeAsync(instance, "errNullButton");
            var afterNull = await WaitRecordsAsync(instance, 0, records =>
                records.Any(r => r.Reason == "SourceUnavailable"), "源链断裂记录");
            var nullRecord = afterNull.Records.Single(r => r.Reason == "SourceUnavailable");
            Assert.Equal("Warning", nullRecord.Level);
            Assert.Equal("TextBox", nullRecord.TargetType);
            Assert.Equal("Text", nullRecord.Property);
            Assert.Equal("Child.Name", nullRecord.Path);
            Assert.Equal("Child", nullRecord.FailurePoint);
            Assert.Equal(nullBox.Id, nullRecord.NodeId);
            Assert.Equal(1L, nullRecord.Count);

            // 恢复当前绑定后，历史记录仍在：历史与当前状态相互独立。
            await InvokeAsync(instance, "errNullButton");
            Assert.Contains("已恢复子项", (await GetValueAsync(instance, nullBox.Id)).Value);
            var afterRecovery = await QueryAsync(instance);
            Assert.Equal(nullRecord.Id, afterRecovery.Records.Single(r => r.Reason == "SourceUnavailable").Id);
            Assert.Equal(1L, afterRecovery.Records.Single(r => r.Reason == "SourceUnavailable").Count);

            // 索引器错误 + FallbackValue 转换失败：一次点击产出 Warning/Error 各一条；
            // 安装前的同目标点击不计入（Count 仍为 1），证明安装前不补录。
            await InvokeAsync(instance, "errTriggerButton");
            var afterTrigger = await WaitRecordsAsync(instance, afterRecovery.NextCursor, records =>
                records.Any(r => r.Reason == "PathError") && records.Any(r => r.Reason == "ConversionFailed"),
                "索引器与回退转换记录");
            var pathError = afterTrigger.Records.Single(r => r.Reason == "PathError");
            Assert.Equal("Warning", pathError.Level);
            Assert.Equal("Slider", pathError.TargetType);
            Assert.Equal("Value", pathError.Property);
            Assert.Equal("Holder.Names[99]", pathError.Path);
            Assert.Equal("[99]", pathError.FailurePoint);
            Assert.Equal(slider.Id, pathError.NodeId);
            Assert.Equal(1L, pathError.Count);
            var conversion = afterTrigger.Records.Single(r => r.Reason == "ConversionFailed");
            Assert.Equal("Error", conversion.Level);
            Assert.Equal("Slider", conversion.TargetType);
            Assert.Equal("Holder.Names[99]", conversion.Path);

            // 转换器抛错（无失败位置模板）：归 ConverterFailed。
            await InvokeAsync(instance, "errConvButton");
            var afterConv = await WaitRecordsAsync(instance, afterTrigger.NextCursor, records =>
                records.Any(r => r.Reason == "ConverterFailed"), "转换器抛错记录");
            var converter = afterConv.Records.Single(r => r.Reason == "ConverterFailed");
            Assert.Equal("Warning", converter.Level);
            Assert.Equal("TextBox", converter.TargetType);
            Assert.Equal("ConvSource", converter.Path);
            Assert.Null(converter.FailurePoint);
            Assert.Equal(convBox.Id, converter.NodeId);

            // 分页：Limit=1 必须给出 HasMore 与可续读游标。
            var page = await QueryAsync(instance, new(Limit: 1));
            Assert.Single(page.Records);
            Assert.True(page.HasMore);
            var next = await QueryAsync(instance, new(After: page.NextCursor, Limit: 100));
            Assert.NotEmpty(next.Records);

            // 停止：状态回 Inactive，历史保留可继续查询；首次采集时间（StartedAtUtc）跨启停轮换不改写。
            var stopped = await StopAsync(instance);
            Assert.Equal("Inactive", stopped.State.Status);
            Assert.Equal("None", stopped.State.Coverage);
            Assert.NotNull(stopped.State.StartedAtUtc);
            var restarted = await StartAsync(instance);
            Assert.Equal(stopped.State.StartedAtUtc, restarted.State.StartedAtUtc);
            Assert.Equal("Active", restarted.State.Status);
            var retained = await QueryAsync(instance, new(Limit: 100));
            Assert.True(retained.Records.Count >= 4, $"停止后历史应保留，实际 {retained.Records.Count}。");
            await StopAsync(instance);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task SourceWrite_Interaction_AsyncAndNestedUpdate_AreCaptured(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var sourceSlider = await FindNodeAsync(instance, "errSourceSlider");
            var setterBox = await FindNodeAsync(instance, "errSetterBox");
            var validBox = await FindNodeAsync(instance, "errValidBox");
            await StartAsync(instance);

            // 交互 + 源写入：TwoWay 提交时 ConvertBack 抛错，框架留下回写方向的转换日志。
            var beforeWrite = await QueryAsync(instance);
            await InputAsync(instance, sourceSlider.Id, "42.5", commit: true);
            var afterWrite = await WaitRecordsAsync(instance, beforeWrite.NextCursor, records =>
                records.Any(r => r.Reason == "ConverterFailed" && r.Path == "SourceNumber"), "源写入回写记录");
            Assert.Equal("Value", afterWrite.Records.Single(r => r.Path == "SourceNumber").Property);

            // 框架边界：输入类型是 TextBox.Text 字符串写入 + UpdateSource 提交；异常源是
            // ProbeViewModel.SetterText 的 setter（InvalidOperationException「setter 拒绝写入」）。
            // 绑定 UpdateSourceTrigger=Explicit：SetCurrentValue 不触发自动回写，只有提交这一次
            // 写入尝试——恰好一次、被框架转成控件级验证错误：输入按契约报 Failed、验证消息含
            // 异常源、源值保持不变，且绝不产生绑定日志记录（历史零增量）。
            var attemptsRead = await FindNodeAsync(instance, "errSetterAttemptsRead");
            var setterSourceRead = await FindNodeAsync(instance, "errSetterSourceRead");
            var beforeSetter = await QueryAsync(instance);
            var setterInput = await InputAsync(instance, setterBox.Id, "x", commit: true);
            Assert.Equal(AgentOutcome.Failed, setterInput.Outcome);
            Assert.NotNull(setterInput.ValidationErrors);
            Assert.Contains("setter 拒绝写入", string.Join("；", setterInput.ValidationErrors!), StringComparison.Ordinal);
            Assert.Equal("1", (await GetValueAsync(instance, attemptsRead.Id)).Value);
            Assert.Equal("只读源", (await GetValueAsync(instance, setterSourceRead.Id)).Value);
            await Task.Delay(400, TestContext.Current.CancellationToken);
            Assert.Equal(beforeSetter.NextCursor, (await QueryAsync(instance)).NextCursor);

            // 框架边界：INotifyDataErrorInfo 验证错误进控件验证列表，但不产生绑定日志记录。
            var beforeValid = await QueryAsync(instance);
            await InvokeAsync(instance, "errValidButton");
            var validation = (await InspectAsync(instance, validBox.Id, "Text")).Validation;
            var issue = Assert.Single(validation);
            Assert.False(string.IsNullOrWhiteSpace(issue.Message));
            await Task.Delay(400, TestContext.Current.CancellationToken);
            Assert.Equal(beforeValid.NextCursor, (await QueryAsync(instance)).NextCursor);

            // 嵌套：先静默装填（只读属性、不发通知——装填本身零日志），再在显式 UpdateTarget 的
            // 同步作用域内首次触发转换错误——临时 capture 与常驻采集同时可见（日志证据 + 历史记录），
            // 摘除后槽位回到采集器。静默源保证三版一致，不依赖重复失败是否被框架抑制。
            var convSilentBox = await FindNodeAsync(instance, "errConvSilentBox");
            var beforeArm = await QueryAsync(instance);
            await InvokeAsync(instance, "errConvSilentButton");
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Equal(beforeArm.NextCursor, (await QueryAsync(instance)).NextCursor);
            var update = await UpdateAsync(instance, convSilentBox.Id, "Text", "target");
            Assert.Equal(AgentOutcome.Dispatched, update.Outcome);
            Assert.NotNull(update.FrameworkLogEvidence);
            Assert.Contains(update.FrameworkLogEvidence!,
                e => e.StartsWith("Warning", StringComparison.Ordinal) || e.StartsWith("Error", StringComparison.Ordinal));
            await WaitRecordsAsync(instance, beforeArm.NextCursor, records =>
                records.Any(r => r.Reason == "ConverterFailed" && r.Path == "SilentConvSource"),
                "作用域内日志同时进入历史");
            var nestedState = await QueryAsync(instance);
            Assert.Equal("Active", nestedState.State.Status);
            Assert.Equal("LogArea.Binding:Warning+", nestedState.State.Coverage);

            // 异步：点击后由后台任务投递回 UI 线程触发的错误同样被采集。
            var beforeAsync = await QueryAsync(instance);
            await InvokeAsync(instance, "errAsyncButton");
            await WaitRecordsAsync(instance, beforeAsync.NextCursor, records =>
                records.Any(r => r.Reason == "SourceUnavailable"), "异步触发的源链断裂记录");

            await StopAsync(instance);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task AppSinkFilterAndReplacement_AreReflectedInStateAndForwarding(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var sinkRead = await FindNodeAsync(instance, "errSinkRead");
            await FindNodeAsync(instance, "errTriggerSlider");
            var baseline = await SinkCountAsync(instance, sinkRead.Id);

            await StartAsync(instance);
            Assert.Equal("Active", (await QueryAsync(instance)).State.Status);

            // 采集态：一次点击产出 Warning+Error 各一条；应用 sink 只启用绑定 Warning——
            // 正常分支（Warning 转发计数 +1）与拒绝分支（Error 被原过滤挡下、不计数）同时成立。
            var cursor = await QueryAsync(instance);
            await InvokeAsync(instance, "errTriggerButton");
            await WaitRecordsAsync(instance, cursor.NextCursor, records => records.Count(r =>
                r.Reason is "PathError" or "ConversionFailed") >= 2, "采集态双记录");
            Assert.Equal(baseline + 1, await SinkCountAsync(instance, sinkRead.Id));

            // 正常停止：状态 Inactive；惰性包装器仍按原 sink 过滤转发（计数继续 +1），但不再采集。
            var stopped = await StopAsync(instance);
            Assert.Equal("Inactive", stopped.State.Status);
            var afterStop = await QueryAsync(instance);
            await InvokeAsync(instance, "errTriggerButton");
            Assert.Equal(baseline + 2, await SinkCountAsync(instance, sinkRead.Id));
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Equal(afterStop.NextCursor, (await QueryAsync(instance)).NextCursor);

            // 应用包装：槽位不再是采集器 → 如实报 Replaced/Unknown（不因仍在链上采集而报 Active）；
            // 包装层透明转发，记录与应用计数都继续增长；恢复后槽位回到采集器 → Active/已验证。
            await StartAsync(instance);
            await InvokeAsync(instance, "errSinkWrapButton");
            Assert.Equal("Replaced", (await QueryAsync(instance)).State.Status);
            Assert.Equal("Unknown", (await QueryAsync(instance)).State.Coverage);
            var wrapped = await QueryAsync(instance);
            await InvokeAsync(instance, "errTriggerButton");
            await WaitRecordsAsync(instance, wrapped.NextCursor, records => records.Count >= 2, "包装期间仍被采集");
            Assert.Equal(baseline + 3, await SinkCountAsync(instance, sinkRead.Id));
            await InvokeAsync(instance, "errSinkRestoreButton");
            var restored = await QueryAsync(instance);
            Assert.Equal("Active", restored.State.Status);
            Assert.Equal("LogArea.Binding:Warning+", restored.State.Coverage);

            // 应用替换（切断链）：记录不再增长（已脱链），应用自己的替换 sink 仍收到 Warning。
            await InvokeAsync(instance, "errSinkReplaceButton");
            Assert.Equal("Replaced", (await QueryAsync(instance)).State.Status);
            var cut = await QueryAsync(instance);
            await InvokeAsync(instance, "errTriggerButton");
            Assert.Equal(baseline + 4, await SinkCountAsync(instance, sinkRead.Id));
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Equal(cut.NextCursor, (await QueryAsync(instance)).NextCursor);

            // 替换后停止：状态准确报 Replaced；恢复槽位后是正常停止的 Inactive。
            var replaced = await StopAsync(instance);
            Assert.Equal("Replaced", replaced.State.Status);
            Assert.Equal("Unknown", replaced.State.Coverage);
            await InvokeAsync(instance, "errSinkRestoreButton");
            Assert.Equal("Inactive", (await QueryAsync(instance)).State.Status);

            // 复用同一惰性包装器重新开始：Active/已验证且恢复采集（不叠新层）。
            await StartAsync(instance);
            var restarted = await QueryAsync(instance);
            Assert.Equal("Active", restarted.State.Status);
            Assert.Equal("LogArea.Binding:Warning+", restarted.State.Coverage);
            await InvokeAsync(instance, "errTriggerButton");
            await WaitRecordsAsync(instance, restarted.NextCursor, records => records.Count >= 2, "复用包装器后恢复采集");
            Assert.Equal(baseline + 5, await SinkCountAsync(instance, sinkRead.Id));
            await StopAsync(instance);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task PublicTemplatePathsAndFailurePointsArePreservedButRawValuesNeverEnterHistory(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var credBox = await FindNodeAsync(instance, "errCredBox");
            var slider = await FindNodeAsync(instance, "errTriggerSlider");
            var convBox = await FindNodeAsync(instance, "errConvBox");
            await StartAsync(instance);

            // 公开模板的路径与失败位置按原样保留（含 Credentials 名称段）。
            var cursor = await QueryAsync(instance);
            await InvokeAsync(instance, "errCredButton");
            var sensitive = await WaitRecordsAsync(instance, cursor.NextCursor, records =>
                records.Any(r => r.Path == "Credentials.Name"), "公开模板路径记录");
            var credRecord = sensitive.Records.Single(r => r.Path == "Credentials.Name");
            Assert.Equal("SourceUnavailable", credRecord.Reason);
            Assert.Equal("TextBox", credRecord.TargetType);
            Assert.Equal("Text", credRecord.Property);
            Assert.Equal("Credentials", credRecord.FailurePoint);
            Assert.Equal(credBox.Id, credRecord.NodeId);

            // 索引器内容：Path 保留框架模板的完整路径（含 [99]），失败位置保留索引器段 [99]。
            await InvokeAsync(instance, "errTriggerButton");
            var indexer = await WaitRecordsAsync(instance, sensitive.NextCursor, records =>
                records.Any(r => r.Reason == "PathError"), "索引器路径记录");
            var pathError = indexer.Records.Single(r => r.Reason == "PathError");
            Assert.Equal("Holder.Names[99]", pathError.Path);
            Assert.Equal("[99]", pathError.FailurePoint);
            Assert.Equal(slider.Id, pathError.NodeId);

            // 原始值与异常消息绝不入库：转换标记、回退值标记只用于进程内分类。
            await InvokeAsync(instance, "errConvButton");
            var withConverter = await WaitRecordsAsync(instance, indexer.NextCursor, records =>
                records.Any(r => r.Reason == "ConverterFailed"), "转换器记录");
            Assert.Equal(convBox.Id, withConverter.Records.Single(r => r.Reason == "ConverterFailed").NodeId);

            var json = AgentJson.Serialize(await QueryAsync(instance, new(Limit: 100)));
            Assert.Contains("Credentials.Name", json, StringComparison.Ordinal);
            Assert.Contains("Holder.Names[99]", json, StringComparison.Ordinal);
            Assert.DoesNotContain("fallback-marker-77ae", json, StringComparison.Ordinal);
            Assert.DoesNotContain("conv-marker-4d2b", json, StringComparison.Ordinal);
            Assert.DoesNotContain("凭据名称", json, StringComparison.Ordinal);

            // 未发现节点先记录（NodeId 为空），发现后同一目标经身份聚合进同一条记录并补挂 NodeId。
            var beforeUnregistered = await QueryAsync(instance);
            await InvokeAsync(instance, "errNullButton");   // Child=null → 错误（此时 errNullBox 未注册）
            await WaitRecordsAsync(instance, beforeUnregistered.NextCursor, records =>
                records.Any(r => r.Reason == "SourceUnavailable" && r.NodeId is null), "未发现节点记录");
            var nullBox = await FindNodeAsync(instance, "errNullBox");
            await InvokeAsync(instance, "errNullButton");   // 恢复
            await InvokeAsync(instance, "errNullButton");   // 再次错误（此时已注册）
            var merged = await WaitRecordsAsync(instance, beforeUnregistered.NextCursor, records =>
                records.Any(r => r.Reason == "SourceUnavailable" && r.NodeId == nullBox.Id), "身份聚合补挂 NodeId");
            var mergedRecord = merged.Records.Single(r => r.Reason == "SourceUnavailable");
            Assert.Equal(2L, mergedRecord.Count);
            Assert.Equal(nullBox.Id, mergedRecord.NodeId);

            await StopAsync(instance);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task GenerationRestart_NewInstanceCapturesWithOwnFirstStartTime(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            await FindNodeAsync(instance, "errTriggerSlider");
            var first = await StartAsync(instance);
            var firstStart = first.State.StartedAtUtc;
            Assert.NotNull(firstStart);

            var beforeRestart = await QueryAsync(instance);
            await InvokeAsync(instance, "errTriggerButton");
            await WaitRecordsAsync(instance, beforeRestart.NextCursor, records => records.Count >= 2, "第一代采集");

            // 真实生命周期重启（fixture 停旧代后从 Hook 入口起新代）：发现记录换新 InstanceId。
            await InvokeAsync(instance, "errGenRestartButton");
            var second = await WaitInstanceChangedAsync(app.Id, instance.InstanceId);

            // 新代次复用仍在全局槽的惰性包装器并恢复采集（外部可观察：状态诚实、记录继续增长）；
            // 新实例保留自己的首次采集时间（??= 语义按实例隔离）。
            var slider = await FindNodeAsync(second, "errTriggerSlider");
            var started = await StartAsync(second);
            Assert.Equal("Active", started.State.Status);
            Assert.Equal("LogArea.Binding:Warning+", started.State.Coverage);
            Assert.NotNull(started.State.StartedAtUtc);
            Assert.NotEqual(firstStart, started.State.StartedAtUtc);

            var beforeSecondTrigger = await QueryAsync(second);
            await InvokeAsync(second, "errTriggerButton");
            var after = await WaitRecordsAsync(second, beforeSecondTrigger.NextCursor,
                records => records.Count(r => r.Reason is "PathError" or "ConversionFailed") >= 2, "新代次采集");
            Assert.Equal(slider.Id, after.Records.Single(r => r.Reason == "PathError").NodeId);

            var stopped = await StopAsync(second);
            Assert.Equal("Inactive", stopped.State.Status);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task StatefulSink_SingleIsEnabledAskAndVerdict_ArePreserved(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            await FindNodeAsync(instance, "errTriggerButton");
            var enabledRead = await FindNodeAsync(instance, "errStatefulEnabledRead");
            var receivedRead = await FindNodeAsync(instance, "errStatefulReceivedRead");
            var probeRead = await FindNodeAsync(instance, "errSinkProbeRead");

            // 安装状态型单次采样 sink 作为“原 sink”（其 IsEnabled(Warning,Binding) 只放行第一次询问），
            // 再启动采集——采集器位于其上方，链上原 sink 的询问次数可被外部读取。
            await InvokeAsync(instance, "errSinkStatefulButton");
            await StartAsync(instance);
            var enabled0 = int.Parse((await GetValueAsync(instance, enabledRead.Id)).Value);
            var received0 = int.Parse((await GetValueAsync(instance, receivedRead.Id)).Value);

            // 两条告警、每条对原 sink 恰好一次询问：第一次放行（Received+1），第二次拒绝（Received 不变）。
            // 若包装器对同一事件二次询问，第一条就会被自己的第二次拒绝丢掉 → 断言失败。
            var cursor = await QueryAsync(instance);
            await InvokeAsync(instance, "errTriggerButton");
            await WaitRecordsAsync(instance, cursor.NextCursor, records => records.Count >= 2, "首条告警记录");
            Assert.Equal(enabled0 + 1, int.Parse((await GetValueAsync(instance, enabledRead.Id)).Value));
            Assert.Equal(received0 + 1, int.Parse((await GetValueAsync(instance, receivedRead.Id)).Value));

            var cursor2 = await QueryAsync(instance);
            await InvokeAsync(instance, "errTriggerButton");
            await WaitRecordsAsync(instance, cursor2.NextCursor, records => records.Count >= 2, "次条告警记录");
            Assert.Equal(enabled0 + 2, int.Parse((await GetValueAsync(instance, enabledRead.Id)).Value));
            Assert.Equal(received0 + 1, int.Parse((await GetValueAsync(instance, receivedRead.Id)).Value));

            // 停采：状态 Inactive，询问次数不变（停止本身不询问原 sink）。
            var stopped = await StopAsync(instance);
            Assert.Equal("Inactive", stopped.State.Status);
            Assert.Equal(enabled0 + 2, int.Parse((await GetValueAsync(instance, enabledRead.Id)).Value));

            // 惰性态探测公开 Logger.IsEnabled：包装器必须委托原 sink——单次已耗尽 → False
            // （若惰性态恒 true，这里会显示 True）。
            await InvokeAsync(instance, "errSinkProbeButton");
            Assert.Equal("False", (await GetValueAsync(instance, probeRead.Id)).Value);
            Assert.Equal(enabled0 + 3, int.Parse((await GetValueAsync(instance, enabledRead.Id)).Value));

            // 惰性态再触发：原 sink 被询问一次（委托）并拒绝 → 告警不再被构造：
            // 询问 +1、递送不变、历史零增量。
            var beforeInert = await QueryAsync(instance);
            await InvokeAsync(instance, "errTriggerButton");
            await Task.Delay(400, TestContext.Current.CancellationToken);
            Assert.Equal(enabled0 + 4, int.Parse((await GetValueAsync(instance, enabledRead.Id)).Value));
            Assert.Equal(received0 + 1, int.Parse((await GetValueAsync(instance, receivedRead.Id)).Value));
            Assert.Equal(beforeInert.NextCursor, (await QueryAsync(instance)).NextCursor);
        }
        finally { Kill(app); }
    }

    // ===== 夹具/调用帮助 =====

    private static string SampleExe(string avaloniaVersion)
    {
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

    /// <summary>等待真实生命周期重启后的新代次发现记录（InstanceId 必须已更换）。</summary>
    private static async Task<AgentInstance> WaitInstanceChangedAsync(int pid, string previousInstanceId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var found = AgentClient.Discover().FirstOrDefault(i => i.Pid == pid);
                if (found is not null && !string.Equals(found.InstanceId, previousInstanceId, StringComparison.Ordinal))
                    return found;
            }
            catch (Exception) { }
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"pid={pid} 在 30s 内未出现新代次实例（旧 instance={previousInstanceId}）。");
        throw new InvalidOperationException();
    }

    private static async Task<AgentNode> FindNodeAsync(AgentInstance instance, string automationId, int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        AgentFindResult? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await AgentClient.InvokeAsync<AgentFindResult>(instance, AgentProtocol.MethodFind,
                new AgentFindRequest(Title: null, Text: null, Type: null, AutomationId: automationId,
                    Limit: 500, Depth: 0, ScopeNodeId: null, Tree: AgentTreeKind.Visual, AllRoots: false),
                10, TestContext.Current.CancellationToken);
            var node = last.Nodes.FirstOrDefault(n =>
                string.Equals(n.AutomationId, automationId, StringComparison.OrdinalIgnoreCase));
            if (node is not null) return node;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"未找到 AutoId={automationId}。最近 total={last?.Total}。");
        throw new InvalidOperationException();
    }

    private static Task<AgentBindingErrorResult> QueryAsync(AgentInstance instance, AgentBindingErrorRequest? request = null)
        => AgentClient.InvokeAsync<AgentBindingErrorResult>(
            instance, AgentProtocol.MethodBindingErrors, request ?? new(), 10, TestContext.Current.CancellationToken);

    private static Task<AgentBindingErrorResult> StartAsync(AgentInstance instance)
        => QueryAsync(instance, new(Action: "start"));

    private static Task<AgentBindingErrorResult> StopAsync(AgentInstance instance)
        => QueryAsync(instance, new(Action: "stop"));

    /// <summary>轮询到 after 游标之后出现满足条件的记录（点击触发的日志与记录之间允许调度延迟）。</summary>
    private static async Task<AgentBindingErrorResult> WaitRecordsAsync(
        AgentInstance instance, long after, Func<IReadOnlyList<AgentBindingErrorRecord>, bool> predicate, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        AgentBindingErrorResult? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await QueryAsync(instance, new(After: after, Limit: 100));
            if (predicate(last.Records)) return last;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        var seen = last is null ? "（无）" : string.Join("；", last.Records.Select(r => $"{r.Reason}/{r.Path}/n={r.Count}"));
        Assert.Fail($"等待绑定错误记录超时（{because}）。after={after} 最近：{seen}");
        throw new InvalidOperationException();
    }

    private static async Task InvokeAsync(AgentInstance instance, string automationId)
    {
        var node = await FindNodeAsync(instance, automationId);
        await AgentClient.InvokeAsync<AgentActionResult>(instance, AgentProtocol.MethodAction,
            new AgentActionRequest(node.Id, "invoke", null, 0, null, null, false), 10,
            TestContext.Current.CancellationToken);
    }

    private static Task<AgentInputResult> InputAsync(AgentInstance instance, int nodeId, string value, bool commit)
        => AgentClient.InvokeAsync<AgentInputResult>(instance, AgentProtocol.MethodInput,
            new AgentInputRequest(nodeId, value, commit), 10, TestContext.Current.CancellationToken);

    private static Task<AgentBindingUpdateResult> UpdateAsync(AgentInstance instance, int nodeId, string property, string direction)
        => AgentClient.InvokeAsync<AgentBindingUpdateResult>(instance, AgentProtocol.MethodBindingUpdate,
            new AgentBindingUpdateRequest(nodeId, property, direction), 10, TestContext.Current.CancellationToken);

    private static Task<AgentBindingDiagnosticResult> InspectAsync(AgentInstance instance, int nodeId, string property)
        => AgentClient.InvokeAsync<AgentBindingDiagnosticResult>(instance, AgentProtocol.MethodBindingInspect,
            new AgentBindingRequest(nodeId, property), 10, TestContext.Current.CancellationToken);

    private static Task<AgentGetResult> GetValueAsync(AgentInstance instance, int nodeId)
        => AgentClient.InvokeAsync<AgentGetResult>(instance, AgentProtocol.MethodGet,
            new AgentGetRequest(nodeId, "value"), 10, TestContext.Current.CancellationToken);

    private static async Task<int> SinkCountAsync(AgentInstance instance, int nodeId)
    {
        var text = (await GetValueAsync(instance, nodeId)).Value;
        if (int.TryParse(text, out var count)) return count;
        Assert.Fail($"errSinkRead 不是数字：{text}");
        throw new InvalidOperationException();
    }
}
