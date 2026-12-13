using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 绑定更新（binding-update）失败沿用应用异常统一口径：业务异常带类型与框架消息，
/// 与命令执行等其他 Agent 通道一致；消息读取仍受 <see cref="AgentExceptionText"/> 的
/// 显式 Getter 边界约束（覆写 Message 的异常只报类型，见 AgentExceptionTextTests）。
/// </summary>
public sealed class BindingUpdateFailureIpcTests
{
    [Fact]
    public async Task 绑定更新失败消息包含异常类型与框架消息()
    {
        var target = new ThrowingTarget(new InvalidOperationException("converter failed"));
        await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
        {
            PipeName = "binding-update-" + Guid.NewGuid().ToString("N"),
        }, TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<AgentCallException>(() =>
            AgentClient.InvokeAsync<AgentBindingUpdateResult>(server.Instance, AgentProtocol.MethodBindingUpdate,
                new AgentBindingUpdateRequest(7, "Text", "source"), 5, TestContext.Current.CancellationToken));

        Assert.Equal(AgentOutcome.Failed, failure.Outcome);
        Assert.Contains(nameof(InvalidOperationException), failure.Message, StringComparison.Ordinal);
        Assert.Contains("converter failed", failure.Message, StringComparison.Ordinal);
    }

    private sealed class ThrowingTarget(Exception failure) : IAgentTarget
    {
        public AgentCapabilities Capabilities { get; } = new("BindingFixture", "1.0", "1.0",
            [AgentProtocol.MethodBindingUpdate]);
        public string? MainWindowTitle => null;

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentBindingUpdateResult UpdateBinding(AgentBindingUpdateRequest request) => throw failure;

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }
}
