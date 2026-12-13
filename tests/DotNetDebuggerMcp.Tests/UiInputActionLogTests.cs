using DotNetDebugger.Session;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

[Collection("UiTools")]
public sealed class UiInputActionLogTests
{
    [Fact]
    public async Task 日志记录实际写入值而不替换为脱敏占位符()
    {
        var target = new RecordingTarget();
        await using var server = await StartAgent(target);

        var text = await UiTools.UiInput(
            name: "nameBox", value: "plain-业务值-42", instance: server.Instance.InstanceId,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("结果: Completed", text, StringComparison.Ordinal);
        Assert.Equal("plain-业务值-42", target.Written);
        var entry = LastAction("ui_input");
        Assert.Contains("value=plain-业务值-42", entry.ArgsSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("redacted", entry.ArgsSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task 日志把空字符串写成可区分的清空事实()
    {
        var target = new RecordingTarget();
        await using var server = await StartAgent(target);

        await UiTools.UiInput(
            name: "nameBox", value: "", instance: server.Instance.InstanceId,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("", target.Written);
        var entry = LastAction("ui_input");
        Assert.Contains("value=<空字符串>", entry.ArgsSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 超长写入值在日志中有界截断并标出原长度()
    {
        var target = new RecordingTarget();
        await using var server = await StartAgent(target);
        var value = new string('x', 400);

        await UiTools.UiInput(
            name: "nameBox", value: value, instance: server.Instance.InstanceId,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(value, target.Written);
        var entry = LastAction("ui_input");
        Assert.Contains("共 400 字符", entry.ArgsSummary, StringComparison.Ordinal);
        Assert.True(entry.ArgsSummary.Length < 400, $"日志应保留有界预览，实际 {entry.ArgsSummary.Length} 字符。");
    }

    private static Task<AgentServer> StartAgent(RecordingTarget target)
        => AgentServer.StartAsync(target, new AgentServerOptions
        {
            PipeName = "mcp-input-log-" + Guid.NewGuid().ToString("N"),
        }, TestContext.Current.CancellationToken);

    private static AgentAction LastAction(string tool)
    {
        var entries = DebugSessionService.Manager.Actions.Snapshot()
            .Where(a => a.Tool == tool).ToList();
        Assert.NotEmpty(entries);
        return entries[^1];
    }

    private sealed class RecordingTarget : IAgentTarget
    {
        public string? Written { get; private set; }

        public AgentCapabilities Capabilities { get; } = new("InputLogFixture", "1.0", "1.0", []);
        public string? MainWindowTitle => null;

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFindResult Find(AgentFindRequest request) => new(
            WindowNodeId: 1, WindowTitle: null, Total: 1, Truncated: false,
            Nodes: [new AgentNode(2, "TextBox", "System.Windows.Controls.TextBox", "nameBox", null,
                "nameBox", null, true, true, false, false, null, "value", null, null)]);

        public AgentInputResult Input(AgentInputRequest request)
        {
            Written = request.Value;
            return new AgentInputResult("已写入 Text（探针）。", true, "Name", null, AgentOutcome.Completed);
        }

        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }
}
