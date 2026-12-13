using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using ModelContextProtocol.Client;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// R2-F08：真实 CLR 暂停期间的 Dispatcher 队列语义。
///
/// 关键约束：CLR 暂停会冻结目标进程的所有托管线程，包括 Agent 命名管道服务端。
/// 因此不能在暂停后再握手/提交请求；必须在 CLR 运行、UI 已被业务闸门阻塞时先把请求压入 Dispatcher，
/// 再用一个独立的后台命名方法断点暂停整个进程，等待截止时间后 continue，最后核对业务状态。
///
/// 夹具：tests/Fixtures/ClrQueueWpf、ClrQueueAvalonia（同源业务窗口 + 显式 Agent + 业务 UI 闸门 +
/// 后台 BackgroundProbe.Tick 命名方法）。生成：
/// powershell -ExecutionPolicy Bypass -File tests/Fixtures/build-clr-queue-fixtures.ps1
/// </summary>
[Collection("UiTools")]
public sealed class R2F08ClrQueueTests
{
    [Fact]
    public Task Wpf_QueuedDispatcherRequest_ExpiresWithoutExecution()
        => RunQueuedAsync("wpf");

    [Fact]
    public Task Avalonia_QueuedDispatcherRequest_ExpiresWithoutExecution()
        => RunQueuedAsync("avalonia");

    [Fact]
    public Task Wpf_StartedOperation_ClientDisconnect_CompletesOnce()
        => RunStartedAsync("wpf");

    [Fact]
    public Task Avalonia_StartedOperation_ClientDisconnect_CompletesOnce()
        => RunStartedAsync("avalonia");

    /// <summary>
    /// 业务 UI 闸门（不是 Agent 特权）先阻塞 UI；随后提交 B，确认 B 已 Started 但尚未执行；
    /// 再用后台 BackgroundProbe.Tick 断点暂停整个进程。暂停后不再握手、不再提交。
    /// 等过 B 的截止时间后 continue，B 必须 NotExecuted，计数仍为 0。
    /// </summary>
    private static async Task RunQueuedAsync(string framework)
    {
        var ct = TestContext.Current.CancellationToken;
        var target = Resolve(framework);
        var discovery = NewTempDirectory();
        var gateFile = Path.Combine(discovery, "gate.txt");
        using var process = Launch(target.Exe, discovery, gateFile);
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        try
        {
            var instance = await WaitInstanceAsync(process.Id, discovery, ct);
            await WaitNodeAsync(instance, "nameBox", ct);
            var gate = await WaitNodeAsync(instance, "gateButton", ct);
            var counter = await FindNodeAsync(instance, "counterButton", ct);
            var counterRead = await FindNodeAsync(instance, "counterRead", ct);

            await AttachAndContinueAsync(mcp, process.Id);
            await WaitRunningAsync(mcp, ct);
            await Task.Delay(300, ct);

            // 1) 业务闸门：raise-click 后 handler 只投递阻塞委托并返回，UI 线程随后被 Thread.Sleep 占住。
            using (var gateConnection = await RawAgent.ConnectAsync(instance, ct))
            {
                var gateId = Unique("gate");
                await gateConnection.SendActionAsync(gate, "raise-click", DateTime.UtcNow.AddSeconds(20), gateId, ct);
                await gateConnection.ReadFinalAsync(gateId, 10, ct);
            }
            await WaitFileAsync(gateFile, ct);
            Progress($"gate-active {framework}");

            // 2) 在 UI 仍被闸门阻塞、CLR 仍在运行时提交 B；只读 Started，不等待最终响应。
            using var queued = await RawAgent.ConnectAsync(instance, ct);
            var queuedId = Unique("queued");
            var deadline = DateTime.UtcNow.AddSeconds(2);
            await queued.SendActionAsync(counter, "raise-click", deadline, queuedId, ct);
            await queued.ReadStartedAsync(queuedId, ct);
            Progress($"queued-started {framework}");

            // 3) B 已在 Dispatcher 队列后，才设置独立后台方法断点；命中后整个进程冻结。
            await SetBackgroundBreakpointAsync(mcp, target.Exe, target.Module, ct);
            var stopText = await WaitStoppedAsync(mcp, ct);
            Assert.Contains("BreakpointHit", stopText, StringComparison.Ordinal);
            Progress($"background-stopped {framework}");

            // 4) 仍暂停时等过 B 的截止时间，然后恢复。
            await Task.Delay(TimeSpan.FromSeconds(2.5), ct);
            await ClearAndContinueAsync(mcp);
            Progress($"continued {framework}");

            var final = await queued.ReadFinalAsync(queuedId, 15, ct);
            Assert.False(final.Ok, $"排队期间逾期的请求不得执行：status={final.Status}");
            Assert.Equal(AgentOutcome.NotExecuted, final.Status);
            Assert.Contains("未执行", final.Error ?? "", StringComparison.Ordinal);

            Assert.Equal("计数:0", await GetTextAsync(instance, counterRead, ct));
            var normal = await ActionAsync(instance, counter, "raise-click", ct);
            Assert.True(normal.Outcome is AgentOutcome.Dispatched or AgentOutcome.Completed,
                $"恢复后的 raise-click 结果异常：{normal.Outcome} {normal.Message}");
            await WaitTextAsync(instance, counterRead, "计数:1", ct);
            Progress($"passed {framework}");
        }
        finally
        {
            await CleanupAsync(mcp, process, discovery);
        }
    }

