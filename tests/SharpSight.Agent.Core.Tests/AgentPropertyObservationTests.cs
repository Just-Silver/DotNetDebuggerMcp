using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class AgentPropertyObservationTests
{
    [Fact]
    public void RepeatedReleaseInvokesCleanupOnlyOnce()
    {
        var calls = 0;
        var observation = new AgentPropertyObservation(1, "Text", new AgentDiagnosticValue("Scalar", "String", "Alice"));
        observation.SetCleanup(() => calls++);

        Assert.True(observation.Release());
        Assert.True(observation.Release());
        Assert.Equal(1, calls);
    }

    [Fact]
    public void FailedReleaseKeepsOwnershipSoRetryCanFinishUnsubscription()
    {
        var calls = 0;
        var observation = new AgentPropertyObservation(1, "Text", new AgentDiagnosticValue("Scalar", "String", "Alice"));
        observation.SetCleanup(() =>
        {
            calls++;
            if (calls == 1) throw new InvalidOperationException("simulated unsubscribe failure");
        });

        // 退订异常不得丢失清理所有权：失败返回 false 且保留 cleanup，后续重试必须能真正完成退订。
        Assert.False(observation.Release());
        Assert.Equal(1, calls);
        Assert.True(observation.Release());
        Assert.Equal(2, calls);
        Assert.True(observation.Release());
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ReleaseWithoutRegisteredCleanupReportsSuccess()
    {
        var observation = new AgentPropertyObservation(1, "Text", new AgentDiagnosticValue("Scalar", "String", "Alice"));

        Assert.True(observation.Release());
    }
}
