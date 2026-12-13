using ModelContextProtocol.Client;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// ui_find/ui_action/ui_input/ui_get/ui_wait 端到端：真实启动已接入运行时 Agent 的 WPF 夹具
/// （tests/TestData/WpfBindingSample），经 MCP 文本契约验证。
/// <para>本类只保留 RuntimeAgentTests 尚未覆盖的 Agent 路径细节：scope/depth、同节点文本迁移、
/// commit=false 与默认提交的对照、通用只读属性、显式切换、参数错误与超时提示。不抢焦点、不重试有副作用动作。</para>
/// </summary>
[Collection("UiTools")]
public sealed class DebugUiToolsTests
{
    private static string WpfBindingSampleExe => Path.Combine(
        Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!, "WpfBindingSample", "WpfBindingSample.exe");

    [Fact]
    public async Task PropertyWatchRejectsATimeoutThatLeavesNoTimeForTheResult()
    {
        var result = await DotNetDebuggerMcp.Tools.Debugger.UiTools.UiPropertyWatch(
            node: $"{Guid.NewGuid():N}:1", property: "Text", durationMilliseconds: 2000, timeoutSeconds: 2,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("结果: Rejected", result);
        Assert.Contains("预留退订与响应时间", result);
    }

    [Fact]
    public async Task UiFind_ReportsAgentPatterns_AndAcceptTimeoutSeconds()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            // timeoutSeconds 端到端贯通：显式给 2s 仍应成功（Agent 快速路径）。
            var find = await WaitFindAsync(mcp, app.Id, "nameBox", new() { ["timeoutSeconds"] = 2 });
            Assert.Contains("UI 控件清单", find);
            Assert.Matches(@"帧: frameId=\d+", find);
            Assert.Contains("patterns=", find);

            // 能力清单来自 AutomationPeer：普通 Button 为 invoke，带 ICommand 的按钮多出 command。
            var submit = RowByAutoId(find, "submitButton");
            Assert.Contains("patterns=invoke", submit);
            Assert.Contains("AutoName=", submit);
            var command = RowByAutoId(find, "commandButton");
            Assert.Contains("command", command);
            Assert.Contains("invoke", command);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiFind_ScopeAndDepth_NarrowTheSubtree()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            var full = await WaitFindAsync(mcp, pid, "nameBox", new() { ["limit"] = 300 });
            var fullCount = CountOf(full);

            var depth1 = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["depth"] = 1, ["limit"] = 300 });
            var depth1Count = CountOf(depth1);
            Assert.True(depth1Count > 0, $"depth=1 应至少含窗口直接子级：{depth1}");
            Assert.True(depth1Count < fullCount, $"depth=1({depth1Count}) 应少于全树({fullCount})");

            // scope 以「上一次 ui_find」中的节点为根：先取容器快照，再限定到它的子树。
            var panels = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["type"] = "StackPanel", ["limit"] = 50 });
            var panelIndex = FirstIndex(panels);
            Assert.True(panelIndex >= 0, $"未找到 StackPanel 快照：{panels}");

            var scoped = await Call(mcp, "ui_find", new() { ["process"] = pid.ToString(), ["scope"] = panelIndex, ["limit"] = 300 });
            var scopedCount = CountOf(scoped);
            Assert.True(scopedCount > 0, $"scope={panelIndex} 子树不应为空：{scoped}");
            Assert.True(scopedCount < fullCount, $"scope 子树({scopedCount}) 应少于全树({fullCount})");
            Assert.Contains("AutoId=nameBox", scoped);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiActionToggle_CheckBox_TogglesAndReadsBack()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            var find = await WaitFindAsync(mcp, pid, "enabledBox");
            var index = IndexByAutoId(find, "enabledBox");

            var toggle = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = index, ["frameId"] = FrameOf(find), ["verb"] = "toggle",
            });
            Assert.Contains("IToggleProvider", toggle);
            Assert.Contains("结果: Dispatched", toggle);

            var read = await Call(mcp, "ui_get", new()
            {
                ["process"] = pid.ToString(), ["index"] = index, ["frameId"] = FrameOf(find), ["what"] = "toggle",
            });
            Assert.Contains("what=toggle → True", read);

            // 控件勾选后应驱动同节点下游文本更新。
            var changed = await Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["text"] = "勾选:True", ["timeoutSeconds"] = 15,
            });
            Assert.Contains("出现", changed);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiActionScroll_ScrollViewer_ChangesOffset()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            var find = await WaitFindAsync(mcp, pid, "scrollRead");

            // 夹具刻意放了两个同名容器（ScrollA/ScrollB）：必须用 index+frameId 精确选择，不能按 name 猜。
            var scrollFind = await Call(mcp, "ui_find", new()
            {
                ["process"] = pid.ToString(), ["type"] = "ScrollViewer", ["limit"] = 50,
            });
            var index = IndexByName(scrollFind, "ScrollA");
            var frame = FrameOf(scrollFind);

            var scroll = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = index, ["frameId"] = frame,
                ["verb"] = "scroll", ["direction"] = "down", ["lines"] = 5,
            });
            Assert.Contains("结果: Dispatched", scroll);

            var readFind = await Call(mcp, "ui_find", new()
            {
                ["process"] = pid.ToString(), ["text"] = "scrollRead", ["limit"] = 50,
            });
            await WaitScrollOffsetAsync(mcp, pid, IndexByAutoId(readFind, "scrollRead"), FrameOf(readFind));
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiWait_SameNodeTextChange_ObservesTransition()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            var find = await WaitFindAsync(mcp, pid, "commandRead");
            var index = IndexByAutoId(find, "commandButton");
            var frame = FrameOf(find);

            // ui_wait 先以 commandRead 的真实文本建立基线并固定节点 Id，随后派发命令；
            // 验证的是同一节点 0→1，而不是「1 已存在」，节点重建不冒用。
            var waitTask = Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["condition"] = "changed",
                ["automationId"] = "commandRead", ["property"] = "Text", ["timeoutSeconds"] = 20,
            });
            await Task.Delay(800, TestContext.Current.CancellationToken);

            var command = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = index, ["frameId"] = frame, ["verb"] = "command",
            });
            Assert.Contains("阶段: ExecuteReturned", command);

            var wait = await waitTask;
            Assert.Contains("已变化", wait);
            Assert.Contains("命令:0", wait);
            Assert.Contains("命令:1", wait);

            var read = await Call(mcp, "ui_get", new()
            {
                ["process"] = pid.ToString(), ["index"] = IndexByAutoId(find, "commandRead"), ["frameId"] = frame, ["what"] = "value",
            });
            Assert.Contains("命令:1", read);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiWait_AbsentAndEquals_SatisfiedWithCompleteScanEvidence()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            await WaitFindAsync(mcp, pid, "nameBox");

            // 从未存在的节点：完整扫描零命中 → 立即满足「消失」（不靠超时兜底）。
            var absent = await Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["condition"] = "absent",
                ["automationId"] = "never-" + Guid.NewGuid().ToString("N"), ["timeoutSeconds"] = 10,
            });
            Assert.Contains("状态: 满足", absent);
            Assert.Contains("消失", absent);

            // equals：TextBox.Text 白名单标量，写入后按 JSON 字符串精确等于。
            var input = await Call(mcp, "ui_input", new()
            {
                ["process"] = pid.ToString(), ["name"] = "nameBox", ["value"] = "equals-target",
            });
            Assert.Contains("提交绑定", input);
            var equals = await Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["condition"] = "equals",
                ["automationId"] = "nameBox", ["property"] = "Text", ["value"] = "equals-target",
                ["timeoutSeconds"] = 10,
            });
            Assert.Contains("状态: 满足", equals);
            Assert.Contains("equals-target", equals);

            // equals：ToggleButton.IsChecked 布尔标量（toggle 派发后读回 true，非字符串比较）。
            var find = await WaitFindAsync(mcp, pid, "enabledBox");
            var toggle = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["index"] = IndexByAutoId(find, "enabledBox"),
                ["frameId"] = FrameOf(find), ["verb"] = "toggle",
            });
            Assert.Contains("结果: Dispatched", toggle);
            var checkedWait = await Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["condition"] = "equals",
                ["automationId"] = "enabledBox", ["property"] = "IsChecked", ["value"] = true,
                ["timeoutSeconds"] = 10,
            });
            Assert.Contains("状态: 满足", checkedWait);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiWait_ConflictingArguments_RejectedBeforePolling()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            await WaitFindAsync(mcp, pid, "nameBox");

            // present（默认）+ property：参数组合冲突，在轮询前拒绝。
            var conflict = await Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["automationId"] = "nameBox", ["property"] = "Text",
            });
            Assert.Contains("冲突", conflict);
            Assert.Contains("结果: Rejected", conflict);

            var badProperty = await Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["condition"] = "equals",
                ["automationId"] = "nameBox", ["property"] = "Password", ["value"] = "x",
            });
            Assert.Contains("property 无效", badProperty);
            Assert.Contains("结果: Rejected", badProperty);

            var changedWithValue = await Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["condition"] = "changed",
                ["automationId"] = "commandRead", ["property"] = "Text", ["value"] = "x",
            });
            Assert.Contains("不需要 value", changedWithValue);
            Assert.Contains("结果: Rejected", changedWithValue);

            var noLocator = await Call(mcp, "ui_wait", new() { ["process"] = pid.ToString() });
            Assert.Contains("定位字段", noLocator);
            Assert.Contains("结果: Rejected", noLocator);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiInput_CommitFalseDoesNotSubmitBinding_DefaultCommitDoes()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            await WaitFindAsync(mcp, pid, "nameBox");

            // commit=false：只改目标属性；WPF 默认 LostFocus 绑定不应让 ViewModel 收到新值。
            var noCommit = await Call(mcp, "ui_input", new()
            {
                ["process"] = pid.ToString(), ["name"] = "nameBox", ["value"] = "未提交-1", ["commit"] = false,
            });
            Assert.Contains("仅目标属性", noCommit);
            Assert.Contains("未提交-1", (await Call(mcp, "ui_get", new()
            {
                ["process"] = pid.ToString(), ["name"] = "nameBox", ["what"] = "value",
            })));
            Assert.DoesNotContain("未提交-1", (await Call(mcp, "ui_get", new()
            {
                ["process"] = pid.ToString(), ["name"] = "vmName", ["what"] = "value",
            })));

            // 默认 commit=true：主动请求提交绑定，不依赖失焦。
            var committed = await Call(mcp, "ui_input", new()
            {
                ["process"] = pid.ToString(), ["name"] = "nameBox", ["value"] = "已提交-2",
            });
            Assert.Contains("提交绑定", committed);
            await WaitValueAsync(mcp, pid, "vmName", "已提交-2");
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiGet_GenericProperties_ReturnValues()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            var find = await WaitFindAsync(mcp, pid, "nameBox");
            var nameBox = IndexByAutoId(find, "nameBox");
            var submit = IndexByAutoId(find, "submitButton");
            var vmName = IndexByAutoId(find, "vmName");
            var frame = FrameOf(find);

            var name = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = submit, ["frameId"] = frame, ["what"] = "name" });
            Assert.Contains("what=name → 提交", name);

            var enabled = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = submit, ["frameId"] = frame, ["what"] = "enabled" });
            Assert.Contains("what=enabled → True", enabled);

            var offscreen = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = submit, ["frameId"] = frame, ["what"] = "offscreen" });
            Assert.Contains("what=offscreen → False", offscreen);

            var rect = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = submit, ["frameId"] = frame, ["what"] = "rect" });
            Assert.Matches(@"what=rect → -?\d+(\.\d+)?,-?\d+(\.\d+)?", rect);

            var help = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = submit, ["frameId"] = frame, ["what"] = "helptext" });
            Assert.Contains("what=helptext →", help);

            var binding = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = nameBox, ["frameId"] = frame, ["what"] = "binding" });
            Assert.Contains("path=Name", binding);
            Assert.Contains("status=Active", binding);

            var vmValue = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["index"] = vmName, ["frameId"] = frame, ["what"] = "value" });
            Assert.Contains("ViewModel:", vmValue);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task UiTools_InvalidArgsAndMissingTargets_ReturnChineseHints()
    {
        Assert.True(File.Exists(WpfBindingSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        await using var mcp = await DebugMcpToolsTests.ConnectAsync();
        using var app = Launch(WpfBindingSampleExe);
        try
        {
            var pid = app.Id;
            await WaitFindAsync(mcp, pid, "nameBox");

            var badVerb = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["name"] = "submitButton", ["verb"] = "hover" });
            Assert.Contains("verb=hover", badVerb);
            Assert.Contains("结果: Unsupported", badVerb);

            foreach (var verb in new[] { "rightclick", "doubleclick" })
            {
                var noEntry = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["name"] = "submitButton", ["verb"] = verb });
                Assert.Contains("不支持右键或双击", noEntry);
            }

            var badDirection = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["name"] = "nameBox", ["verb"] = "scroll", ["direction"] = "sideways",
            });
            Assert.Contains("direction 无效", badDirection);
            Assert.Contains("up / down", badDirection);

            var badState = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["verb"] = "windowstate", ["windowstate"] = "sideways", ["allowForegroundChange"] = true,
            });
            Assert.Contains("windowstate 无效", badState);

            var noPattern = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["name"] = "nameBox", ["verb"] = "toggle" });
            Assert.Contains("不支持 toggle", noPattern);

            // 未授权 focus：在真正操作前拒绝，不改变焦点。
            var deniedFocus = await Call(mcp, "ui_action", new() { ["process"] = pid.ToString(), ["name"] = "nameBox", ["verb"] = "focus" });
            Assert.Contains("默认禁止", deniedFocus);
            Assert.Contains("allowForegroundChange=true", deniedFocus);

            var missing = await Call(mcp, "ui_action", new()
            {
                ["process"] = pid.ToString(), ["name"] = "NoSuchControl_" + Guid.NewGuid().ToString("N"), ["verb"] = "invoke",
            });
            Assert.Contains("未找到匹配", missing);

            var badWhat = await Call(mcp, "ui_get", new() { ["process"] = pid.ToString(), ["name"] = "submitButton", ["what"] = "mystery" });
            Assert.Contains("what 无效", badWhat);

            var wait = await Call(mcp, "ui_wait", new()
            {
                ["process"] = pid.ToString(), ["text"] = "绝不出现的文本_" + Guid.NewGuid().ToString("N"), ["timeoutSeconds"] = 2,
            });
            Assert.Contains("超时", wait);

            var noAgent = await Call(mcp, "ui_find", new() { ["process"] = "NoSuchAgent_" + Guid.NewGuid().ToString("N") });
            Assert.Contains("未发现可用 Agent", noAgent);
            Assert.Contains("NotExecuted", noAgent);
        }
        finally
        {
            Kill(app);
        }
    }

    // ===== MCP / 快照辅助 =====

    private static async Task<string> Call(McpClient mcp, string tool, Dictionary<string, object?> args)
    {
        var result = await DebugMcpToolsTests.CallAsync(mcp, tool, args);
        var text = TextOf(result);
        Assert.True(result.IsError != true, $"工具 {tool} 返回错误：{text}");
        return text;
    }

    private static string TextOf(ModelContextProtocol.Protocol.CallToolResult result)
        => string.Join("\n", result.Content.Select(c => c is ModelContextProtocol.Protocol.TextContentBlock t ? t.Text : c.GetType().Name));

    /// <summary>反复 ui_find 直到目标 AutoId 出现（Agent 发现文件/窗口就绪是异步的）。</summary>
    private static async Task<string> WaitFindAsync(
        McpClient mcp, int pid, string autoId, Dictionary<string, object?>? extra = null, int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var last = "";
        while (DateTime.UtcNow < deadline)
        {
            var args = new Dictionary<string, object?> { ["process"] = pid.ToString(), ["limit"] = 300 };
            foreach (var (key, value) in extra ?? new Dictionary<string, object?>()) args[key] = value;
            last = TextOf(await DebugMcpToolsTests.CallAsync(mcp, "ui_find", args));
            if (last.Contains($"AutoId={autoId}", StringComparison.Ordinal)) return last;
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"运行时 Agent（pid={pid}）在 {timeoutSeconds}s 内未就绪或未找到 AutoId={autoId}。最近 ui_find：{last}");
        return last;
    }

    private static async Task WaitValueAsync(McpClient mcp, int pid, string name, string expected, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = TextOf(await DebugMcpToolsTests.CallAsync(mcp, "ui_get",
                new Dictionary<string, object?> { ["process"] = pid.ToString(), ["name"] = name, ["what"] = "value" }));
            if (last.Contains(expected, StringComparison.Ordinal)) return;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"ui_get name={name} 在 {seconds}s 内未变为「{expected}」。最近：{last}");
    }

    /// <summary>等 ScrollViewer 的滚动副作用落到 ScrollRead 文本（滚动事件可能异步触发）。</summary>
    private static async Task WaitScrollOffsetAsync(McpClient mcp, int pid, int index, int frameId, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = TextOf(await DebugMcpToolsTests.CallAsync(mcp, "ui_get",
                new Dictionary<string, object?> { ["process"] = pid.ToString(), ["index"] = index, ["frameId"] = frameId, ["what"] = "value" }));
            var match = Regex.Match(last, @"滚动:(\d+)");
            if (match.Success && int.Parse(match.Groups[1].Value) > 0) return;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"scrollRead 在 {seconds}s 内未反映滚动偏移。最近：{last}");
    }

    private static int FrameOf(string findText)
    {
        var match = Regex.Match(findText, @"frameId=(\d+)");
        Assert.True(match.Success, $"ui_find 结果缺少 frameId：{findText}");
        return int.Parse(match.Groups[1].Value);
    }

    private static int CountOf(string findText)
    {
        var match = Regex.Match(findText, @"共 (\d+) 个控件");
        Assert.True(match.Success, $"ui_find 头部缺少控件总数：{findText}");
        return int.Parse(match.Groups[1].Value);
    }

    private static int FirstIndex(string findText)
    {
        foreach (var raw in findText.Split('\n'))
        {
            var match = Regex.Match(raw.TrimEnd('\r'), @"^\[(\d+)\]");
            if (match.Success) return int.Parse(match.Groups[1].Value);
        }
        return -1;
    }

    private static string RowByAutoId(string findText, string autoId)
    {
        foreach (var raw in findText.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("[", StringComparison.Ordinal) && line.Contains($"AutoId={autoId}", StringComparison.Ordinal))
                return line;
        }
        throw new Xunit.Sdk.XunitException($"ui_find 结果未找到 AutoId={autoId}：{findText}");
    }

    private static int IndexByAutoId(string findText, string autoId)
    {
        var match = Regex.Match(RowByAutoId(findText, autoId), @"^\[(\d+)\]");
        Assert.True(match.Success, $"行首未找到 [index]：{RowByAutoId(findText, autoId)}");
        return int.Parse(match.Groups[1].Value);
    }

    private static int IndexByName(string findText, string name)
    {
        foreach (var raw in findText.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("[", StringComparison.Ordinal) || !line.Contains($"Name={name} ", StringComparison.Ordinal)) continue;
            var match = Regex.Match(line, @"^\[(\d+)\]");
            if (match.Success) return int.Parse(match.Groups[1].Value);
        }
        throw new Xunit.Sdk.XunitException($"ui_find 结果未找到 Name={name}：{findText}");
    }

    // ===== 启动/清理 =====

    private static readonly ConcurrentDictionary<int, (string Directory, string Name)> Launches = new();

    /// <summary>
    /// 复制夹具到临时目录并以唯一 exe 名启动：其它测试套件会按进程名 WpfBindingSample 杀共享夹具，
    /// 唯一副本可并行运行且不互相干扰（夹具源码不变）。Agent 按 pid 发现，进程名不影响断言。
    /// </summary>
    private static Process Launch(string exe)
    {
        var sourceDir = Path.GetDirectoryName(exe)!;
        var tempRoot = Path.Combine(Path.GetTempPath(), "dtdmcp-ui-migration");
        var dir = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dir, Path.GetRelativePath(sourceDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        var name = "WpfSample_" + Guid.NewGuid().ToString("N")[..8];
        var uniqueExe = Path.Combine(dir, name + ".exe");
        File.Copy(exe, uniqueExe);

        var process = Process.Start(new ProcessStartInfo(uniqueExe)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        Launches[process.Id] = (dir, name);
        return process;
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* 已退出忽略 */ }
        if (!Launches.TryRemove(process.Id, out var launched)) return;

        foreach (var leftover in Process.GetProcessesByName(launched.Name))
        {
            try { if (!leftover.HasExited) leftover.Kill(entireProcessTree: true); } catch { /* 权限/已退出忽略 */ }
        }
        // Kill 异步：等进程退出后再删临时副本，避免文件占用导致残留。
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && Process.GetProcessesByName(launched.Name).Length > 0)
            Thread.Sleep(50);
        try { Directory.Delete(launched.Directory, recursive: true); } catch { /* 句柄未释放则留给系统清理 */ }
    }
}

/// <summary>UiTools 集合定义：真实 UI/单进程目标，串行执行（不与其他集合并行共享 UI 进程/Agent 管道）。</summary>
[CollectionDefinition("UiTools", DisableParallelization = true)]
public sealed class UiToolsCollection
{
}