    /// <summary>
    /// 已开始执行（raise-click 同步进入 OnClick）后客户端断开/超时：取消只能停止等待，
    /// 不能中止已进入 UI 线程的业务；业务副作用必须恰好一次。
    /// </summary>
    private static async Task RunStartedAsync(string framework)
    {
        var ct = TestContext.Current.CancellationToken;
        var target = Resolve(framework);
        var discovery = NewTempDirectory();
        using var process = Launch(target.Exe, discovery, gateFile: null);
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        try
        {
            var instance = await WaitInstanceAsync(process.Id, discovery, ct);
            var nameBox = await WaitNodeAsync(instance, "nameBox", ct);
            var vmName = await FindNodeAsync(instance, "vmName", ct);
            var startedNode = await FindNodeAsync(instance, target.StartedNode, ct);
            var startedRead = await FindNodeAsync(instance, target.StartedRead, ct);

            if (framework == "avalonia")
            {
                await InputAsync(instance, nameBox, "qa-started", ct);
                await WaitTextAsync(instance, vmName, "ViewModel: qa-started", ct);
            }

            await AttachAndContinueAsync(mcp, process.Id);
            await WaitRunningAsync(mcp, ct);
            await Task.Delay(300, ct);
            await SetBreakpointAsync(mcp, target.Exe, target.Module, target.StartedMethod, ct);

            var connection = await RawAgent.ConnectAsync(instance, ct);
            var requestId = Unique("started");
            try
            {
                // 客户端超时/断开的等价动作：1s 后从后台关闭连接；不能同步等待（目标暂停时可能阻塞）。
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(1000).ConfigureAwait(false);
                        connection.Dispose();
                    }
                    catch { }
                }, CancellationToken.None);

                await connection.SendActionAsync(startedNode, "raise-click", DateTime.UtcNow.AddSeconds(20), requestId, ct);
                await connection.ReadStartedAsync(requestId, ct);
                var stopText = await WaitStoppedAsync(mcp, ct);
                Assert.Contains("BreakpointHit", stopText, StringComparison.Ordinal);
                Progress($"started-stopped {framework}");

                await Task.Delay(1500, ct);
                await ClearAndContinueAsync(mcp);
                await WaitTextAsync(instance, startedRead, target.StartedExpected, ct);

