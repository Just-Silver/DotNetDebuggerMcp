using System.Diagnostics;
using System.Text.RegularExpressions;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 00.6 坐标命中（ui_hit_test）验收：以 ui_find 的 node 引用为锚点做只读框架命中。
/// 验证参数校验（非有限坐标 / 跨实例 / space）、真实 WPF 8/10 与 Avalonia 11.3/12/12.2 命中、
/// Popup 独立根，以及只读（不派发事件、不改状态）和失效/关闭后拒绝。
/// 禁用语义按框架分开：WPF 命中禁用子控件返回启用祖先，Avalonia 最上层禁用返回无命中且不穿透，两端禁用锚点拒绝。
/// 真实夹具走 Startup Hook 注入（StartupScope），经 MCP 服务器调用工具，覆盖宿主参数层。
/// </summary>
[Collection("UiTools")]
public sealed class FrameworkPointTests
{
    private static readonly string[] FixtureMatrix =
    [
        "wpf8|StartupHookWpf|WpfBindingSample|false",
        "wpf10|StartupHookWpf|WpfBindingSample|true",
        "ava1130|StartupHookAvalonia|AvaloniaSample|false",
        "ava1200|StartupHookAvalonia|AvaloniaSample|true",
        "ava1221|StartupHookAvalonia|AvaloniaSample|false",
    ];

    [Fact]
    public void 工具面_暴露_ui_hit_test_且参数与默认值符合契约()
    {
        var tool = ToolSurface.Tools().SingleOrDefault(t => t.Name == "ui_hit_test");
        Assert.NotNull(tool);
        Assert.Equal(
            new[] { "node", "x", "y", "space", "timeoutSeconds", "instance" },
            tool!.Parameters.Select(p => p.Name).ToArray());
        Assert.All(tool.Parameters, p => Assert.True(p.HasDefault, $"{p.Name} 缺少默认值，缺参会在绑定阶段抛英文错误。"));
    }

