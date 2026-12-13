using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Results;

internal sealed record AgentFailure(AgentOutcome Outcome, string? RequestId, AgentCallStage Stage)
{
    public static AgentFailure From(AgentException error)
        => error is AgentCallException call
            ? new(call.Outcome, call.RequestId, call.Stage)
            : new(error.Outcome, null, AgentCallStage.None);
}
