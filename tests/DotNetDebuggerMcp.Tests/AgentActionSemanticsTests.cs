using System.Diagnostics;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 控件语义、路由事件与输入序列的边界回归。
/// 属性状态降级只以「对象操作」出现，focus/windowstate 不得伪装成成功或作用到无关窗口。
/// 直接经 AgentClient 调用目标进程内 Agent，避免宿主参数层吞掉动作边界。
/// 与其它 ui_* 用例串行，避免并发操作前台/焦点。
/// </summary>
[Collection("UiTools")]
public sealed class AgentActionSemanticsTests
{
    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task Invoke_DoesNotFallBackToCommandOrPointer(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            // 无 peer 的自定义 Border：invoke 不得回退到合成指针事件。
            var probe = await FindNodeAsync(instance, "probeControl");
            var error = await ExpectActionErrorAsync(instance, Request(probe.Id, "invoke"));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
            Assert.Contains("invoke", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("探针:0", (await GetValueAsync(instance, (await FindNodeAsync(instance, "probeRead")).Id)).Value);

            // 只暴露 ICommand 的控件：invoke 不得把命令当替代语义执行。
            var commandOnly = await FindNodeAsync(instance, "invokeCommandOnly");
            error = await ExpectActionErrorAsync(instance, Request(commandOnly.Id, "invoke"));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
            Assert.Equal("独有命令:0",
                (await GetValueAsync(instance, (await FindNodeAsync(instance, "invokeCommandRead")).Id)).Value);
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task RaiseClick_DispatchesClickWithoutExecutingCommand(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            var submit = await FindNodeAsync(instance, "submitButton");
            var result = await ActionAsync(instance, Request(submit.Id, "raise-click"));
            Assert.Equal(AgentOutcome.Dispatched, result.Outcome);
            Assert.Contains("Click", result.Mechanism, StringComparison.OrdinalIgnoreCase);
            await WaitValueAsync(instance, (await FindNodeAsync(instance, "submitRead")).Id, "提交读到:");

            // Button 同时带 Command：raise-click 只派发 Click 事件，不得代替 command 执行命令。
            var commandButton = await FindNodeAsync(instance, "commandButton");
            result = await ActionAsync(instance, Request(commandButton.Id, "raise-click"));
            Assert.Equal(AgentOutcome.Dispatched, result.Outcome);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Equal("命令:0",
                (await GetValueAsync(instance, (await FindNodeAsync(instance, "commandRead")).Id)).Value);

            var text = await FindNodeAsync(instance, "vmName");
            var error = await ExpectActionErrorAsync(instance, Request(text.Id, "raise-click"));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task PointerEvents_CannotStartAnInputSequenceEvenWithFocusAuthorization(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var probe = await FindNodeAsync(instance, "probeControl");
            var probeRead = await FindNodeAsync(instance, "probeRead");

            var error = await ExpectActionErrorAsync(instance, Request(probe.Id, "pointer-events", allowForegroundChange: true));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
            Assert.Equal("探针:0", (await GetValueAsync(instance, probeRead.Id)).Value);
        }
        finally
        {
            Kill(app);
        }
    }

    [Fact]
    public async Task AvaloniaTreeAndDisplayNameExposeTheObservedText()
    {
        using var app = Launch(ExeOf("avalonia"));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var password = await FindNodeAsync(instance, "password");
            Assert.Equal("secret-value", password.Text);
            var name = await AgentClient.InvokeAsync<AgentGetResult>(instance, AgentProtocol.MethodGet,
                new AgentGetRequest(password.Id, "name"), 5, TestContext.Current.CancellationToken);
            Assert.Equal("secret-value", name.Value);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task WindowState_DoesNotSubstituteUnrelatedMainWindow(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var openPopup = await FindNodeAsync(instance, "openPopupButton");
            await ActionAsync(instance, Request(openPopup.Id, "invoke"));

            var popupButton = await FindNodeAsync(instance, "popupActionButton", allRoots: true, timeoutSeconds: 20);
            var stateRead = await FindNodeAsync(instance, "windowStateRead");
            var before = (await GetValueAsync(instance, stateRead.Id)).Value;
            try
            {
                var error = await ExpectActionErrorAsync(instance,
                    Request(popupButton.Id, "windowstate", windowState: "minimized", allowForegroundChange: true));
                Assert.Equal(AgentOutcome.Rejected, error.Outcome);
                Assert.Contains("窗口", error.Message, StringComparison.Ordinal);

                await Task.Delay(500, TestContext.Current.CancellationToken);
                Assert.Equal(before, (await GetValueAsync(instance, stateRead.Id)).Value);
            }
            finally
            {
                // 旧实现会最小化主窗口；确保失败路径也把测试夹具还原。
                await ActionAsync(instance,
                    Request(openPopup.TopLevelId, "windowstate", windowState: "normal", allowForegroundChange: true));
            }
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task Scroll_DoesNotStealNonTemplateChildOrParentViewer(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var container = await FindNodeAsync(instance, "scrollAmbiguous");
            var scrollRead = await FindNodeAsync(instance, "scrollRead");
            var before = (await GetValueAsync(instance, scrollRead.Id)).Value;

            // 容器内的两个 ScrollViewer 不是该容器的模板内建视图：不得任选一个滚动。
            var error = await ExpectActionErrorAsync(instance,
                Request(container.Id, "scroll", direction: "down", lines: 1));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
            Assert.Contains("不会改用其它子/父视图", error.Message, StringComparison.Ordinal);

            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Equal(before, (await GetValueAsync(instance, scrollRead.Id)).Value);
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task StateVerbs_WithoutPeer_AreUnsupported(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);

            var toggle = await FindNodeAsync(instance, "peerlessToggle");
            var error = await ExpectActionErrorAsync(instance, Request(toggle.Id, "toggle"));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);

            var item = await FindNodeAsync(instance, "peerlessItem");
            error = await ExpectActionErrorAsync(instance, Request(item.Id, "select"));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);

            var expander = await FindNodeAsync(instance, "peerlessExpander");
            error = await ExpectActionErrorAsync(instance, Request(expander.Id, "expand"));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
            error = await ExpectActionErrorAsync(instance, Request(expander.Id, "collapse"));
            Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task Get_UnsupportedStateReadsAreExplicit(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var probe = await FindNodeAsync(instance, "probeControl");
            foreach (var what in new[] { "toggle", "selected", "expandstate", "rangevalue" })
            {
                var error = await ExpectGetErrorAsync(instance, probe.Id, what);
                Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
                Assert.Contains(what, error.Message, StringComparison.OrdinalIgnoreCase);
            }

            // 支持的状态读取仍返回值；空文本是合法值，不能被当作“不支持”。
            var check = await FindNodeAsync(instance, "enabledBox");
            Assert.Equal("False", (await GetAsync(instance, check.Id, "toggle")).Value);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            Assert.Equal("", (await GetAsync(instance, nameBox.Id, "value")).Value);
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task Input_IsAnObjectWriteWithoutKeyboardOrFocusSimulation(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            Assert.False(nameBox.IsFocused);

            var result = await InputAsync(instance, nameBox.Id, "agent-object-write");
            Assert.Contains("对象属性写入", result.Message, StringComparison.Ordinal);
            Assert.Contains("不模拟键盘", result.Message, StringComparison.Ordinal);

            var after = await FindNodeAsync(instance, "nameBox");
            Assert.False(after.IsFocused);
            await WaitValueAsync(instance, (await FindNodeAsync(instance, "vmName")).Id, "agent-object-write");
        }
        finally
        {
            Kill(app);
        }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task Focus_NonFocusableTargetIsRejectedInsteadOfReportingSuccess(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var text = await FindNodeAsync(instance, "vmName");

            var error = await ExpectActionErrorAsync(instance,
                Request(text.Id, "focus", allowForegroundChange: true));
            Assert.Equal(AgentOutcome.Rejected, error.Outcome);
            Assert.Contains("拒绝获得焦点", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Kill(app);
        }
    }

    // ===== 帮助方法 =====

    private static string ExeOf(string framework) => framework == "wpf"
        ? RuntimeAgentTests.WpfSampleExe
        : RuntimeAgentTests.AvaloniaSampleExe;


    private static AgentActionRequest Request(
        int nodeId, string verb, string? direction = null, int lines = 0, string? windowState = null,
        string? commandName = null, bool allowForegroundChange = false)
        => new(nodeId, verb, direction, lines, windowState, commandName, allowForegroundChange);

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

    private static async Task<AgentFindResult> FindAsync(
        AgentInstance instance, string? automationId, bool allRoots = false)
    {
        var request = new AgentFindRequest(
            Title: null, Text: null, Type: null, AutomationId: automationId,
            Limit: 500, Depth: 0, ScopeNodeId: null, Tree: AgentTreeKind.Visual, AllRoots: allRoots);
        return await AgentClient.InvokeAsync<AgentFindResult>(
            instance, AgentProtocol.MethodFind, request, 10, TestContext.Current.CancellationToken);
    }

    private static async Task<AgentNode> FindNodeAsync(
        AgentInstance instance, string automationId, bool allRoots = false, int timeoutSeconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        AgentFindResult? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await FindAsync(instance, automationId, allRoots);
            var node = last.Nodes.FirstOrDefault(n =>
                string.Equals(n.AutomationId, automationId, StringComparison.OrdinalIgnoreCase));
            if (node is not null) return node;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"未找到 AutoId={automationId}（allRoots={allRoots}）。最近 total={last?.Total}。");
        throw new InvalidOperationException();
    }

    private static async Task<AgentActionResult> ActionAsync(AgentInstance instance, AgentActionRequest request)
        => await AgentClient.InvokeAsync<AgentActionResult>(
            instance, AgentProtocol.MethodAction, request, 10, TestContext.Current.CancellationToken);

    private static async Task<AgentCallException> ExpectActionErrorAsync(
        AgentInstance instance, AgentActionRequest request)
    {
        try
        {
            var result = await ActionAsync(instance, request);
            Assert.Fail($"预期动作被拒绝，但实际成功：outcome={result.Outcome} mechanism={result.Mechanism} message={result.Message}");
        }
        catch (AgentCallException ex)
        {
            return ex;
        }
        throw new InvalidOperationException();
    }

    private static async Task<AgentGetResult> GetValueAsync(AgentInstance instance, int nodeId)
        => await GetAsync(instance, nodeId, "value");

    private static async Task<AgentGetResult> GetAsync(AgentInstance instance, int nodeId, string what)
        => await AgentClient.InvokeAsync<AgentGetResult>(
            instance, AgentProtocol.MethodGet, new AgentGetRequest(nodeId, what), 10,
            TestContext.Current.CancellationToken);

    private static async Task<AgentCallException> ExpectGetErrorAsync(
        AgentInstance instance, int nodeId, string what)
    {
        try
        {
            var result = await GetAsync(instance, nodeId, what);
            Assert.Fail($"预期 ui_get what={what} 被拒绝，但实际成功：{result.Value}");
        }
        catch (AgentCallException ex)
        {
            return ex;
        }
        throw new InvalidOperationException();
    }

    private static async Task<AgentInputResult> InputAsync(AgentInstance instance, int nodeId, string value)
        => await AgentClient.InvokeAsync<AgentInputResult>(
            instance, AgentProtocol.MethodInput, new AgentInputRequest(nodeId, value, true), 10,
            TestContext.Current.CancellationToken);

    private static async Task WaitValueAsync(AgentInstance instance, int nodeId, string expected, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = (await GetValueAsync(instance, nodeId)).Value;
            if (last.Contains(expected, StringComparison.Ordinal)) return;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"节点 {nodeId} 在 {seconds}s 内未变为「{expected}」。最近：{last}");
    }
}