    [Theory]
    [InlineData(double.NaN, 0d)]
    [InlineData(0d, double.NaN)]
    [InlineData(double.PositiveInfinity, 0d)]
    [InlineData(0d, double.NegativeInfinity)]
    public async Task 非有限坐标被拒绝且不发送请求(double x, double y)
    {
        var ct = TestContext.Current.CancellationToken;
        var text = await UiTools.UiHitTest(node: NewNodeReference(), x: x, y: y,
            cancellationToken: ct);
        Assert.Contains("x/y 必须为有限数", text);
        Assert.Contains("结果: Rejected", text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1234")]
    [InlineData("4321:1")]
    [InlineData("not-a-reference")]
    public async Task 缺少完整_node_引用被拒绝(string node)
    {
        var ct = TestContext.Current.CancellationToken;
        var text = await UiTools.UiHitTest(node: node,
            cancellationToken: ct);
        Assert.Contains("node 必须是 ui_find 返回的完整引用（instanceId:nodeId）", text);
        Assert.Contains("结果: Rejected", text);
    }

    [Fact]
    public async Task node_引用中的编号非法被拒绝()
    {
        var ct = TestContext.Current.CancellationToken;
        var guid = Guid.NewGuid().ToString("N");
        foreach (var node in new[] { $"{guid}:0", $"{guid}:abc", Guid.NewGuid() + ":1" })
        {
            var text = await UiTools.UiHitTest(node: node,
                cancellationToken: ct);
            Assert.Contains("node 必须是 ui_find 返回的完整引用（instanceId:nodeId）", text);
            Assert.Contains("结果: Rejected", text);
        }
    }

    [Theory]
    [InlineData("device")]
    [InlineData("dp")]
    [InlineData("pixel")]
    public async Task 非法_space_被拒绝(string space)
    {
        var ct = TestContext.Current.CancellationToken;
        var text = await UiTools.UiHitTest(node: NewNodeReference(), space: space,
            cancellationToken: ct);
        Assert.Contains("space 只支持 dip 或 pixels", text);
        Assert.Contains("结果: Rejected", text);
    }

    [Fact]
    public async Task instance_与node前缀不一致被拒绝()
    {
        var nodeInstance = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid().ToString("N");
        var text = await UiTools.UiHitTest(node: $"{nodeInstance}:7", instance: other,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("node 所属实例与 instance 不一致，未发送请求", text);
        Assert.Contains("结果: Rejected", text);

        // instance 只给 PID（而非完整 InstanceId）同样必须拒绝。
        var byPid = await UiTools.UiHitTest(node: $"{nodeInstance}:7", instance: "4321",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("node 所属实例与 instance 不一致", byPid);
    }

    [Theory]
    [MemberData(nameof(FixtureData))]
    public async Task 真实夹具_colorProbe_命中且只读(string fixture, string project, string app, bool viaDotnet)
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = Launch(fixture, project, app, viaDotnet);
        try
        {
            var instance = await WaitInstanceAsync(process.Id, ct);
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();
            var find = await WaitFindAsync(mcp, process.Id, "colorProbe", allRoots: false, ct);
            var line = LineFor(find, "colorProbe");
            Assert.Contains($"node={instance.InstanceId}:", line);

            var nodeRef = NodeReference(line);
            var dip = await Call(mcp, "ui_hit_test", new() { ["node"] = nodeRef, ["x"] = 6.0, ["y"] = 6.0 });
            AssertHitCompleted(instance.InstanceId, dip);
            Assert.Contains("AutoId=colorProbe", dip);

            var pixels = await Call(mcp, "ui_hit_test",
                new() { ["node"] = nodeRef, ["x"] = 6.0, ["y"] = 6.0, ["space"] = "pixels" });
            AssertHitCompleted(instance.InstanceId, pixels);
            Assert.Contains("AutoId=colorProbe", pixels);
        }
        finally { Kill(process); }
    }

    [Theory]
    [InlineData("wpf8", "StartupHookWpf", "WpfBindingSample", false)]
    [InlineData("ava1221", "StartupHookAvalonia", "AvaloniaSample", false)]
    public async Task Popup_节点命中返回独立根(string fixture, string project, string app, bool viaDotnet)
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = Launch(fixture, project, app, viaDotnet);
        try
        {
            var instance = await WaitInstanceAsync(process.Id, ct);
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();

            var mainFind = await WaitFindAsync(mcp, process.Id, "colorProbe", allRoots: false, ct);
            var mainRoot = IntOf(LineFor(mainFind, "colorProbe"), "root");

            var open = await Call(mcp, "ui_action",
                new() { ["process"] = process.Id.ToString(), ["verb"] = "invoke", ["name"] = "openPopupButton" });
            Assert.Contains("结果: Dispatched", open);

            var popupFind = await WaitFindAsync(mcp, process.Id, "popupActionButton", allRoots: true, ct);
            var popupLine = LineFor(popupFind, "popupActionButton");
            var popupRoot = IntOf(popupLine, "root");
            Assert.NotEqual(mainRoot, popupRoot);

            var hit = await Call(mcp, "ui_hit_test", new() { ["node"] = NodeReference(popupLine), ["x"] = 6.0, ["y"] = 6.0 });
            AssertHitCompleted(instance.InstanceId, hit);
            Assert.Contains($"根: {instance.InstanceId}:{popupRoot} ", hit);
        }
        finally { Kill(process); }
    }

    [Fact]
    public async Task 跨实例引用被拒绝而本实例可用()
    {
        var ct = TestContext.Current.CancellationToken;
        using var first = Launch("wpf8", "StartupHookWpf", "WpfBindingSample", viaDotnet: false);
        using var second = Launch("wpf8", "StartupHookWpf", "WpfBindingSample", viaDotnet: false);
        try
        {
            var firstInstance = await WaitInstanceAsync(first.Id, ct);
            var secondInstance = await WaitInstanceAsync(second.Id, ct);
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();

            var find = await WaitFindAsync(mcp, first.Id, "colorProbe", allRoots: false, ct);
            var nodeRef = NodeReference(LineFor(find, "colorProbe"));

            var mismatch = await Call(mcp, "ui_hit_test", new() { ["node"] = nodeRef, ["instance"] = secondInstance.InstanceId });
            Assert.Contains("node 所属实例与 instance 不一致，未发送请求", mismatch);
            Assert.Contains("结果: Rejected", mismatch);

            var byPid = await Call(mcp, "ui_hit_test", new() { ["node"] = nodeRef, ["instance"] = second.Id.ToString() });
            Assert.Contains("node 所属实例与 instance 不一致", byPid);

            var same = await Call(mcp, "ui_hit_test", new() { ["node"] = nodeRef, ["instance"] = firstInstance.InstanceId, ["x"] = 6.0, ["y"] = 6.0 });
            AssertHitCompleted(firstInstance.InstanceId, same);
        }
        finally
        {
            Kill(first);
            Kill(second);
        }
    }

    [Fact]
    public async Task 实例关闭后旧引用被拒绝()
    {
        var ct = TestContext.Current.CancellationToken;
        var process = Launch("wpf8", "StartupHookWpf", "WpfBindingSample", viaDotnet: false);
        var closed = false;
        try
        {
            await WaitInstanceAsync(process.Id, ct);
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();
            var find = await WaitFindAsync(mcp, process.Id, "colorProbe", allRoots: false, ct);
            var nodeRef = NodeReference(LineFor(find, "colorProbe"));

            Kill(process); // 关闭实例：旧 node 引用必须被拒绝，不能落回其他实例。
            closed = true;

            var text = await Call(mcp, "ui_hit_test", new() { ["node"] = nodeRef, ["x"] = 6.0, ["y"] = 6.0 });
            Assert.DoesNotContain("结果: Completed", text);
            Assert.Contains("NotExecuted", text);
        }
        finally { if (!closed) Kill(process); }
    }

    [Theory]
    [InlineData("wpf8", "StartupHookWpf", "WpfBindingSample", false)]
    [InlineData("ava1221", "StartupHookAvalonia", "AvaloniaSample", false)]
    public async Task 已失效节点引用被拒绝(string fixture, string project, string app, bool viaDotnet)
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = Launch(fixture, project, app, viaDotnet);
        try
        {
            var instance = await WaitInstanceAsync(process.Id, ct);
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();
            await WaitFindAsync(mcp, process.Id, "colorProbe", allRoots: false, ct);

            // 指向当前实例内不存在的 node id（模拟控件已从树中移除/所属根已关闭）。
            var text = await Call(mcp, "ui_hit_test",
                new() { ["node"] = $"{instance.InstanceId}:2147483000", ["x"] = 6.0, ["y"] = 6.0 });
            Assert.DoesNotContain("结果: Completed", text);
            Assert.Contains("已失效", text);
        }
        finally { Kill(process); }
    }

    [Fact]
    public async Task WPF_禁用子控件命中返回启用祖先()
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = Launch("wpf8", "StartupHookWpf", "WpfBindingSample", viaDotnet: false);
        try
        {
            var instance = await WaitInstanceAsync(process.Id, ct);
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();

            // 锚点取被禁用子控件完全盖住的启用下层：坐标落在禁用子控件上，命中必须上溯到启用祖先。
            var find = await WaitFindAsync(mcp, process.Id, "disabledUnderlay", allRoots: false, ct);
            var hit = await Call(mcp, "ui_hit_test", new()
            {
                ["node"] = NodeReference(LineFor(find, "disabledUnderlay")),
                ["x"] = 20.0,
                ["y"] = 20.0,
            });
            AssertHitCompleted(instance.InstanceId, hit);
            Assert.Contains("AutoId=disabledHost", hit);
            Assert.DoesNotContain("AutoId=disabledProbe", hit);
            Assert.DoesNotContain("AutoId=disabledUnderlay", hit);
        }
        finally { Kill(process); }
    }

