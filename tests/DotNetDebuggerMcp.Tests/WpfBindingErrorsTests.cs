using System.Diagnostics;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 01 WPF 绑定错误采集真实夹具回归（net8.0-windows 与 net10.0-windows）。
/// 夹具源码：tests/Fixtures/WpfBindingDiagnosticSample（BindingErrorFixture.cs 提供
/// SHARPSIGHT_BINDING_TRACE=1 时的宿主侧追踪开关、NotifyOnValidationError=true 的探针框
/// bindingErrorProbeBox 与 bindingErrorProbe 按钮）；产物由
/// tests/Fixtures/build-binding-diagnostic-fixtures.ps1 输出到
/// &lt;SHARPSIGHT_BINDING_FIXTURES&gt;/wpf/&lt;tfm&gt;/bin/WpfBindingDiagnosticSample/release_&lt;tfm&gt;/。
/// 断言只覆盖框架公开证据：稳定事件号、级别、白名单 Reason、验证事件的结构化节点字段，
/// 以及能力边界（宿主未开追踪时追踪通道静默、仅 Validation.Error 可用）。
/// </summary>
[Collection("UiTools")]
public sealed class WpfBindingErrorsTests
{
    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task StartStopIsIdempotentAndHistoryOutlivesStop(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework, enableTrace: true);
        var initial = await fixture.Query();
        Assert.Equal("Inactive", initial.State.Status);
        Assert.Null(initial.State.StartedAtUtc);
        Assert.Empty(initial.Records);

        var started = await fixture.Errors(new AgentBindingErrorRequest(Action: "start"));
        Assert.Equal("Active", started.State.Status);
        Assert.NotNull(started.State.StartedAtUtc);

        var restarted = await fixture.Errors(new AgentBindingErrorRequest(Action: "start"));
        Assert.Equal(started.State.StartedAtUtc, restarted.State.StartedAtUtc);

        await fixture.Input("editor", "throw");
        await fixture.Update("editor", "source");
        var recorded = await fixture.WaitUntil(
            result => result.Records.Any(record => record.Reason == "SourceUpdateFailed"),
            "源写入失败未被采集");
        var failure = recorded.Records.First(record => record.Reason == "SourceUpdateFailed");
        Assert.Equal(8, failure.EventId);
        Assert.Equal("Error", failure.Level);

        var stopped = await fixture.Errors(new AgentBindingErrorRequest(Action: "stop"));
        Assert.Equal("Inactive", stopped.State.Status);
        Assert.Contains(stopped.Records, record => record.Reason == "SourceUpdateFailed");
        await fixture.Errors(new AgentBindingErrorRequest(Action: "stop"));

        // 停止后触发新的失败：历史保持不变（采集已解除）。
        var before = await fixture.Query();
        await fixture.Input("converted", "converter-throws");
        await Assert.ThrowsAsync<AgentCallException>(() => fixture.Update("converted", "source"));
        await Task.Delay(400, TestContext.Current.CancellationToken);
        var after = await fixture.Query();
        Assert.Equal(AgentJson.Serialize(before.Records), AgentJson.Serialize(after.Records));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task RealWpfTraceFailuresCarryStableEventIdsWithoutMessageData(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework, enableTrace: true);
        await fixture.Errors(new AgentBindingErrorRequest(Action: "start"));

