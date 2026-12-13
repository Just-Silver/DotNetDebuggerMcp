using System.Diagnostics;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase02 MCP stdio 真实正例：以 stdio 传输启动真实 server（与 agent 客户端同一路径），
/// 对 generate-testdata 的 WpfBindingSample 走通六工具链——ui_datacontext → ui_object_inspect
/// （元数据 + 磁盘关联核验）→ ui_object_read（显式 path）→ ui_object_watch（节点域 datacontext）
/// → ui_command_inspect（显式 null 参数形式 + 一次性票据）→ ui_command_execute（执行 + 重放拒执）
/// → ui_get 业务核验。只依赖 tests/TestData 默认产物（无 SHARPSIGHT_* 环境变量，任何分片都不跳过）。
/// </summary>
[Collection("UiTools")]
public sealed class UiRuntimeStdioPositiveTests
{
    [Fact]
    public async Task ActionUsesTheExplicitNodeAfterAnotherFindAndRejectsConflictingLocators()
    {
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(RuntimeAgentTests.WpfSampleExe);
        try
        {
            var find = await WaitAgentFindAsync(mcp, app.Id, "commandButton");
            var node = NodeOf(find, "commandButton");
            await Call(mcp, "ui_find", new() { ["instance"] = node.Split(':')[0], ["automationId"] = "commandRead" });
            var rejected = await Call(mcp, "ui_action", new()
            {
                ["process"] = app.Id.ToString(), ["node"] = node, ["name"] = "commandButton", ["verb"] = "command",
            });
            Assert.Contains("结果: Rejected", rejected);
            var returned = await Call(mcp, "ui_action", new() { ["node"] = node, ["verb"] = "command" });
            Assert.Contains("阶段: ExecuteReturned", returned);
            var waited = await Call(mcp, "ui_wait", new()
            {
                ["instance"] = node.Split(':')[0], ["automationId"] = "commandRead",
                ["condition"] = "equals", ["property"] = "Text", ["value"] = "命令:1", ["timeoutSeconds"] = 5,
            });
            Assert.Contains("结果: Completed", waited);
        }
        finally { Kill(app); }
    }

