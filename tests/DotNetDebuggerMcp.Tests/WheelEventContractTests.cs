using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// ui_wheel_event 真实桌面业务回归：node 是局部坐标锚点，工具必须经真实 InputHitTest 命中后再
/// 只派发一次 PointerWheelChanged，并把该 delta 原样交给命中元素；结果只能是 Dispatched，
/// 设备/前台/键盘焦点不得变化（业务处理器自身的副作用允许）。
/// WPF Agent 没有该能力时必须返回 Unsupported 且不回退为语义滚动。
/// 夹具是独立 WheelSample（WinExe、无控制台、ShowActivated=false），不与其他 Agent 共用 AvaloniaSample。
/// </summary>
[Collection("UiTools")]
public sealed class WheelEventContractTests
{
    [Theory]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task AvaloniaWheel_HitTestDrivesPointerWheelChanged_AndChangesBusinessState(string avaloniaVersion)
    {
        var exe = WheelSampleExe(avaloniaVersion);
        if (!File.Exists(exe))
            Assert.Skip($"WheelSample ({avaloniaVersion}) 未构建：请先运行 tests/Fixtures/build-wheel-fixtures.ps1。期望路径：{exe}");

        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(exe);
        try
        {
            var pid = app.Id;
            var find = await WaitAgentFindAsync(mcp, pid, "wheelZoomAnchor");

            var zoomAnchor = NodeOf(find, "wheelZoomAnchor");
            var zoomHit = NodeOf(find, "wheelZoomHit");
            var scroll = NodeOf(find, "wheelScroll");
            var scrollContent = NodeOf(find, "wheelScrollContent");
            var instance = InstanceOf(zoomAnchor);

            // 能力声明是「新 Agent 支持滚轮、旧 Agent/WPF 不支持」的唯一判据；宿主据此返回 Unsupported。
            var instances = await Call(mcp, "ui_instances", new() { ["process"] = pid.ToString(CultureInfo.InvariantCulture) });
            Assert.True(instances.Contains("wheel-event", StringComparison.Ordinal),
                $"Avalonia Agent 未声明 wheel-event 能力，宿主会把它当旧 Agent 拒绝。ui_instances：{instances}");

            // 时点快照：工具本身不得移动光标或切换前台。
            await Task.Delay(800, TestContext.Current.CancellationToken);   // 等启动/首次布局完成
            var baseline = await CaptureQuietInputStateAsync();

            // 1) 真实 HitTest：锚点内部的 zoomHit 是命中元素，而不是锚点本身。
            var hit = await Call(mcp, "ui_hit_test", new()
            {
                ["node"] = zoomAnchor, ["x"] = 60, ["y"] = 45, ["space"] = "dip",
            });
            Assert.Contains("AutoId=wheelZoomHit", hit, StringComparison.Ordinal);

            // 2) 焦点基线：先在应用内聚焦一个文本框；滚轮不得把它移走。
            var focus = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(CultureInfo.InvariantCulture),
                ["name"] = "wheelFocusBox", ["type"] = "Edit",
                ["verb"] = "focus", ["allowForegroundChange"] = true,
            });
            Assert.Contains("焦点", focus, StringComparison.Ordinal);
            Assert.Equal("焦点:wheelFocusBox", await ReadValueAsync(mcp, pid, "wheelFocusValue"));
            var quiet = await CaptureQuietInputStateAsync();

            Assert.Equal("Zoom:1", await ReadValueAsync(mcp, pid, "wheelZoomValue"));

            // 3) 锚点 + 局部坐标：deltaY=2 必须原样交给命中的 wheelZoomHit（再冒泡到自定义 Canvas 模型）。
            var wheel = await Call(mcp, "ui_wheel_event", new()
            {
                ["node"] = zoomAnchor, ["expectedHit"] = zoomHit, ["x"] = 60, ["y"] = 45,
                ["deltaX"] = 0, ["deltaY"] = 2, ["space"] = "dip", ["timeoutSeconds"] = 5,
            });
            Assert.Contains("结果: Dispatched", wheel, StringComparison.Ordinal);
            Assert.Contains($"实际命中: {zoomHit}", wheel, StringComparison.Ordinal);