        // 路径错误：fallback 绑定带 FallbackValue，WPF 按 Warning 级报出事件 40。
        await fixture.Update("fallback", "target");
        var pathPage = await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 40), "路径错误事件 40 未出现");
        var path = pathPage.Records.First(record => record.EventId == 40);
        Assert.Equal("PathError", path.Reason);
        Assert.Equal("Warning", path.Level);
        Assert.Null(path.Path);      // 不解析、不保存消息中的数据值
        Assert.Null(path.FailurePoint);
        Assert.Null(path.NodeId);    // 追踪事件没有结构化目标，不猜节点

        // Convert：string→double 默认转换每次传输必失败（DefaultValueConverter 抛出被 ConvertHelper
        // 捕获），WPF 稳定报出事件 6。用户转换器 Convert/ConvertBack 抛异常属 WPF 故意不捕获、
        // 不落 trace 的路径（BindingExpression 注释 "call it without catching exceptions (bug 992237)"），
        // 实测会直接终止进程，不能用作探针。
        await fixture.Update("bindingErrorProbeConvert", "target", property: "Width");
        var convertPage = await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 6), "转换失败事件 6 未出现");
        var convert = convertPage.Records.First(record => record.EventId == 6);
        Assert.Equal("ConverterFailed", convert.Reason);
        Assert.Equal("Error", convert.Level);
        Assert.Null(convert.NodeId);

        // 源写入：源 setter 抛异常，WPF 报出事件 8。
        await fixture.Input("editor", "throw");
        await fixture.Update("editor", "source");
        var sourcePage = await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 8), "源写入失败事件 8 未出现");
        var source = sourcePage.Records.First(record => record.EventId == 8);
        Assert.Equal("SourceUpdateFailed", source.Reason);
        Assert.Equal("Error", source.Level);
        Assert.Null(source.NodeId);

        var state = await fixture.Query();
        Assert.Equal("Active", state.State.Status);
        Assert.False(state.HistoryIncomplete);
        Assert.Equal(0, state.EvictedRecords);
        Assert.True(state.Capacity > 0);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task WithoutHostTraceSwitchOnlyValidationChannelRemainsUseful(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework, enableTrace: false);
        var started = await fixture.Errors(new AgentBindingErrorRequest(Action: "start"));
        Assert.Equal("Limited", started.State.Status);
        Assert.Contains("Validation.Error", started.State.Coverage);

        // 追踪通道静默：路径与源写入失败都不产生带事件号的记录（Agent 不改开关）。
        await fixture.Update("fallback", "target");
        await fixture.Input("editor", "throw");
        await fixture.Update("editor", "source");
        await Task.Delay(400, TestContext.Current.CancellationToken);
        var silent = await fixture.Query();
        Assert.DoesNotContain(silent.Records, record => record.EventId is not null);

        // 验证通道不依赖追踪开关：规则错误带结构化节点字段（探针框绑定声明了 NotifyOnValidationError）。
        var probeBoxId = await fixture.Find("bindingErrorProbeBox");
        await fixture.Input("bindingErrorProbeBox", "blocked");
        await fixture.Update("bindingErrorProbeBox", "source");
        var blocked = await fixture.WaitUntil(
            result => result.Records.Any(record => record.Reason == "ValidationFailed"),
            "验证错误未被采集");
        var validation = blocked.Records.First(record => record.Reason == "ValidationFailed");
        Assert.Equal("Error", validation.Level);
        Assert.Equal(probeBoxId, validation.NodeId);
        Assert.Equal("TextBox", validation.TargetType);
        Assert.Equal("Text", validation.Property);
        Assert.Equal("Name", validation.Path);
        Assert.Equal("BlockedNameRule", validation.FailurePoint);
        Assert.Null(validation.EventId);

        // INotifyDataErrorInfo 的错误在 update 返回后异步到达，按同一键聚合计数。
        await fixture.Input("bindingErrorProbeBox", "notify");
        await fixture.Update("bindingErrorProbeBox", "source");
        var notified = await fixture.WaitUntil(
            result => result.Records.Any(record =>
                record.FailurePoint == "NotifyDataErrorValidationRule" && record.Count >= 2),
            "异步通知验证错误未按计数聚合");
        Assert.Equal(probeBoxId, notified.Records.First(record =>
            record.FailurePoint == "NotifyDataErrorValidationRule").NodeId);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ProbeButtonRaiseClickProducesFreshFailuresEachClick(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework, enableTrace: true);
        await fixture.Errors(new AgentBindingErrorRequest(Action: "start"));
        var probeBoxId = await fixture.Find("bindingErrorProbeBox");
        var probeId = await fixture.Find("bindingErrorProbe");

        await fixture.Action(probeId, "raise-click");
        var first = await fixture.WaitUntil(
            result => result.Records.Any(record =>
                record.Reason == "ValidationFailed" && record.NodeId == probeBoxId),
            "探针点击未产生验证错误");
        var validation = first.Records.First(record =>
            record.Reason == "ValidationFailed" && record.NodeId == probeBoxId);
        Assert.Equal("BlockedNameRule", validation.FailurePoint);
        Assert.Equal("TextBox", validation.TargetType);
        Assert.Equal("Text", validation.Property);
        Assert.Equal(1, validation.Count);   // 冒泡路由去重：单击一次恰好一条

        var tracePage = await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 8), "探针点击未产生事件 8");
        Assert.Equal("SourceUpdateFailed", tracePage.Records.First(record => record.EventId == 8).Reason);

        // 同一聚合键的再次发生：游标前进、计数增长，供增量查询感知。
        var cursor = first.NextCursor;
        await fixture.Action(probeId, "raise-click");
        var second = await fixture.WaitUntil(
            result => result.Records.Any(record =>
                record.Reason == "ValidationFailed" && record.NodeId == probeBoxId && record.Cursor > cursor),
            "第二次点击未推进历史游标");
        var repeated = second.Records.First(record =>
            record.Reason == "ValidationFailed" && record.NodeId == probeBoxId);
        Assert.Equal(2, repeated.Count);
        Assert.True(repeated.Cursor > cursor);
    }

    /// <summary>
    /// 真实全局锁开关序列（翻转由宿主探针按钮完成，Agent 不改开关）：
    /// Active → 宿主关锁降级 Limited → Stop（锁关，inert 单例留列表）→ 仍关锁 Start 拒挂 Limited →
    /// 宿主重开锁后本代次未挂接仍 Limited（防误报 Active）→ Stop+Start → Active（复用同一单例）→
    /// 单次触发恰好 +1（无重复挂接、无惰性监听器积攒）。
    /// </summary>
    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task GlobalLockToggleKeepsStateHonestAndNeverDuplicatesRecords(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework, enableTrace: true);
        var toggle = await fixture.Find("bindingErrorLockToggle");

        var active = await fixture.Errors(new AgentBindingErrorRequest(Action: "start"));
        Assert.Equal("Active", active.State.Status);

        // 追踪 Active 时宿主关闭全局锁 → 活体复核降级 Limited，不误报 Active。
        await fixture.Action(toggle, "raise-click");
        var disabled = await fixture.WaitUntil(
            result => result.State.Status == "Limited" && result.State.Coverage.Contains("已被宿主关闭"),
            "关闭全局锁后未降级为 Limited");
        Assert.Equal("Limited", disabled.State.Status);

        // Stop：锁仍关 → 不动列表，inert 单例保留在列表。
        var stopped = await fixture.Errors(new AgentBindingErrorRequest(Action: "stop"));
        Assert.Equal("Inactive", stopped.State.Status);

        // 仍关锁时 Start → 拒绝挂接 → 本代次 Limited（注明未挂接原因）。
        var startedWhileLocked = await fixture.Errors(new AgentBindingErrorRequest(Action: "start"));
        Assert.Equal("Limited", startedWhileLocked.State.Status);
        Assert.Contains("Trace.UseGlobalLock=false", startedWhileLocked.State.Coverage);

        // 宿主重新开启全局锁：本代次尚未挂接当代输出，依然 Limited，不得因列表里残留 inert 而报 Active。
        await fixture.Action(toggle, "raise-click");
        var enabledStillLimited = await fixture.Query();
        Assert.Equal("Limited", enabledStillLimited.State.Status);
        Assert.Contains("Trace.UseGlobalLock=false", enabledStillLimited.State.Coverage);

        // Stop 再 Start：锁已开 → 摘除旧 inert、重新挂接同一单例 → Active。
        await fixture.Errors(new AgentBindingErrorRequest(Action: "stop"));
        var activeAgain = await fixture.Errors(new AgentBindingErrorRequest(Action: "start"));
        Assert.Equal("Active", activeAgain.State.Status);

        // 单次触发只增一次：若开关切换期间积攒了重复监听器，计数会 +2。
        await fixture.Update("fallback", "target");
        var first = await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 40), "首次触发未产生事件 40");
        var count1 = first.Records.First(record => record.EventId == 40).Count;
        await fixture.Update("fallback", "target");
        var second = await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 40 && record.Count > count1),
            "第二次触发未推进事件 40 计数");
        Assert.Equal(count1 + 1, second.Records.First(record => record.EventId == 40).Count);
    }

    private sealed class Fixture(Process process, AgentInstance instance) : IDisposable
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public static async Task<Fixture> StartAsync(string framework, bool enableTrace)
        {
            var root = Environment.GetEnvironmentVariable("SHARPSIGHT_BINDING_FIXTURES")
                ?? Path.Combine(TestDataPaths.RepositoryRoot, "tests", "TestData", "BindingDiagnostics");
            var exe = Path.Combine(root, "wpf", framework, "bin", "WpfBindingDiagnosticSample", $"release_{framework}",
                "WpfBindingDiagnosticSample.exe");
            Assert.True(File.Exists(exe), $"缺少真实夹具 {exe}，请运行 tests/Fixtures/build-binding-diagnostic-fixtures.ps1。");
            var startInfo = new ProcessStartInfo(exe)
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            if (enableTrace) startInfo.Environment[BindingErrorEnvironment.TraceVariable] = "1";
            var process = Process.Start(startInfo)!;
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
            catch { DisposeProcess(process); throw; }
        }

        public Task<T> Invoke<T>(string method, object request)
            => AgentClient.InvokeAsync<T>(instance, method, request, 8, Token);

        public Task<AgentBindingErrorResult> Errors(AgentBindingErrorRequest request)
            => Invoke<AgentBindingErrorResult>(AgentProtocol.MethodBindingErrors, request);

        public Task<AgentBindingErrorResult> Query(AgentBindingErrorRequest? request = null)
            => Errors(request ?? new AgentBindingErrorRequest());

        public async Task<AgentBindingErrorResult> WaitUntil(
            Func<AgentBindingErrorResult, bool> predicate, string expectation)
        {
            AgentBindingErrorResult last = await Query();
            for (var attempt = 0; attempt < 40 && !predicate(last); attempt++)
            {
                await Task.Delay(100, Token);
                last = await Query();
            }
            if (!predicate(last))
                Assert.Fail($"{expectation}；实际记录：{AgentJson.Serialize(last.Records)}");
            return last;
        }

        public async Task<int> Find(string id, bool allRoots = false)
        {
            var request = new AgentFindRequest(null, null, null, id, 20, 20, null, AgentTreeKind.Visual, allRoots);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var result = await Invoke<AgentFindResult>(AgentProtocol.MethodFind, request);
                var match = result.Nodes.SingleOrDefault(node => node.AutomationId == id);
                if (match is not null) return match.Id;
                await Task.Delay(100, Token);
            }
            throw new InvalidOperationException($"WPF 夹具未找到 {id}。");
        }

        public async Task Input(string id, string value)
            => await Invoke<AgentInputResult>(AgentProtocol.MethodInput,
                new AgentInputRequest(await Find(id), value, false));

        public async Task Update(string id, string direction, string property = "Text")
            => await Invoke<AgentBindingUpdateResult>(AgentProtocol.MethodBindingUpdate,
                new AgentBindingUpdateRequest(await Find(id), property, direction));

        public async Task Action(int nodeId, string verb)
            => await Invoke<AgentActionResult>(AgentProtocol.MethodAction,
                new AgentActionRequest(nodeId, verb, null, 0, null, null));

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

    private static class BindingErrorEnvironment
    {
        internal const string TraceVariable = "SHARPSIGHT_BINDING_TRACE";
    }
}