    [Fact]
    public async Task Avalonia_禁用顶层命中返回无命中且不穿透()
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = Launch("ava1221", "StartupHookAvalonia", "AvaloniaSample", viaDotnet: false);
        try
        {
            var instance = await WaitInstanceAsync(process.Id, ct);
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();

            // 同一布局：最上层禁用元素必须挡住命中，既不提升为命中节点也不穿透到被盖住的锚点。
            var find = await WaitFindAsync(mcp, process.Id, "disabledUnderlay", allRoots: false, ct);
            var hit = await Call(mcp, "ui_hit_test", new()
            {
                ["node"] = NodeReference(LineFor(find, "disabledUnderlay")),
                ["x"] = 20.0,
                ["y"] = 20.0,
            });
            AssertHitCompleted(instance.InstanceId, hit);
            Assert.Contains("命中: 无", hit);
            Assert.DoesNotContain("AutoId=disabledProbe", hit);
            Assert.DoesNotContain("AutoId=disabledUnderlay", hit);
        }
        finally { Kill(process); }
    }

    [Theory]
    [InlineData("wpf8", "StartupHookWpf", "WpfBindingSample", false, "锚点已禁用（IsEnabled=false），请改用启用状态的锚点。")]
    [InlineData("ava1221", "StartupHookAvalonia", "AvaloniaSample", false, "锚点已禁用（IsEffectivelyEnabled=false），请改用启用状态的锚点。")]
    public async Task 禁用控件作为锚点被拒绝(string fixture, string project, string app, bool viaDotnet, string disabledMessage)
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = Launch(fixture, project, app, viaDotnet);
        try
        {
            await WaitInstanceAsync(process.Id, ct);
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();
            var find = await WaitFindAsync(mcp, process.Id, "disabledProbe", allRoots: false, ct);

            var text = await Call(mcp, "ui_hit_test", new()
            {
                ["node"] = NodeReference(LineFor(find, "disabledProbe")),
                ["x"] = 6.0,
                ["y"] = 6.0,
            });
            Assert.Contains(disabledMessage, text);
            Assert.Contains("结果: Rejected", text);
            Assert.DoesNotContain("结果: Completed", text);
        }
        finally { Kill(process); }
    }

    public static IEnumerable<object[]> FixtureData()
        => FixtureMatrix.Select(row =>
        {
            var parts = row.Split('|');
            return new object[] { parts[0], parts[1], parts[2], bool.Parse(parts[3]) };
        });

    // ===== 断言 / 解析 =====

    private static void AssertHitCompleted(string instanceId, string text)
    {
        Assert.Contains("机制: 框架原生 HitTest（只读，未派发事件）", text);
        Assert.Contains("根: ", text);
        Assert.Contains($"根: {instanceId}:", text);
        Assert.Contains("根坐标DIP:", text);
        Assert.Contains("命中: ", text);
        Assert.Contains("结果: Completed", text);
    }

    private static string NewNodeReference() => $"{Guid.NewGuid():N}:1";

    private static string LineFor(string findText, string autoId)
        => findText.Split('\n').Select(l => l.TrimEnd('\r'))
            .FirstOrDefault(l => l.StartsWith("[", StringComparison.Ordinal) && l.Contains($"AutoId={autoId}", StringComparison.Ordinal))
           ?? throw new Xunit.Sdk.XunitException($"ui_find 结果未找到 AutoId={autoId}：{findText}");

    private static string NodeReference(string line)
    {
        var match = Regex.Match(line, @"node=([0-9a-fA-F]{32}:\d+)");
        Assert.True(match.Success, $"ui_find 行缺少 node 引用：{line}");
        return match.Groups[1].Value;
    }

    private static int IntOf(string line, string key)
    {
        var match = Regex.Match(line, $@"\b{key}=(\d+)");
        Assert.True(match.Success, $"ui_find 行缺少 {key}=：{line}");
        return int.Parse(match.Groups[1].Value);
    }

    // ===== 夹具启动 / MCP 调用 =====

    private static string Fixtures()
    {
        var configured = Environment.GetEnvironmentVariable("SHARPSIGHT_TEST_STARTUP_FIXTURES");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)) return configured;
        // 本地红证据默认指向 Phase 00.6 预构建夹具；CI 无该目录时跳过。
        var fallback = Path.Combine(TestDataPaths.RepositoryRoot, ".review", "work", "phase-00-6-virtual-input", "final-fixtures");
        if (Directory.Exists(fallback)) return fallback;
        Assert.Skip("未提供 Startup Hook 夹具目录 SHARPSIGHT_TEST_STARTUP_FIXTURES，且无本地 Phase 00.6 夹具。");
        return "";
    }

    private static Process Launch(string fixture, string project, string app, bool viaDotnet)
    {
        var directory = Path.Combine(Fixtures(), fixture, "bin", project, "release");
        var exe = Path.Combine(directory, app + ".exe");
        Assert.True(File.Exists(exe), $"夹具不存在：{exe}");
        var hook = Path.Combine(AppContext.BaseDirectory, "agents", "SharpSight.Agent.StartupHook.dll");
        Assert.True(File.Exists(hook), "宿主构建未包含 Startup Hook。");

        var psi = new ProcessStartInfo(viaDotnet ? "dotnet" : exe)
        {
            UseShellExecute = false,
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (viaDotnet) psi.ArgumentList.Add(Path.Combine(directory, app + ".dll"));
        using var scope = new StartupScope();
        scope.Configure(psi, hook);
        var process = Process.Start(psi)!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        scope.Bind(process);
        return process;
    }

    private static async Task<AgentInstance> WaitInstanceAsync(int pid, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var instance = AgentDiscovery.Enumerate().SingleOrDefault(i => i.Pid == pid);
            if (instance is not null) return instance;
            await Task.Delay(100, ct);
        }
        Assert.Fail($"pid={pid} 在 20s 内未暴露运行时 Agent 发现记录。");
        throw new InvalidOperationException();
    }

    private static async Task<string> WaitFindAsync(McpClient mcp, int pid, string autoId, bool allRoots, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = await Call(mcp, "ui_find", new()
            {
                ["process"] = pid.ToString(),
                ["automationId"] = autoId,
                ["allRoots"] = allRoots,
                ["limit"] = 50,
            });
            if (last.Contains($"AutoId={autoId}", StringComparison.Ordinal)) return last;
            await Task.Delay(200, ct);
        }
        Assert.Fail($"ui_find 在 30s 内未找到 AutoId={autoId}（allRoots={allRoots}）。最近：{last}");
        return last;
    }

    private static async Task<string> Call(McpClient mcp, string tool, Dictionary<string, object?> args)
    {
        var result = await mcp.CallToolAsync(tool, args, cancellationToken: TestContext.Current.CancellationToken);
        var detail = string.Join("\n", result.Content.Select(c => c is TextContentBlock t ? t.Text : c.GetType().Name));
        Assert.True(result.IsError != true, $"工具 {tool} 返回错误：{detail}");
        return detail;
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }
}