            Assert.Equal(2.25, await ReadNumberAsync(mcp, pid, "wheelZoomValue", "Zoom:"), 3);
            Assert.Equal("Source:wheelZoomHit", await ReadValueAsync(mcp, pid, "wheelZoomSource"));
            Assert.Equal("Event:PointerWheelChanged", await ReadValueAsync(mcp, pid, "wheelZoomEvent"));
            // 只派发滚轮：没有合成 PointerPressed/Released。
            Assert.Equal("PointerDown:0", await ReadValueAsync(mcp, pid, "wheelPointerCount"));
            // 滚轮不改变键盘焦点。
            Assert.Equal("焦点:wheelFocusBox", await ReadValueAsync(mcp, pid, "wheelFocusValue"));

            // 4) 内置 ScrollViewer：同一工具对命中内容派发滚轮后，Offset 必须真的变化。
            Assert.Equal("OffsetY:0", await ReadValueAsync(mcp, pid, "wheelScrollValue"));
            var scrollHit = await Call(mcp, "ui_hit_test", new()
            {
                ["node"] = scroll, ["x"] = 20, ["y"] = 20, ["space"] = "dip",
            });
            Assert.Contains("AutoId=wheelScrollContent", scrollHit, StringComparison.Ordinal);

            var scrollWheel = await Call(mcp, "ui_wheel_event", new()
            {
                ["node"] = scroll, ["expectedHit"] = scrollContent, ["x"] = 20, ["y"] = 20,
                ["deltaX"] = 0, ["deltaY"] = -2, ["space"] = "dip",
                ["instance"] = instance,   // 可选 instance 与 node 前缀一致时必须接受
            });
            Assert.Contains("结果: Dispatched", scrollWheel, StringComparison.Ordinal);
            Assert.True(await ReadNumberAsync(mcp, pid, "wheelScrollValue", "OffsetY:") > 0,
                "ScrollViewer.Offset.Y 在滚轮派发后仍为 0：事件没有到内置滚动处理链。");

