using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class AgentCommandTicketsTests
{
    [Fact]
    public void 票据在一分钟边界失效()
    {
        var clock = new ManualClock();
        var tickets = new AgentCommandTickets(Guid.NewGuid().ToString("N"), clock);
        var command = new object();
        var request = new AgentCommandInspectRequest(Reference: "command-reference", ParameterMode: "null");
        var available = tickets.Prepare(request, null, command, null, null, null, null, "null");
        var expiring = tickets.Prepare(request, null, command, null, null, null, null, "null");
        Assert.NotNull(available);
        Assert.NotNull(expiring);

        clock.Now += TimeSpan.FromSeconds(59);
        Assert.NotNull(tickets.Take(available));

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.Null(tickets.Take(expiring));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
