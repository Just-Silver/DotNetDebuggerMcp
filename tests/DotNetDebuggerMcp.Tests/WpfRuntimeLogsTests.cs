using System.Diagnostics;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 04 WPF 运行时日志（runtime-logs）真实夹具回归（net8.0-windows 与 net10.0-windows）。
/// 夹具与 Phase 01 绑定错误同一产物：tests/Fixtures/WpfBindingDiagnosticSample，SHARPSIGHT_BINDING_TRACE=1
/// 时由宿主自身启用 DataBinding 追踪（Agent 只被动挂接、从不改开关）。
/// 断言只覆盖框架公开证据：事件号、级别、TraceSource 类别、消息文本边界，以及宿主未开追踪时通道就绪但静默。
/// </summary>
[Collection("UiTools")]
public sealed class WpfRuntimeLogsTests
{
    private const string TraceVariable = "SHARPSIGHT_BINDING_TRACE";

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task StartStopIsIdempotentAndHistoryOutlivesStop(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework, enableTrace: true);
        var initial = await fixture.Logs();
        Assert.Equal("Inactive", initial.State.Status);
        Assert.Equal("PresentationTraceSources", initial.State.Channel);
        Assert.Null(initial.State.StartedAtUtc);
        Assert.Empty(initial.Records);
        Assert.Equal(AgentRuntimeLogProtocol.Capacity, initial.Capacity);

        var started = await fixture.Logs(new(Action: "start"));
        Assert.Equal("Active", started.State.Status);
        Assert.Contains("不改 Switch/Refresh", started.State.Coverage);
        Assert.NotNull(started.State.StartedAtUtc);

        var restarted = await fixture.Logs(new(Action: "start"));
        Assert.Equal(started.State.StartedAtUtc, restarted.State.StartedAtUtc);

        // 真实框架证据：路径错误按宿主开启的 DataBinding 追踪报出事件 40（Warning）。
        await fixture.Update("fallback", "target");
        var pathPage = await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 40), "路径错误事件 40 未出现");
        var path = pathPage.Records.First(record => record.EventId == 40);
        Assert.Equal("Warning", path.Level);
        Assert.Equal("System.Windows.Data", path.Category);   // 类别=公开 TraceSource 的真实名
        Assert.Null(path.Source);              // 追踪事件没有日志对象来源
        Assert.False(string.IsNullOrEmpty(path.Text), "追踪消息应带文本");
        Assert.True(path.Text.Length <= AgentRuntimeLogProtocol.MaxTextChars);

        // 源写入失败：事件 8（Error）。
        await fixture.Input("editor", "throw");
        await fixture.Update("editor", "source");
        var sourcePage = await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 8), "源写入失败事件 8 未出现");
        var source = sourcePage.Records.First(record => record.EventId == 8);
        Assert.Equal("Error", source.Level);
        Assert.Equal("System.Windows.Data", source.Category);

        // 类别筛选：只命中 DataBinding 源；未启用的源（如 Markup）恒空。
        var bindingOnly = await fixture.Logs(new(Category: "System.Windows.Data", Limit: 100));
        Assert.Contains(bindingOnly.Records, record => record.EventId == 40);
        var markupOnly = await fixture.Logs(new(Category: "System.Windows.Markup", Limit: 100));
        Assert.Empty(markupOnly.Records);

        // 停止：状态回 Inactive，历史保留；停止后新事件不再入库。
        var stopped = await fixture.Logs(new(Action: "stop"));
        Assert.Equal("Inactive", stopped.State.Status);
        Assert.NotNull(stopped.State.StartedAtUtc);
        Assert.Contains(stopped.Records, record => record.EventId == 40);

        var beforeSilence = await fixture.Logs(new(Limit: 100));
        await fixture.Update("fallback", "target");
        await Task.Delay(400, TestContext.Current.CancellationToken);
        var afterSilence = await fixture.Logs(new(Limit: 100));
        Assert.Equal(beforeSilence.CurrentCursor, afterSilence.CurrentCursor);

        // 真实生命周期：stop→start 后可继续采集（占用/挂接可重试）。
        var restartedAfterStop = await fixture.Logs(new(Action: "start"));
        Assert.Equal("Active", restartedAfterStop.State.Status);
        await fixture.Update("fallback", "target");
        await fixture.WaitUntil(
            result => result.Records.Any(record => record.EventId == 40 && record.Cursor > afterSilence.CurrentCursor),
            "stop→start 后未继续采集事件 40");
        await fixture.Logs(new(Action: "stop"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task WithoutHostTraceSwitchTheChannelStaysReadyButSilent(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework, enableTrace: false);
        var started = await fixture.Logs(new(Action: "start"));
        Assert.Equal("Active", started.State.Status);
        Assert.Contains("不改 Switch", started.State.Coverage);

        // 宿主未开追踪：Agent 不改开关，通道挂接就绪但静默（无事件号记录）。
        await fixture.Update("fallback", "target");
        await fixture.Input("editor", "throw");
        await fixture.Update("editor", "source");
        await Task.Delay(400, TestContext.Current.CancellationToken);
        var silent = await fixture.Logs(new(Limit: 100));
        Assert.DoesNotContain(silent.Records, record => record.EventId is not null);

        await fixture.Logs(new(Action: "stop"));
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
            if (enableTrace) startInfo.Environment[TraceVariable] = "1";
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
                        Assert.Contains(AgentRuntimeLogProtocol.Method, instance.Capabilities);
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

        public Task<AgentRuntimeLogResult> Logs(AgentRuntimeLogRequest? request = null)
            => Invoke<AgentRuntimeLogResult>(AgentRuntimeLogProtocol.Method, request ?? new());

        public async Task<AgentRuntimeLogResult> WaitUntil(
            Func<AgentRuntimeLogResult, bool> predicate, string expectation)
        {
            AgentRuntimeLogResult last = await Logs(new(Limit: 100));
            for (var attempt = 0; attempt < 40 && !predicate(last); attempt++)
            {
                await Task.Delay(100, Token);
                last = await Logs(new(Limit: 100));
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