            // 5) 零打扰：光标与前台不得因本工具变化；焦点保持。
            AssertNoTargetFocus(quiet, app, "ui_wheel_event");
            Assert.Equal("焦点:wheelFocusBox", await ReadValueAsync(mcp, pid, "wheelFocusValue"));
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task AvaloniaWheel_RejectsADifferentLiveHitWithoutDispatching()
    {
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WheelSampleExe("11.3.0"));
        try
        {
            var find = await WaitAgentFindAsync(mcp, app.Id, "wheelZoomAnchor");
            var anchor = NodeOf(find, "wheelZoomAnchor");
            var hit = NodeOf(find, "wheelZoomHit");
            var missing = await Call(mcp, "ui_wheel_event", new()
            {
                ["node"] = anchor, ["x"] = 60, ["y"] = 45, ["deltaY"] = 2,
            });
            Assert.Contains("expectedHit", missing);
            Assert.Contains("结果: Rejected", missing);
            var foreign = await Call(mcp, "ui_wheel_event", new()
            {
                ["node"] = anchor, ["expectedHit"] = $"{Guid.NewGuid():N}:1", ["x"] = 60, ["y"] = 45, ["deltaY"] = 2,
            });
            Assert.Contains("不一致", foreign);
            Assert.Contains("结果: Rejected", foreign);
            var rejected = await Call(mcp, "ui_wheel_event", new()
            {
                ["node"] = anchor, ["expectedHit"] = anchor, ["x"] = 60, ["y"] = 45, ["deltaY"] = 2,
            });
            var zoom = await ReadValueAsync(mcp, app.Id, "wheelZoomValue");
            Assert.Equal("Zoom:1", zoom);
            Assert.Contains("结果: Rejected", rejected);
            Assert.Contains(hit, rejected);

            var empty = await Call(mcp, "ui_wheel_event", new()
            {
                ["node"] = anchor, ["expectedHit"] = hit, ["x"] = -9999, ["y"] = -9999, ["deltaY"] = 2,
            });
            Assert.Contains("该点没有命中可交互元素", empty);
            Assert.Contains("结果: Rejected", empty);
            Assert.Equal("Zoom:1", await ReadValueAsync(mcp, app.Id, "wheelZoomValue"));
        }
        finally { Kill(app); }
    }

    [Fact]
    public async Task WpfWheel_IsUnsupported_AndDoesNotFallBackToSemanticScroll()
    {
        var exe = RuntimeAgentTests.WpfSampleExe;
        Assert.True(File.Exists(exe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");

        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(exe);
        try
        {
            var pid = app.Id;
            var find = await WaitAgentFindAsync(mcp, pid, "scrollAmbiguous");
            var node = NodeOf(find, "scrollAmbiguous");
            var before = await ReadValueAsync(mcp, pid, "scrollRead");

            // WPF 不得声称支持滚轮路由事件。
            var instances = await Call(mcp, "ui_instances", new() { ["process"] = pid.ToString(CultureInfo.InvariantCulture) });
            Assert.DoesNotContain("wheel-event", instances);


            var wheel = await Call(mcp, "ui_wheel_event", new()
            {
                ["node"] = node, ["x"] = 10, ["y"] = 10,
                ["deltaX"] = 0, ["deltaY"] = -2, ["space"] = "dip",
            });

            Assert.Contains("结果: Unsupported", wheel, StringComparison.Ordinal);
            Assert.Contains("不会替换为语义滚动", wheel, StringComparison.Ordinal);

            // 无回退：语义滚动/其它动作不得被偷偷执行。
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Equal(before, await ReadValueAsync(mcp, pid, "scrollRead"));
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task WheelContract_ParsesNodeAndInstance_AndValidatesPointAndDeltaBeforeDispatch()
    {
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();

        var malformed = await Call(mcp, "ui_wheel_event", new() { ["node"] = "not-a-node", ["deltaY"] = 1 });
        Assert.Contains("node 必须是", malformed, StringComparison.Ordinal);
        Assert.Contains("结果: Rejected", malformed, StringComparison.Ordinal);

        // 合法格式但不存在的实例：只在参数层失败，不发送请求。
        const string node = "00000000000000000000000000000000:5";
        var mismatch = await Call(mcp, "ui_wheel_event", new()
        {
            ["node"] = node, ["instance"] = "11111111111111111111111111111111", ["deltaY"] = 1,
        });
        Assert.Contains("不一致", mismatch, StringComparison.Ordinal);
        Assert.Contains("结果: Rejected", mismatch, StringComparison.Ordinal);

        var badSpace = await Call(mcp, "ui_wheel_event", new()
        {
            ["node"] = node, ["space"] = "screen", ["deltaY"] = 1,
        });
        Assert.Contains("space 只支持", badSpace, StringComparison.Ordinal);

        var zeroDelta = await Call(mcp, "ui_wheel_event", new()
        {
            ["node"] = node, ["deltaX"] = 0, ["deltaY"] = 0,
        });
        Assert.Contains("不能同时为零", zeroDelta, StringComparison.Ordinal);

        var tooLarge = await Call(mcp, "ui_wheel_event", new()
        {
            ["node"] = node, ["deltaY"] = 101,
        });
        Assert.Contains("[-100,100]", tooLarge, StringComparison.Ordinal);
    }

    // ===== 夹具/命令帮助 =====

    private static string WheelSampleExe(string avaloniaVersion)
    {
        var root = Environment.GetEnvironmentVariable("SHARPSIGHT_WHEEL_FIXTURES");
        var artifacts = string.IsNullOrWhiteSpace(root)
            ? Path.Combine(TestDataPaths.RepositoryRoot, "tests", "TestData", "WheelSample")
            : root;
        return Path.Combine(artifacts, avaloniaVersion, "bin", "WheelSample", "release", "WheelSample.exe");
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
            var instances = await Call(mcp, "ui_instances", new() { ["process"] = pid.ToString(CultureInfo.InvariantCulture) });
            if (!instances.Contains($"pid={pid}", StringComparison.Ordinal))
            {
                await Task.Delay(300, TestContext.Current.CancellationToken);
                continue;
            }
            last = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(CultureInfo.InvariantCulture), ["limit"] = 300 });
            if (last.Contains($"AutoId={mustContainAutoId}", StringComparison.Ordinal)) return last;
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"运行时 Agent（pid={pid}）在 60s 内未就绪或未找到 AutoId={mustContainAutoId}。最近 ui_find：{last}");
        return last;
    }

    private static string NodeOf(string findText, string autoId)
    {
        foreach (var raw in findText.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("[", StringComparison.Ordinal)) continue;
            var autoIdToken = Regex.Match(line, @"AutoId=(\S+)");
            if (!autoIdToken.Success || !string.Equals(autoIdToken.Groups[1].Value, autoId, StringComparison.Ordinal))
                continue;
            var node = Regex.Match(line, @"node=([0-9a-f]{32}:\d+)");
            if (node.Success) return node.Groups[1].Value;
        }
        throw new Xunit.Sdk.XunitException($"ui_find 结果未找到 AutoId={autoId} 的 node 引用：{findText}");
    }

    private static string InstanceOf(string node)
    {
        var separator = node.IndexOf(':');
        Assert.True(separator == 32, $"node 引用格式异常：{node}");
        return node[..separator];
    }

    private static async Task<string> ReadValueAsync(McpClient mcp, int pid, string autoId)
    {
        var text = await Call(mcp, "ui_get", new()
        {
            ["process"] = pid.ToString(CultureInfo.InvariantCulture), ["name"] = autoId, ["what"] = "value",
        });
        var marker = "what=value → ";
        var at = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(at >= 0, $"ui_get {autoId} 未返回 value 行：{text}");
        var line = text[(at + marker.Length)..];
        var end = line.IndexOf('\n');
        return (end >= 0 ? line[..end] : line).Trim();
    }

    private static async Task<double> ReadNumberAsync(McpClient mcp, int pid, string autoId, string prefix)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = await ReadValueAsync(mcp, pid, autoId);
            if (last.StartsWith(prefix, StringComparison.Ordinal)
                && double.TryParse(last[prefix.Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return value;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"{autoId} 在 5s 内未变成 {prefix}<数值>。最近：{last}");
        return double.NaN;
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

    // ===== 前台/光标基线（与 RuntimeAgentTests 同口径） =====

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly bool Contains(int x, int y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    private readonly record struct InputSnapshot(NativePoint Cursor, IntPtr Foreground);

    private static InputSnapshot CaptureInputState()
    {
        GetCursorPos(out var p);
        return new InputSnapshot(p, GetForegroundWindow());
    }

    private static bool Same(InputSnapshot a, InputSnapshot b)
        => a.Cursor.X == b.Cursor.X && a.Cursor.Y == b.Cursor.Y && a.Foreground == b.Foreground;

    private static async Task<InputSnapshot> CaptureQuietInputStateAsync()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var a = CaptureInputState();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            var b = CaptureInputState();
            if (Same(a, b)) return b;
        }
        Assert.Skip("操作前桌面输入状态持续变化（检出外部光标/前台活动）——跳过不抢鼠标/前台断言。");
        return default;
    }

    private static void AssertNoTargetFocus(InputSnapshot before, Process app, string action)
    {
        var after = CaptureInputState();
        if (Same(before, after)) return;

        app.Refresh();
        var hwnd = app.MainWindowHandle;
        var targetForeground = hwnd != IntPtr.Zero && after.Foreground == hwnd;
        var cursorInside = hwnd != IntPtr.Zero
                           && GetWindowRect(hwnd, out var rect)
                           && rect.Contains(after.Cursor.X, after.Cursor.Y);

        Assert.False(targetForeground || cursorInside,
            $"{action} 期间目标应用被带到前台或光标落入目标窗口：光标 ({before.Cursor.X},{before.Cursor.Y}) → ({after.Cursor.X},{after.Cursor.Y})；"
            + $"前台 {before.Foreground} → {after.Foreground}（targetHwnd={hwnd}）。");

        Assert.Skip($"{action} 期间检测到外部桌面活动（目标窗口未获前台、光标未落入目标窗口）；跳过零打扰断言。");
    }
}
