using DotNetDebuggerMcp.Tools.Debugger;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

public sealed class AgentOnlyUiTests
{
    [Theory]
    [InlineData("find")]
    [InlineData("get")]
    [InlineData("action")]
    [InlineData("input")]
    [InlineData("wait")]
    [InlineData("instances")]
    public async Task UiWithoutDiscoveryEvidenceReportsUnknownInjectionAndDoesNotExecute(string operation)
    {
        var target = $"missing-agent-{Guid.NewGuid():N}";
        var ct = TestContext.Current.CancellationToken;
        var result = await (operation switch
        {
            "find" => UiTools.UiFind(process: target, timeoutSeconds: 1, cancellationToken: ct),
            "get" => UiTools.UiGet(process: target, what: "value", name: "Input", timeoutSeconds: 1, cancellationToken: ct),
            "action" => UiTools.UiAction(process: target, verb: "invoke", name: "Save", timeoutSeconds: 1, cancellationToken: ct),
            "input" => UiTools.UiInput(process: target, name: "Input", value: "test", timeoutSeconds: 1, cancellationToken: ct),
            "wait" => UiTools.UiWait(process: target, text: "Saved", timeoutSeconds: 1, cancellationToken: ct),
            _ => UiTools.UiInstances(process: target, cancellationToken: ct),
        }).WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.Contains("ui_instances", result);
        Assert.Contains("结果: NotExecuted", result);
        if (operation != "instances")
        {
            Assert.Contains("未发现可用 Agent，无法确认是否已注入", result);
            Assert.Contains("UseSharpSightAgent()", result);
            Assert.Contains("ui_launch", result);
            Assert.Contains("仅在新进程启动时", result);
        }
    }
}