    [Fact]
    public async Task Stdio会话从DataContext证据走到一次性票据命令执行()
    {
        var exe = RuntimeAgentTests.WpfSampleExe;
        Assert.True(File.Exists(exe), $"缺少 {exe}，请先运行 generate-testdata.ps1。");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();

        using var app = Launch(exe);
        try
        {
            var find = await WaitAgentFindAsync(mcp, app.Id, "nameBox");
            var instance = Regex.Match(find, @"instance=([0-9a-f]{32})").Groups[1].Value;
            Assert.Matches("^[0-9a-f]{32}$", instance);
            var nameBoxNode = NodeOf(find, "nameBox");
            var commandNode = NodeOf(find, "commandButton");

            // ① DataContext 证据：只读快照，带可下钻对象引用。
            var dataContext = await Call(mcp, "ui_datacontext", new() { ["node"] = nameBoxNode });
            Assert.Contains("上下文:", dataContext, StringComparison.Ordinal);
            Assert.Contains("引用=", dataContext, StringComparison.Ordinal);
            Assert.Contains("结果: Completed", dataContext, StringComparison.Ordinal);
            var contextRef = Regex.Match(dataContext, @"上下文: [^\n]*引用=(\S+)").Groups[1].Value;
            Assert.Matches(@"^[0-9a-f]{32}:object:\d+$", contextRef);

            // ② 对象检查：反射声明形状 + 按 MVID+token 的磁盘关联核验（非求值）。
            var inspect = await Call(mcp, "ui_object_inspect", new()
            {
                ["reference"] = contextRef, ["instance"] = instance,
            });
            Assert.Contains("状态: Inspected", inspect, StringComparison.Ordinal);
            Assert.Contains("磁盘关联核验", inspect, StringComparison.Ordinal);
            Assert.Contains("结果: Completed", inspect, StringComparison.Ordinal);

            // ③ 主动读取：显式 path 才读成员（业务 getter 有副作用的显式选择）。
            var read = await Call(mcp, "ui_object_read", new()
            {
                ["reference"] = contextRef, ["path"] = "Name", ["instance"] = instance,
            });
            Assert.Contains("读取结果", read, StringComparison.Ordinal);
            Assert.Contains("值:", read, StringComparison.Ordinal);
            Assert.Contains("结果: Completed", read, StringComparison.Ordinal);

            // ④ 节点域观察必须 kind=datacontext；采集结束与退订状态分开判读。
            var watch = await Call(mcp, "ui_object_watch", new()
            {
                ["node"] = nameBoxNode, ["kind"] = "datacontext",
                ["durationMilliseconds"] = 300, ["timeoutSeconds"] = 5,
            });
            Assert.Contains("退订状态", watch, StringComparison.Ordinal);
            Assert.Contains("结果: Completed", watch, StringComparison.Ordinal);

            // ⑤ 命令检查：显式 null 参数形式（参数证据缺失时 auto 不可准备），签发一次性票据。
            var commandInspect = await Call(mcp, "ui_command_inspect", new()
            {
                ["node"] = commandNode, ["parameterMode"] = "null", ["prepareExecution"] = true,
            });
            Assert.Contains("参数证据: ExplicitNull", commandInspect, StringComparison.Ordinal);
            var ticket = Regex.Match(commandInspect, @"票据: ([0-9a-f]{32}:command:[0-9a-f]{32})");
            Assert.True(ticket.Success, "未取得一次性票据：" + commandInspect);

            // ⑥ 消费票据执行：Dispatched 不是业务完成，用 ui_get 核验真实读数。
            var execute = await Call(mcp, "ui_command_execute", new()
            {
                ["ticket"] = ticket.Groups[1].Value, ["instance"] = instance,
            });
            Assert.Contains("阶段: ExecuteReturned", execute, StringComparison.Ordinal);
            Assert.Contains("结果: Dispatched", execute, StringComparison.Ordinal);
            Assert.Contains("业务完成", execute, StringComparison.Ordinal);
            await WaitValueAsync(mcp, app.Id, IndexOf(find, "commandRead"), "命令:1");

            // ⑦ 票据消费即失效：重放只说明本次未执行，不判断上一次结果。
            var replay = await Call(mcp, "ui_command_execute", new()
            {
                ["ticket"] = ticket.Groups[1].Value, ["instance"] = instance,
            });
            Assert.Contains("TicketUnavailable", replay, StringComparison.Ordinal);
            Assert.Contains("本次未执行", replay, StringComparison.Ordinal);
        }
        finally { Kill(app); }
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

    private static async Task<string> Call(McpClient mcp, string tool, Dictionary<string, object?> args)
    {
        var result = await mcp.CallToolAsync(tool, args, cancellationToken: TestContext.Current.CancellationToken);
        var detail = string.Join("\n", result.Content.Select(c => c is TextContentBlock t ? t.Text : c.GetType().Name));
        Assert.True(result.IsError != true, $"工具 {tool} 返回错误：{detail}");
        return detail;
    }

    private static async Task<string> WaitAgentFindAsync(McpClient mcp, int pid, string mustContainAutoId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            var instances = await Call(mcp, "ui_instances", new() { ["process"] = pid.ToString() });
            if (!instances.Contains($"pid={pid}", StringComparison.Ordinal))
            {
                await Task.Delay(300, TestContext.Current.CancellationToken);
                continue;
            }
            last = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["limit"] = 300 });
            if (LineOf(last, mustContainAutoId) is not null) return last;
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"运行时 Agent（pid={pid}）在 60s 内未就绪或未找到 AutoId={mustContainAutoId}。最近 ui_find：{last}");
        return "";
    }

    private static async Task WaitValueAsync(McpClient mcp, int pid, int index, string expected, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = index, ["what"] = "value" });
            if (last.Contains(expected, StringComparison.Ordinal)) return;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"ui_get index={index} 在 {seconds}s 内未变为「{expected}」。最近：{last}");
    }

    private static string? LineOf(string findText, string autoId)
        => findText.Split('\n').Select(line => line.TrimEnd('\r'))
            .FirstOrDefault(line => line.StartsWith("[", StringComparison.Ordinal)
                && Regex.IsMatch(line, $@"\bAutoId={Regex.Escape(autoId)}\s"));

    private static string NodeOf(string findText, string autoId)
    {
        var line = LineOf(findText, autoId)
            ?? throw new Xunit.Sdk.XunitException($"ui_find 结果未找到 AutoId={autoId}");
        return Regex.Match(line, @"node=[0-9a-f]{32}:\d+").Value["node=".Length..];
    }

    private static int IndexOf(string findText, string autoId)
    {
        var line = LineOf(findText, autoId)
            ?? throw new Xunit.Sdk.XunitException($"ui_find 结果未找到 AutoId={autoId}");
        return int.Parse(Regex.Match(line, @"^\[(\d+)\]").Groups[1].Value);
    }
}
