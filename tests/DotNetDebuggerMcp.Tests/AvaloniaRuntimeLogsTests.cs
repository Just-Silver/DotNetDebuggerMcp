using System.Diagnostics;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 04 Avalonia 运行时日志（runtime-logs）真实框架回归（11.3.0/12.0.0/12.2.1）。
/// 夹具是独立 AvaloniaBindingSample（WinExe、无控制台、ShowActivated=false），原消费链为
/// 应用自己的 AppErrorSink（Binding 仅放行 Warning）+ LogToTrace。
/// 断言只覆盖框架公开证据：实际送达原 sink 的日志才被观察（原 sink 拒绝的级别不构造、不入库）、
/// 模板/占位符/字符串参数合成边界（对象绝不 ToString）、不透明链路如实 Replaced/Unknown、
/// Logger.Sink 为空时不安装新消费者且可在应用启用后重试安装。
/// </summary>
[Collection("UiTools")]
public sealed class AvaloniaRuntimeLogsTests
{
    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task StartObservesOnlyLogsDeliveredToTheAppSink(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var trigger = await FindNodeAsync(instance, "errTriggerButton");
            var sinkRead = await FindNodeAsync(instance, "errSinkRead");
            var baseline = await SinkCountAsync(instance, sinkRead.Id);

            var idle = await QueryAsync(instance);
            Assert.Equal("Inactive", idle.State.Status);
            Assert.Equal("Logger.Sink", idle.State.Channel);
            Assert.Null(idle.State.StartedAtUtc);
            Assert.Equal(AgentRuntimeLogProtocol.Capacity, idle.Capacity);
            Assert.Empty(idle.Records);

            // 安装前不补录：启动前触发的真实日志不进历史。
            await InvokeAsync(instance, trigger.Id);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Empty((await QueryAsync(instance)).Records);
            var afterPreStart = await SinkCountAsync(instance, sinkRead.Id);
            Assert.Equal(baseline + 1, afterPreStart);   // 应用 sink 照常收到绑定 Warning

            var started = await StartAsync(instance);
            Assert.Equal("Active", started.State.Status);
            Assert.Contains("实际送达", started.State.Coverage);
            Assert.NotNull(started.State.StartedAtUtc);

            // 真实框架告警：索引错误的 Warning 被应用 sink 放行 → 实际送达包装器 → 入库。
            await InvokeAsync(instance, trigger.Id);
            var page = await WaitRecordsAsync(instance, 0,
                records => records.Any(record => record.Level == "Warning" && record.Category == "Binding"),
                "送达的绑定告警记录");
            var warning = page.Records.First(record => record.Level == "Warning" && record.Category == "Binding");
            Assert.Equal("Warning", warning.Level);
            Assert.Equal("Binding", warning.Category);
            Assert.NotNull(warning.Source);                     // 来源=日志对象类型名（元数据）
            Assert.Contains("An error occurred binding", warning.Text, StringComparison.Ordinal);
            Assert.Contains("{Property}", warning.Text, StringComparison.Ordinal);   // 对象参数保留占位符，绝不 ToString
            Assert.Contains("Holder.Names[99]", warning.Text, StringComparison.Ordinal); // 字符串参数按原文合成
            Assert.True(warning.Text.Length <= AgentRuntimeLogProtocol.MaxTextChars);

            // 原 sink 拒绝的级别：AppErrorSink 只放行 Binding Warning → Error 不被构造、观察不到。
            Assert.DoesNotContain(page.Records, record => record.Level is "Error" or "Fatal");
            Assert.Equal(afterPreStart + 1, await SinkCountAsync(instance, sinkRead.Id)); // 转发不受影响

            // 停止：状态回 Inactive，历史保留，停止后新事件不再入库，但惰性转发继续送达应用 sink。
            var stopped = await StopAsync(instance);
            Assert.Equal("Inactive", stopped.State.Status);
            Assert.NotNull(stopped.State.StartedAtUtc);
            var beforeSilence = await QueryAsync(instance);
            await InvokeAsync(instance, trigger.Id);
            await Task.Delay(400, TestContext.Current.CancellationToken);
            var afterSilence = await QueryAsync(instance);
            Assert.Equal(beforeSilence.CurrentCursor, afterSilence.CurrentCursor);
            Assert.Equal(afterPreStart + 2, await SinkCountAsync(instance, sinkRead.Id));

            // 真实生命周期：stop→start 后继续采集。
            var restarted = await StartAsync(instance);
            Assert.Equal("Active", restarted.State.Status);
            await InvokeAsync(instance, trigger.Id);
            await WaitRecordsAsync(instance, afterSilence.CurrentCursor,
                records => records.Any(record => record.Level == "Warning" && record.Category == "Binding"),
                "stop→start 后继续采集");
            await StopAsync(instance);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task OpaqueSinkChainIsReportedHonestlyWithoutInterruptingDelivery(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var trigger = await FindNodeAsync(instance, "errTriggerButton");
            await StartAsync(instance);
            Assert.Equal("Active", (await QueryAsync(instance)).State.Status);

            // 应用包装（链顶变成不透明 sink）：如实 Replaced/Unknown，透明转发下记录继续增长。
            await InvokeAsync(instance, (await FindNodeAsync(instance, "errSinkWrapButton")).Id);
            var wrapped = await QueryAsync(instance);
            Assert.Equal("Replaced", wrapped.State.Status);
            Assert.Equal("Unknown", wrapped.State.Coverage);
            await InvokeAsync(instance, trigger.Id);
            var duringWrap = await WaitRecordsAsync(instance, wrapped.NextCursor,
                records => records.Any(record => record.Level == "Warning" && record.Category == "Binding"),
                "包装期间仍被观察");

            // 恢复：槽位回到已知链 → Active。
            await InvokeAsync(instance, (await FindNodeAsync(instance, "errSinkRestoreButton")).Id);
            Assert.Equal("Active", (await QueryAsync(instance)).State.Status);

            // 应用整体替换（切断链）：Replaced/Unknown，记录冻结，应用自己的 sink 仍收到 Warning。
            var countBeforeCut = await SinkCountAsync(instance, (await FindNodeAsync(instance, "errSinkRead")).Id);
            await InvokeAsync(instance, (await FindNodeAsync(instance, "errSinkReplaceButton")).Id);
            var cut = await QueryAsync(instance);
            Assert.Equal("Replaced", cut.State.Status);
            await InvokeAsync(instance, trigger.Id);
            await Task.Delay(400, TestContext.Current.CancellationToken);
            var frozen = await QueryAsync(instance);
            Assert.Equal(duringWrap.NextCursor, frozen.NextCursor);
            Assert.Equal(countBeforeCut + 1,
                await SinkCountAsync(instance, (await FindNodeAsync(instance, "errSinkRead")).Id));

            // 替换后停止仍如实报 Replaced；恢复槽位后是正常停止的 Inactive。
            var stopped = await StopAsync(instance);
            Assert.Equal("Replaced", stopped.State.Status);
            await InvokeAsync(instance, (await FindNodeAsync(instance, "errSinkRestoreButton")).Id);
            Assert.Equal("Inactive", (await QueryAsync(instance)).State.Status);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task AbsentSinkIsNotReplacedByANewConsumer(string avaloniaVersion)
    {
        using var app = Launch(SampleExe(avaloniaVersion));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var trigger = await FindNodeAsync(instance, "errTriggerButton");
            var nullRead = await FindNodeAsync(instance, "errSinkNullRead");
            var restore = await FindNodeAsync(instance, "errSinkRestoreButton");

            // 应用把 Logger.Sink 置空（未启用日志 sink）。
            await InvokeAsync(instance, (await FindNodeAsync(instance, "errSinkNullButton")).Id);

            var unavailable = await StartAsync(instance);
            Assert.Equal("Unavailable", unavailable.State.Status);
            Assert.Contains("Logger.Sink 为空", unavailable.State.Coverage);

            // 不安装新消费者：槽位仍为空（探针读到 True），绝不因诊断改写 Logger.Sink。
            await InvokeAsync(instance, (await FindNodeAsync(instance, "errSinkNullProbeButton")).Id);
            Assert.Equal("True", (await GetValueAsync(instance, nullRead.Id)).Value);

            // 应用恢复日志 sink 后再次 start：安装窗口仍未消费 → 此时安装并进入 Active。
            await InvokeAsync(instance, restore.Id);
            var activated = await StartAsync(instance);
            Assert.Equal("Active", activated.State.Status);
            await InvokeAsync(instance, (await FindNodeAsync(instance, "errSinkNullProbeButton")).Id);
            Assert.Equal("False", (await GetValueAsync(instance, nullRead.Id)).Value);

            // 恢复后真实日志照常被观察。
            await InvokeAsync(instance, trigger.Id);
            var page = await WaitRecordsAsync(instance, 0,
                records => records.Any(record => record.Level == "Warning" && record.Category == "Binding"),
                "恢复 sink 后的告警记录");
            var observed = page.Records.First(record => record.Level == "Warning" && record.Category == "Binding");
            Assert.Equal("Warning", observed.Level);
            Assert.Equal("Binding", observed.Category);

            await StopAsync(instance);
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
                if (instance is not null)
                {
                    Assert.Contains(AgentRuntimeLogProtocol.Method, instance.Capabilities);
                    return instance;
                }
            }
            catch (Exception) { }
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"pid={pid} 在 60s 内未暴露运行时 Agent 发现文件。");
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

    private static Task<AgentRuntimeLogResult> QueryAsync(AgentInstance instance, AgentRuntimeLogRequest? request = null)
        => AgentClient.InvokeAsync<AgentRuntimeLogResult>(
            instance, AgentRuntimeLogProtocol.Method, request ?? new(), 10, TestContext.Current.CancellationToken);

    private static Task<AgentRuntimeLogResult> StartAsync(AgentInstance instance)
        => QueryAsync(instance, new(Action: "start"));

    private static Task<AgentRuntimeLogResult> StopAsync(AgentInstance instance)
        => QueryAsync(instance, new(Action: "stop"));

    private static async Task<AgentRuntimeLogResult> WaitRecordsAsync(
        AgentInstance instance, long after, Func<IReadOnlyList<AgentRuntimeLogRecord>, bool> predicate, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        AgentRuntimeLogResult? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await QueryAsync(instance, new(After: after, Limit: 100));
            if (predicate(last.Records)) return last;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        var seen = last is null ? "（无）" : string.Join("；", last.Records.Select(r => $"{r.Level}/{r.Category}/n={r.Count}"));
        Assert.Fail($"等待运行时日志记录超时（{because}）。after={after} 最近：{seen}");
        throw new InvalidOperationException();
    }

    private static async Task InvokeAsync(AgentInstance instance, int nodeId)
        => await AgentClient.InvokeAsync<AgentActionResult>(instance, AgentProtocol.MethodAction,
            new AgentActionRequest(nodeId, "invoke", null, 0, null, null, false), 10,
            TestContext.Current.CancellationToken);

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