                if (framework == "wpf")
                {
                    // WPF 的 OnCounter 有稳定命名方法，可强断言恰好一次。
                    Assert.Equal("计数:1", await GetTextAsync(instance, startedRead, ct));
                    await ActionAsync(instance, startedNode, "raise-click", ct);
                    await WaitTextAsync(instance, startedRead, "计数:2", ct);
                }
                Progress($"passed {framework}");
            }
            finally
            {
                _ = Task.Run(() => { try { connection.Dispose(); } catch { } });
            }
        }
        finally
        {
            await CleanupAsync(mcp, process, discovery);
        }
    }

    private sealed record Target(
        string Exe,
        string Module,
        string StartedMethod,
        string StartedNode,
        string StartedRead,
        string StartedExpected);

    private static Target Resolve(string framework)
    {
        var data = Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!;
        if (framework == "wpf")
        {
            var exe = Path.Combine(data, "ClrQueueWpf", "ClrQueueWpf.exe");
            if (!File.Exists(exe))
                Assert.Skip("缺少 R2-F08 独立夹具：请先运行 tests/Fixtures/build-clr-queue-fixtures.ps1。");
            return new(exe, "ClrQueueWpf.dll", "OnCounter", "counterButton", "counterRead", "计数:1");
        }

        var avalonia = Path.Combine(data, "ClrQueueAvalonia", "ClrQueueAvalonia.exe");
        if (!File.Exists(avalonia))
            Assert.Skip("缺少 R2-F08 独立夹具：请先运行 tests/Fixtures/build-clr-queue-fixtures.ps1。");
        return new(avalonia, "ClrQueueAvalonia.dll", "OnSubmitClicked", "submitButton", "submitRead",
            "提交读到: qa-started");
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "r2f08-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Unique(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N");

    private static Process Launch(string exe, string discovery, string? gateFile)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment[AgentDiscovery.DirectoryEnvironmentVariable] = discovery;
        if (gateFile is not null) psi.Environment["QA_GATE_FILE"] = gateFile;
        var process = Process.Start(psi)!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task<AgentInstance> WaitInstanceAsync(int pid, string discovery, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var instance = AgentDiscovery.Enumerate(discovery).FirstOrDefault(i => i.Pid == pid);
            if (instance is not null) return instance;
            await Task.Delay(200, ct);
        }
        Assert.Fail($"运行时 Agent（pid={pid}）在 60s 内未就绪，discovery={discovery}。");
        throw new UnreachableException();
    }

    private static async Task WaitFileAsync(string path, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path)) return;
            await Task.Delay(100, ct);
        }
        Assert.Fail($"业务 UI 闸门未在 5s 内启动（{path} 未出现）。");
    }

    private static async Task<AgentNode> WaitNodeAsync(AgentInstance instance, string automationId, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            try { return await FindNodeAsync(instance, automationId, ct); }
            catch (Xunit.Sdk.XunitException ex) { last = ex.Message; }
            await Task.Delay(200, ct);
        }
        Assert.Fail($"节点 {automationId} 在 15s 内未出现：{last}");
        throw new UnreachableException();
    }

    private static async Task<AgentNode> FindNodeAsync(AgentInstance instance, string automationId, CancellationToken ct)
    {
        var result = await AgentClient.InvokeAsync<AgentFindResult>(instance, AgentProtocol.MethodFind,
            new AgentFindRequest(null, null, null, null, 300, 0, null, Tree: AgentTreeKind.Visual, AllRoots: true),
            8, ct);
        return result.Nodes.FirstOrDefault(n => string.Equals(n.AutomationId, automationId, StringComparison.Ordinal))
               ?? throw new Xunit.Sdk.XunitException($"未找到 AutoId={automationId}。节点：{string.Join(",", result.Nodes.Select(n => n.AutomationId))}");
    }

    private static Task<AgentInputResult> InputAsync(AgentInstance instance, AgentNode node, string value, CancellationToken ct)
        => AgentClient.InvokeAsync<AgentInputResult>(instance, AgentProtocol.MethodInput,
            new AgentInputRequest(node.Id, value, true), 8, ct);

    private static Task<AgentActionResult> ActionAsync(AgentInstance instance, AgentNode node, string verb, CancellationToken ct)
        => AgentClient.InvokeAsync<AgentActionResult>(instance, AgentProtocol.MethodAction,
            Action(node, verb), 8, ct);

    private static AgentActionRequest Action(AgentNode node, string verb)
        => new(node.Id, verb, null, 0, null, null);

    private static Task<AgentGetResult> GetAsync(AgentInstance instance, AgentNode node, CancellationToken ct)
        => AgentClient.InvokeAsync<AgentGetResult>(instance, AgentProtocol.MethodGet,
            new AgentGetRequest(node.Id, "value"), 8, ct);

    private static async Task<string> GetTextAsync(AgentInstance instance, AgentNode node, CancellationToken ct)
        => (await GetAsync(instance, node, ct)).Value;

    private static async Task WaitTextAsync(AgentInstance instance, AgentNode node, string expected, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = await GetTextAsync(instance, node, ct);
            if (string.Equals(last, expected, StringComparison.Ordinal)) return;
            await Task.Delay(150, ct);
        }
        Assert.Fail($"节点 {node.AutomationId} 在 20s 内未变为「{expected}」，最近值「{last}」。");
    }

    private static async Task AttachAndContinueAsync(McpClient mcp, int pid)
    {
        var attach = await DebugMcpToolsTests.CallAsync(mcp, "debug_attach", new Dictionary<string, object?>
        {
            ["processId"] = pid,
        });
        Assert.True(attach.IsError != true, attach.Text());
        var cont = await DebugMcpToolsTests.CallAsync(mcp, "debug_continue", new Dictionary<string, object?>());
        Assert.True(cont.IsError != true, cont.Text());
    }

    private static async Task WaitRunningAsync(McpClient mcp, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            var state = await DebugMcpToolsTests.CallAsync(mcp, "debug_wait", new Dictionary<string, object?>
            {
                ["waitSeconds"] = 0, ["outputLines"] = 0, ["contextLines"] = 0,
            });
            last = state.Text();
            if (last.Contains("运行中 (Running)", StringComparison.Ordinal)) return;
            if (last.Contains("已停止 (Stopped", StringComparison.Ordinal))
                await DebugMcpToolsTests.CallAsync(mcp, "debug_continue", new Dictionary<string, object?>());
            await Task.Delay(100, ct);
        }
        Assert.Fail($"进程在 10s 内未进入 Running：{last}");
    }

    private static async Task SetBreakpointAsync(McpClient mcp, string exe, string module, string method, CancellationToken ct)
    {
        var token = DebugMcpToolsTests.ReadMethodToken(Path.ChangeExtension(exe, ".dll"), method);
        Assert.True(token > 0, $"{Path.GetFileName(exe)} 未找到方法 {method}。");
        var set = await DebugMcpToolsTests.CallAsync(mcp, "debug_breakpoint", new Dictionary<string, object?>
        {
            ["moduleName"] = module,
            ["token"] = $"0x{token:x8}",
            ["ilOffset"] = 0,
        });
        Assert.True(set.IsError != true, set.Text());
        await DebugMcpToolsTests.WaitBoundAsync(mcp, DebugMcpToolsTests.ParseBreakpointId(set.Text()));
    }

    private static Task SetBackgroundBreakpointAsync(McpClient mcp, string exe, string module, CancellationToken ct)
        => SetBreakpointAsync(mcp, exe, module, "Tick", ct);

    private static async Task<string> WaitStoppedAsync(McpClient mcp, CancellationToken ct)
    {
        var wait = await DebugMcpToolsTests.CallAsync(mcp, "debug_wait", new Dictionary<string, object?>
        {
            ["waitSeconds"] = 20,
            ["outputLines"] = 0,
            ["contextLines"] = 0,
        });
        Assert.True(wait.IsError != true, wait.Text());
        Assert.Contains("已停下", wait.Text(), StringComparison.Ordinal);
        return wait.Text();
    }

    private static async Task ClearAndContinueAsync(McpClient mcp)
    {
        var clear = await DebugMcpToolsTests.CallAsync(mcp, "debug_breakpoint", new Dictionary<string, object?>
        {
            ["action"] = "clear",
        });
        Assert.True(clear.IsError != true, clear.Text());
        var resume = await DebugMcpToolsTests.CallAsync(mcp, "debug_continue", new Dictionary<string, object?>());
        Assert.True(resume.IsError != true, resume.Text());
    }

    private static async Task CleanupAsync(McpClient mcp, Process process, string discovery)
    {
        try
        {
            await DebugMcpToolsTests.CallAsync(mcp, "debug_session", new Dictionary<string, object?>
            {
                ["action"] = "disconnect",
            });
        }
        catch { }
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
        catch { }
        try { Directory.Delete(discovery, recursive: true); } catch { }
    }

    private static void Progress(string message)
    {
        try
        {
            var line = $"{DateTime.UtcNow:O} {message}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "r2f08-progress.log"), line);
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "r2f08-last-step.txt"), line);
        }
        catch { }
    }

    private sealed class RawAgent : IDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly BoundedLineReader _reader;

        private RawAgent(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _reader = new BoundedLineReader(pipe);
        }

        public static async Task<RawAgent> ConnectAsync(AgentInstance instance, CancellationToken ct)
        {
            var pipe = new NamedPipeClientStream(".", instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(3000, ct);
            var agent = new RawAgent(pipe);
            await agent.WriteLineAsync(AgentJson.Serialize(new AgentHello(instance.Token, AgentProtocol.Version)), ct);
            var helloLine = await agent._reader.ReadLineAsync(64 * 1024, ct)
                            ?? throw new Xunit.Sdk.XunitException("Agent 在握手阶段关闭了连接。");
            var hello = AgentJson.Deserialize<AgentHelloResult>(helloLine);
            Assert.True(hello.Ok, hello.Error);
            Assert.NotNull(hello.Instance);
            Assert.Equal(instance.InstanceId, hello.Instance!.InstanceId);
            Assert.Equal(instance.Pid, hello.Instance.Pid);
            Assert.Equal(instance.ProcessStartedUtc, hello.Instance.ProcessStartedUtc);
            return agent;
        }

        public Task SendActionAsync(AgentNode node, string verb, DateTime deadlineUtc, string id, CancellationToken ct)
        {
            var request = new AgentWireRequest(id, AgentProtocol.MethodAction,
                AgentJson.ToElement(Action(node, verb)), deadlineUtc.ToUniversalTime().Ticks);
            return WriteLineAsync(AgentJson.Serialize(request), ct);
        }

        public async Task<AgentWireResponse> ReadStartedAsync(string id, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var response = await ReadAsync(timeout.Token);
            Assert.Equal(id, response.Id);
            Assert.Equal(AgentOutcome.Started, response.Status);
            return response;
        }

        public async Task<AgentWireResponse> ReadFinalAsync(string id, int timeoutSeconds, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            while (true)
            {
                var response = await ReadAsync(timeout.Token);
                Assert.Equal(id, response.Id);
                if (response.Status != AgentOutcome.Started) return response;
            }
        }

        private async Task<AgentWireResponse> ReadAsync(CancellationToken ct)
        {
            var line = await _reader.ReadLineAsync(AgentProtocol.MaxResponseBytes, ct)
                       ?? throw new Xunit.Sdk.XunitException("Agent 在请求处理中断开连接。");
            return AgentJson.Deserialize<AgentWireResponse>(line);
        }

        private async Task WriteLineAsync(string json, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            await _pipe.WriteAsync(bytes, ct);
            await _pipe.FlushAsync(ct);
        }

        public void Dispose() => _pipe.Dispose();
    }
}
