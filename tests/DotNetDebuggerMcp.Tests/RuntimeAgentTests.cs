using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 运行时 Agent 端到端：真实启动 WPF/Avalonia fixture，经 MCP 文本契约验证
/// 查找/写值+绑定提交/命令/自定义控件指针/状态读取/原生截图，以及多实例路由。
/// 操作期间不移动系统光标、不切换前台（windowstate 除外，本类不覆盖）。
/// </summary>
[Collection("UiTools")]
public sealed class RuntimeAgentTests
{
    internal static string WpfSampleExe => Path.Combine(
        Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!, "WpfBindingSample", "WpfBindingSample.exe");

    internal static string AvaloniaSampleExe => Path.Combine(
        Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!, "AvaloniaSample", "AvaloniaSample.exe");

    [Theory]
    [InlineData("WPF")]
    [InlineData("Avalonia")]
    public async Task ExplicitBindingUpdateChangesTheViewModelOnlyAfterTheUpdateRequest(string framework)
    {
        var exe = framework == "WPF" ? WpfSampleExe : AvaloniaSampleExe;
        Assert.True(File.Exists(exe), $"缺少 {exe}，请先运行 generate-testdata.ps1。");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(exe);
        try
        {
            var pid = app.Id.ToString();
            var find = await WaitAgentFindAsync(mcp, app.Id, "nameBox");
            var nameIndex = IndexByAutoId(find, "nameBox");
            var nodeLine = Assert.Single(find.Split('\n'), line => line.StartsWith($"[{nameIndex}] ", StringComparison.Ordinal));
            var node = Regex.Match(nodeLine, @"\bnode=([0-9a-f]{32}:\d+)\b").Groups[1].Value;
            Assert.NotEmpty(node);
            var inspect = new Dictionary<string, object?> { ["node"] = node, ["property"] = "Text" };
            var before = await Call(mcp, "ui_binding_inspect", inspect);
            Assert.Contains("结果: Completed", before);

            const string input = "phase01-explicit-update";
            var write = await Call(mcp, "ui_input", new()
            {
                ["process"] = pid, ["index"] = nameIndex, ["frameId"] = FrameOf(find),
                ["value"] = input, ["commit"] = false,
            });
            Assert.Contains("已写入", write);
            var target = await Call(mcp, "ui_binding_inspect", inspect);
            Assert.Contains(input, target);
            var vm = new Dictionary<string, object?>
            {
                ["process"] = pid, ["what"] = "value", ["index"] = IndexByAutoId(find, "vmName"),
            };
            Assert.DoesNotContain(input, await Call(mcp, "ui_get", vm));

            var update = await Call(mcp, "ui_binding_update", new(inspect) { ["direction"] = "source" });
            Assert.Contains("结果: Dispatched", update);
            await WaitValueAsync(mcp, app.Id, IndexByAutoId(find, "vmName"), $"ViewModel: {input}");

            var watch = await Call(mcp, "ui_property_watch", new(inspect) { ["durationMilliseconds"] = 100 });
            Assert.Contains("结果: Completed", watch);
            Assert.Contains("退订状态: Removed", watch);
            Assert.Contains("停止原因: Elapsed", watch);
            Assert.Contains(input, watch);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("wpf", "net10.0-windows", "WpfBindingDiagnosticSample", "bindingErrorProbe", "SourceUpdateFailed")]
    [InlineData("avalonia", "12.2.1", "AvaloniaBindingSample", "mcpBindingHistoryTrigger", "PathError")]
    public async Task BindingErrorHistoryIsAvailableThroughStdioAfterAnApplicationEvent(
        string framework, string version, string executable, string trigger, string expectedReason)
    {
        var fixtures = Environment.GetEnvironmentVariable("SHARPSIGHT_BINDING_FIXTURES");
        if (string.IsNullOrEmpty(fixtures)) Assert.Skip("缺少真实绑定夹具目录 SHARPSIGHT_BINDING_FIXTURES。");
        var exe = Assert.Single(Directory.GetFiles(Path.Combine(fixtures, framework, version, "bin"),
            executable + ".exe", SearchOption.AllDirectories));
        using var app = Launch(exe, startInfo => startInfo.Environment["SHARPSIGHT_BINDING_TRACE"] = "1");
        try
        {
            await using var mcp = await DebugMcpToolsTests.ConnectAsync();
            var find = await WaitAgentFindAsync(mcp, app.Id, trigger);
            var selector = new Dictionary<string, object?> { ["instance"] = app.Id.ToString() };
            var before = await Call(mcp, "ui_binding_errors", selector);
            Assert.Contains("采集状态: Inactive", before);
            Assert.Contains("本页: 0", before);
            var start = await Call(mcp, "ui_binding_errors", new(selector) { ["action"] = "start" });
            Assert.Contains("结果: Completed", start);

            var click = await Call(mcp, "ui_action", new()
            {
                ["process"] = app.Id.ToString(), ["index"] = IndexByAutoId(find, trigger),
                ["frameId"] = FrameOf(find), ["verb"] = "raise-click",
            });
            Assert.Contains("结果: Dispatched", click);
            var history = await Call(mcp, "ui_binding_errors", selector);
            Assert.Contains("历史观察", history);
            Assert.Contains(expectedReason, history);
            Assert.Matches(@"下一游标: [1-9]\d*", history);
            var stopped = await Call(mcp, "ui_binding_errors", new(selector) { ["action"] = "stop" });
            Assert.Contains("采集状态: Inactive", stopped);
            Assert.Contains(expectedReason, stopped);
        }
        finally { Kill(app); }
    }

    [Fact]
    public async Task WpfRuntimeAgent_FullLoop_NoForegroundOrCursorChange()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfSampleExe);
        try
        {
            var pid = app.Id;
            var find = await WaitAgentFindAsync(mcp, pid, "nameBox");
            await Task.Delay(800, TestContext.Current.CancellationToken);   // 等窗口 Show/激活等启动期动作完成
            var baseline = await CaptureQuietInputStateAsync();

            var nameIndex = IndexByAutoId(find, "nameBox");
            var input = await Call(mcp, "ui_input", new() { ["process"] = pid.ToString(), ["index"] = nameIndex, ["frameId"] = FrameOf(find), ["value"] = "hello-agent" });
            Assert.Contains("提交绑定", input);

            var vmIndex = IndexByAutoId(find, "vmName");
            await WaitValueAsync(mcp, pid, vmIndex, "hello-agent");
            var wait = await Call(mcp, "ui_wait", new() { ["process"] = pid.ToString(), ["text"] = "hello-agent", ["timeoutSeconds"] = 5 });
            Assert.Contains("出现", wait);

            var submit = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["index"] = IndexByAutoId(find, "submitButton"), ["frameId"] = FrameOf(find), ["verb"] = "invoke" });
            Assert.Contains("AutomationPeer", submit);
            await WaitValueAsync(mcp, pid, IndexByAutoId(find, "submitRead"), "提交读到: hello-agent");

            var command = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["index"] = IndexByAutoId(find, "commandButton"), ["frameId"] = FrameOf(find), ["verb"] = "command" });
            Assert.Contains("阶段: ExecuteReturned", command);
            await WaitValueAsync(mcp, pid, IndexByAutoId(find, "commandRead"), "命令:1");

            var png = Path.Combine(Path.GetTempPath(), $"agent-wpf-{Guid.NewGuid():N}.png");
            var shot = await Call(mcp, "screenshot", new() { ["mode"] = "window", ["processId"] = pid, ["filePath"] = png });
            Assert.Contains("运行时 Agent", shot);
            Assert.True(File.Exists(png), shot);
            Assert.True(new FileInfo(png).Length > 1000);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, File.ReadAllBytes(png).Take(4).ToArray());

            var colorPng = Path.Combine(Path.GetTempPath(), $"agent-wpf-color-{Guid.NewGuid():N}.png");
            var colorShot = await Call(mcp, "screenshot", new() { ["mode"] = "element", ["processId"] = pid, ["element"] = "colorProbe", ["filePath"] = colorPng });
            Assert.Contains("运行时 Agent", colorShot);
            Assert.True(File.Exists(colorPng), colorShot);
            AssertPngHasRedCenter(colorPng);

            var password = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["what"] = "value", ["name"] = "password" });
            Assert.Contains("secret-value", password);
            var passwordFind = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["text"] = "password" });
            Assert.Contains("secret-value", passwordFind);

            var denied = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["verb"] = "windowstate", ["windowstate"] = "minimized" });
            Assert.Contains("默认禁止", denied);

            AssertNoTargetFocus(baseline, app, "WPF 运行时 Agent 全流程");

            // 最小化后仍用框架原生离屏渲染截到真实内容（不是 WGC 的占位/残影）。
            var minimized = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["verb"] = "windowstate", ["windowstate"] = "minimized", ["allowForegroundChange"] = true });
            Assert.Contains("minimized", minimized);
            var minPng = Path.Combine(Path.GetTempPath(), $"agent-wpf-min-{Guid.NewGuid():N}.png");
            var minShot = await Call(mcp, "screenshot", new() { ["mode"] = "window", ["processId"] = pid, ["filePath"] = minPng });
            Assert.Contains("运行时 Agent", minShot);
            Assert.True(File.Exists(minPng), minShot);
            Assert.True(new FileInfo(minPng).Length > 1000);

            // 空字符串是合法的清空输入框操作。先重新 ui_find，避免使用已被后续筛选快照替换的旧 index。
            var refreshed = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["limit"] = 300 });
            var cleared = await Call(mcp, "ui_input", new() { ["process"] = pid.ToString(), ["index"] = IndexByAutoId(refreshed, "nameBox"), ["frameId"] = FrameOf(refreshed), ["value"] = "" });
            Assert.Contains("已写入", cleared);
            await WaitValueAsync(mcp, pid, IndexByAutoId(refreshed, "vmName"), "");
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task AvaloniaRuntimeAgent_FullLoop_NoForegroundOrCursorChange()
    {
        Assert.True(File.Exists(AvaloniaSampleExe), "AvaloniaSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(AvaloniaSampleExe);
        try
        {
            var pid = app.Id;
            var find = await WaitAgentFindAsync(mcp, pid, "nameBox");
            await Task.Delay(800, TestContext.Current.CancellationToken);   // 等窗口 Show/激活等启动期动作完成
            var baseline = await CaptureQuietInputStateAsync();

            var input = await Call(mcp, "ui_input", new() { ["process"] = pid.ToString(), ["index"] = IndexByAutoId(find, "nameBox"), ["frameId"] = FrameOf(find), ["value"] = "hello-agent" });
            Assert.Contains("提交绑定", input);
            await WaitValueAsync(mcp, pid, IndexByAutoId(find, "vmName"), "hello-agent");

            var submit = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["index"] = IndexByAutoId(find, "submitButton"), ["frameId"] = FrameOf(find), ["verb"] = "invoke" });
            Assert.Contains("AutomationPeer", submit);
            await WaitValueAsync(mcp, pid, IndexByAutoId(find, "submitRead"), "提交读到: hello-agent");

            var command = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["index"] = IndexByAutoId(find, "commandButton"), ["frameId"] = FrameOf(find), ["verb"] = "command" });
            Assert.Contains("阶段: ExecuteReturned", command);
            await WaitValueAsync(mcp, pid, IndexByAutoId(find, "commandRead"), "命令:1");

            var png = Path.Combine(Path.GetTempPath(), $"agent-avalonia-{Guid.NewGuid():N}.png");
            var shot = await Call(mcp, "screenshot", new() { ["mode"] = "window", ["processId"] = pid, ["filePath"] = png });
            Assert.Contains("运行时 Agent", shot);
            Assert.True(File.Exists(png), shot);
            Assert.True(new FileInfo(png).Length > 1000);

            AssertNoTargetFocus(baseline, app, "Avalonia 运行时 Agent 全流程");

            var minimized = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["verb"] = "windowstate", ["windowstate"] = "minimized", ["allowForegroundChange"] = true });
            Assert.Contains("minimized", minimized);
            var minPng = Path.Combine(Path.GetTempPath(), $"agent-avalonia-min-{Guid.NewGuid():N}.png");
            var minShot = await Call(mcp, "screenshot", new() { ["mode"] = "window", ["processId"] = pid, ["filePath"] = minPng });
            Assert.Contains("运行时 Agent", minShot);
            Assert.True(File.Exists(minPng), minShot);
            Assert.True(new FileInfo(minPng).Length > 1000);
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task QueuedOperation_IsAbortedWhenClientTimesOut(string framework)
    {
        var exe = framework == "wpf" ? WpfSampleExe : AvaloniaSampleExe;
        Assert.True(File.Exists(exe), $"{Path.GetFileName(exe)} 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(exe);
        try
        {
            var pid = app.Id;
            var find = await WaitAgentFindAsync(mcp, pid, "sleepButton");
            await Task.Delay(500, TestContext.Current.CancellationToken);
            var frame = FrameOf(find);
            var sleepIndex = IndexByAutoId(find, "sleepButton");
            var counterIndex = IndexByAutoId(find, "counterButton");

            // 让 UI 线程真正进入 Sleep（handler 在 Dispatcher 上异步执行）。
            await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = sleepIndex, ["verb"] = "invoke", ["frameId"] = frame,
            });
            await Task.Delay(300, TestContext.Current.CancellationToken);

            // UI 仍阻塞：提交副作用操作，1s 后客户端超时并断开；服务端取消应 Abort 尚未出队的操作。
            var queued = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = counterIndex, ["verb"] = "invoke", ["frameId"] = frame,
                ["timeoutSeconds"] = 1,
            });
            Assert.Contains("OutcomeUnknown", queued);
            Assert.Contains("请求:", queued);
            Assert.Contains("不要直接重试", queued);

            // 等 Sleep 结束；被取消的操作不得执行。
            await Task.Delay(2600, TestContext.Current.CancellationToken);
            var counter = await Call(mcp, "ui_get", new()
            {
                ["process"] = pid.ToString(), ["index"] = IndexByAutoId(find, "counterRead"), ["what"] = "value",
            });
            Assert.Contains("计数:0", counter);

            // 恢复后正常操作仍生效。
            await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = counterIndex, ["verb"] = "invoke", ["frameId"] = frame,
                ["timeoutSeconds"] = 5,
            });
            await WaitValueAsync(mcp, pid, IndexByAutoId(find, "counterRead"), "计数:1");
        }
        finally
        {
            Kill(app);
        }
    }

    private static int FrameOf(string findText)
    {
        var match = Regex.Match(findText, @"frameId=(\d+)");
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    [Fact]
    public async Task Screenshot_ExplicitInstanceAddressesAgentAndNeverFallsBack()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfSampleExe);
        try
        {
            var pid = app.Id;
            await WaitAgentFindAsync(mcp, pid, "nameBox");
            var instances = await Call(mcp, "ui_instances", new() { ["process"] = pid.ToString() });
            var instance = Regex.Match(instances, @"instance=([0-9a-f]{32})");
            Assert.True(instance.Success, instances);
            var instanceId = instance.Groups[1].Value;

            var windowPng = TempPng();
            var byInstance = await Call(mcp, "screenshot", new()
            {
                ["mode"] = "window", ["instance"] = instanceId, ["filePath"] = windowPng,
            });
            Assert.Contains("运行时 Agent", byInstance);
            Assert.True(File.Exists(windowPng), byInstance);

            // mode=auto 仅给 instance 时推断为 window。
            var autoPng = TempPng();
            var auto = await Call(mcp, "screenshot", new()
            {
                ["mode"] = "auto", ["instance"] = instanceId, ["filePath"] = autoPng,
            });
            Assert.Contains("运行时 Agent", auto);

            var elementPng = TempPng();
            var byElement = await Call(mcp, "screenshot", new()
            {
                ["mode"] = "element", ["instance"] = instanceId, ["element"] = "colorProbe", ["filePath"] = elementPng,
            });
            Assert.Contains("运行时 Agent", byElement);
            AssertPngHasRedCenter(elementPng);

            var mismatch = await Call(mcp, "screenshot", new()
            {
                ["mode"] = "window", ["instance"] = instanceId, ["processId"] = pid + 1, ["filePath"] = TempPng(),
            });
            Assert.Contains("不一致", mismatch);

            var missing = await Call(mcp, "screenshot", new()
            {
                ["mode"] = "window", ["instance"] = "missing-instance", ["filePath"] = TempPng(),
            });
            Assert.Contains("未发现可用 Agent，无法确认是否已注入", missing);
            Assert.Contains("结果: NotExecuted", missing);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task Snapshot_SideEffectIndexRequiresFrameId_AndStaleFrameIsRejected()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfSampleExe);
        try
        {
            var pid = app.Id;
            var find = await WaitAgentFindAsync(mcp, pid, "nameBox");
            var frame = FrameOf(find);
            var index = IndexByAutoId(find, "submitButton");

            var missing = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = index, ["verb"] = "invoke",
            });
            Assert.Contains("必须同时传", missing);

            // 新 ui_find 后旧 frameId 必须失效。
            await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["limit"] = 300 });
            var stale = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = index, ["frameId"] = frame, ["verb"] = "invoke",
            });
            Assert.Contains("已过期", stale);

            // 过滤后的快照不能被误当成全局唯一：按名仍应能定位到快照外的控件。
            await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["text"] = "password" });
            var byName = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["name"] = "submitButton", ["verb"] = "invoke",
            });
            Assert.Contains("AutomationPeer", byName);

            // 截图也必须使用同一份快照：旧 frameId 被拒绝。
            var shot = await Call(mcp, "screenshot", new()
            {
                ["mode"] = "element", ["processId"] = pid, ["element"] = "colorProbe",
                ["frameId"] = frame, ["filePath"] = TempPng(),
            });
            Assert.Contains("已过期", shot);
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf", "WpfBindingSample.dll", "OnSubmit")]
    [InlineData("avalonia", "AvaloniaSample.dll", "OnSubmitClicked")]
    public async Task RuntimeAgent_WhileClrPaused_ReportsLimitThenRecovers(string framework, string moduleName, string methodName)
    {
        var exe = framework == "wpf" ? WpfSampleExe : AvaloniaSampleExe;
        var processName = framework == "wpf" ? "WpfBindingSample" : "AvaloniaSample";
        Assert.True(File.Exists(exe), $"{Path.GetFileName(exe)} 不存在，请先运行 generate-testdata.ps1");
        var token = DebugMcpToolsTests.ReadMethodToken(Path.ChangeExtension(exe, ".dll"), methodName);
        Assert.True(token > 0, $"{processName} 未找到 {methodName} 方法");

        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(exe);
        try
        {
            var pid = app.Id;
            await WaitAgentFindAsync(mcp, pid, "nameBox");

            var attach = await DebugMcpToolsTests.CallAsync(mcp, "debug_attach", new Dictionary<string, object?> { ["processId"] = pid });
            Assert.True(attach.IsError != true, attach.Text());
            var cont = await DebugMcpToolsTests.CallAsync(mcp, "debug_continue", new Dictionary<string, object?>());
            Assert.True(cont.IsError != true, cont.Text());
            var set = await DebugMcpToolsTests.CallAsync(mcp, "debug_breakpoint", new Dictionary<string, object?>
            {
                ["moduleName"] = moduleName, ["token"] = $"0x{token:x8}", ["ilOffset"] = 0,
            });
            Assert.True(set.IsError != true, set.Text());
            await DebugMcpToolsTests.WaitBoundAsync(mcp, DebugMcpToolsTests.ParseBreakpointId(set.Text()));

            // 点击会命中入口断点：UI 线程被调试器冻结，Agent 调用可能已派发/超时，但不能被说成「未执行」。
            var invoke = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["name"] = "submitButton", ["verb"] = "invoke" });
            Assert.DoesNotContain("NotExecuted", invoke);
            var wait = await DebugMcpToolsTests.CallAsync(mcp, "debug_wait", new Dictionary<string, object?> { ["waitSeconds"] = 20 });
            Assert.True(wait.IsError != true, wait.Text());
            Assert.Contains("已停下", wait.Text());

            // 暂停期间 UI 工具必须直接返回限制，而不是等 Agent 管道超时。
            var paused = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString() });
            Assert.Contains("已被 CLR 调试器暂停", paused);
            Assert.Contains("结果: NotExecuted", paused);
            var write = await Call(mcp, "ui_input", new()
            {
                ["process"] = pid.ToString(), ["name"] = "nameBox", ["value"] = "paused-write",
            });
            Assert.Contains("已被 CLR 调试器暂停", write);
            Assert.Contains("结果: NotExecuted", write);

            var clear = await DebugMcpToolsTests.CallAsync(mcp, "debug_breakpoint", new Dictionary<string, object?> { ["action"] = "clear" });
            Assert.True(clear.IsError != true, clear.Text());
            var resume = await DebugMcpToolsTests.CallAsync(mcp, "debug_continue", new Dictionary<string, object?>());
            Assert.True(resume.IsError != true, resume.Text());

            await Task.Delay(500, TestContext.Current.CancellationToken);
            var recovered = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["limit"] = 300 });
            Assert.Contains("nameBox", recovered);
            var value = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["name"] = "nameBox", ["what"] = "value" });
            Assert.DoesNotContain("paused-write", value);

            var disc = await DebugMcpToolsTests.CallAsync(mcp, "debug_session", new Dictionary<string, object?> { ["action"] = "disconnect" });
            Assert.True(disc.IsError != true, disc.Text());
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task MultipleInstances_RequireExplicitInstance()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var first = Launch(WpfSampleExe);
        using var second = Launch(WpfSampleExe);
        try
        {
            var firstFind = await WaitAgentFindAsync(mcp, first.Id, "nameBox");
            var secondFind = await WaitAgentFindAsync(mcp, second.Id, "nameBox");

            await Call(mcp, "ui_input", new() { ["process"] = first.Id.ToString(), ["instance"] = first.Id.ToString(), ["index"] = IndexByAutoId(firstFind, "nameBox"), ["frameId"] = FrameOf(firstFind), ["value"] = "first-instance" });
            await Call(mcp, "ui_input", new() { ["process"] = second.Id.ToString(), ["instance"] = second.Id.ToString(), ["index"] = IndexByAutoId(secondFind, "nameBox"), ["frameId"] = FrameOf(secondFind), ["value"] = "second-instance" });

            await WaitValueAsync(mcp, first.Id, IndexByAutoId(firstFind, "vmName"), "first-instance");
            await WaitValueAsync(mcp, second.Id, IndexByAutoId(secondFind, "vmName"), "second-instance");

            var instances = await Call(mcp, "ui_instances", new());
            Assert.Contains($"pid={first.Id}", instances);
            Assert.Contains($"pid={second.Id}", instances);

            var miss = await Call(mcp, "ui_instances", new() { ["process"] = Guid.NewGuid().ToString("N") });
            Assert.Contains("筛选条件无匹配", miss);
            Assert.Contains("process", miss);
            Assert.DoesNotContain("ui_launch", miss);
            Assert.DoesNotContain("debug_launch", miss);
            Assert.Contains("结果: NotExecuted", miss);
        }
        finally
        {
            Kill(first);
            Kill(second);
        }
    }

    [Fact]
    public async Task Restart_IsRediscovered()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();

        var first = Launch(WpfSampleExe);
        var firstPid = first.Id;
        try
        {
            await WaitAgentFindAsync(mcp, firstPid, "nameBox");
        }
        finally
        {
            Kill(first);
        }

        using var second = Launch(WpfSampleExe);
        try
        {
            await WaitAgentFindAsync(mcp, second.Id, "nameBox");
            Assert.NotEqual(firstPid, second.Id);
        }
        finally
        {
            Kill(second);
        }
    }

    [Fact]
    public async Task MissingExplicitInstanceReportsUnknownInjectionOverMcp()
    {
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();

        var missingInstance = await Call(mcp, "ui_find", new() { ["process"] = "NoSuchApp", ["instance"] = "missing-instance" });
        Assert.Contains("未发现可用 Agent，无法确认是否已注入", missingInstance);
        Assert.Contains("结果: NotExecuted", missingInstance);
    }

    [Fact]
    public async Task TreeKinds_AndSnapshotInvalidation()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfSampleExe);
        try
        {
            var pid = app.Id;
            var full = await WaitAgentFindAsync(mcp, pid, "nameBox");
            var staleIndex = IndexByAutoId(full, "vmName");

            var logical = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["tree"] = "logical", ["limit"] = 300 });
            Assert.Contains("tree=logical", logical);
            var semantic = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["tree"] = "semantic", ["limit"] = 300 });
            Assert.Contains("tree=semantic", semantic);
            var roots = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["allRoots"] = true, ["limit"] = 300 });
            Assert.Contains("根=", roots);

            // 后一次带筛选的 ui_find 会替换快照，旧 index 必须被拒绝而不是静默套用。
            await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["text"] = "password" });
            var stale = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = staleIndex, ["what"] = "value" });
            Assert.Contains("超出该快照", stale);
        }
        finally
        {
            Kill(app);
        }
    }

    private static string TempPng() => Path.Combine(Path.GetTempPath(), $"agent-shot-{Guid.NewGuid():N}.png");

    private static void AssertPngHasRedCenter(string path)
    {
        using var bitmap = new System.Drawing.Bitmap(path);
        var color = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        Assert.True(color.R > 180 && color.G < 120 && color.B < 120,
            $"{Path.GetFileName(path)} 中心像素不是红色：A={color.A} R={color.R} G={color.G} B={color.B}");
    }

    private static Process Launch(string exe, Action<ProcessStartInfo>? configure = null)
    {
        var startInfo = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        configure?.Invoke(startInfo);
        var process = Process.Start(startInfo)!;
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
            var instances = await Call(mcp, "ui_instances", new() { ["process"] = pid.ToString().ToString() });
            if (!instances.Contains($"pid={pid}"))
            {
                await Task.Delay(300, TestContext.Current.CancellationToken);
                continue;
            }
            last = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["limit"] = 300 });
            if (FindIndexByAutoId(last, mustContainAutoId) is not null) return last;
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"运行时 Agent（pid={pid}）在 60s 内未就绪或未找到 AutoId={mustContainAutoId}。最近 ui_find：{last}");
        return last;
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

    private static int IndexByAutoId(string findText, string autoId)
        => FindIndexByAutoId(findText, autoId)
           ?? throw new Xunit.Sdk.XunitException($"ui_find 结果未找到 AutoId={autoId}：{findText}");

    private static int? FindIndexByAutoId(string findText, string autoId)
    {
        foreach (var raw in findText.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("[", StringComparison.Ordinal)) continue;
            if (!line.Contains($" AutoId={autoId} patterns=", StringComparison.Ordinal)) continue;
            var match = Regex.Match(line, @"^\[(\d+)\]");
            if (match.Success) return int.Parse(match.Groups[1].Value);
        }
        return null;
    }

    // ===== 前台/光标强断言（沿用 DebugUiToolsTests 的静默基线口径） =====

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out WindowRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left, Top, Right, Bottom;
        public readonly bool Contains(int x, int y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    private readonly record struct InputSnapshot(Point Cursor, IntPtr Foreground);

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

    /// <summary>
    /// 目标应用不得被本路径带到前台、光标不得落入目标窗口。共享交互桌面上的外部活动（用户移动鼠标/切换窗口）
    /// 不应让测试误报：只有「目标窗口成为前台」或「光标落入目标窗口」才判失败，其余变化 Skip。
    /// </summary>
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
            + $"前台 {before.Foreground} → {after.Foreground}（targetHwnd={hwnd}）。运行时 Agent 路径不得移动光标或切换前台。");

        Assert.Skip($"{action} 期间检测到外部桌面活动（目标窗口未获前台、光标未落入目标窗口）；跳过零打扰断言。");
    }
}
