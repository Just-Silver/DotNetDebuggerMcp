using DotNetDebugger.Session;
using DotNetDebuggerMcp.Results;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.RuntimeHistory;

internal static class RuntimeEvidence
{
    internal static RuntimeEvidenceHistory History { get; } = new(TimeProvider.System);

    public static void RecordClr<T>(ActiveDebugSession session, string kind, string? subject, T evidence)
        => History.Append(new("CLR", session.Session.SessionId, session.ProcessId, session.ApplicationName), kind, subject, evidence);

    public static void RecordWait<T>(AgentInstance agent, string? property, T evidence)
        => History.Append(new("Agent", agent.InstanceId, agent.Pid, agent.ProcessName),
            AgentProtocol.MethodWaitSample, property, evidence);

    public static void RecordAgent<T>(AgentInstance agent, string method, object request, T evidence)
    {
        var target = new RuntimeTarget("Agent", agent.InstanceId, agent.Pid, agent.ProcessName);
        var subject = SubjectOf(request);
        if (evidence is AgentRuntimeLogResult logs)
        {
            History.Append(target, method, subject, new
            {
                logs.State, logs.NextCursor, logs.CurrentCursor, logs.EvictedThrough, logs.EvictedRecords,
                logs.HistoryIncomplete, logs.HasMore, logs.Capacity, logs.RetainedRecords,
                logs.FirstRetainedUtc, logs.LastRetainedUtc,
                Records = logs.Records.Select(r => new
                {
                    r.Id, r.Cursor, r.Count, r.FirstOccurredUtc, r.LastOccurredUtc, r.Level, r.Category,
                    r.Source, r.EventId, r.Template, r.TemplateTruncated, r.Arguments
                }).ToArray()
            });
            return;
        }
        if (evidence is AgentCommandInspectResult command)
        {
            History.Append(target, method, subject, command with { Ticket = null });
            return;
        }

        if (method is AgentProtocol.MethodFind or AgentProtocol.MethodGet or AgentProtocol.MethodHitTest
            or AgentProtocol.MethodAction or AgentProtocol.MethodInput or AgentProtocol.MethodWheelEvent
            or AgentProtocol.MethodBindingInspect or AgentProtocol.MethodBindingUpdate or AgentProtocol.MethodBindingErrors
            or AgentProtocol.MethodPropertyWatch
            or AgentProtocol.MethodDataContext or AgentProtocol.MethodObjectInspect or AgentProtocol.MethodObjectRead
            or AgentProtocol.MethodObjectWatch or AgentProtocol.MethodCommandExecute or AgentProtocol.MethodCommandInspect
            or AgentProtocol.MethodVisualLayout or AgentProtocol.MethodVisualProperty or AgentProtocol.MethodVisualAppearance
            or AgentProtocol.MethodVisualResource)
        {
            History.Append(target, method, subject, evidence);
        }
    }

    public static void RecordUnknownOutcome(AgentInstance agent, string method, object request, AgentCallException error)
    {
        if (method is AgentProtocol.MethodAction or AgentProtocol.MethodCommandExecute or AgentProtocol.MethodInput
            or AgentProtocol.MethodWheelEvent or AgentProtocol.MethodBindingUpdate or AgentProtocol.MethodPropertyWatch
            or AgentProtocol.MethodObjectWatch
            || request is AgentCommandInspectRequest { CanExecute: true } or AgentCommandInspectRequest { PrepareExecution: true })
            RecordAgent(agent, method, request, AgentFailure.From(error));
    }

    private static string? SubjectOf(object request)
    {
        var node = request switch
        {
            AgentGetRequest x => x.NodeId,
            AgentFindRequest x => x.ScopeNodeId ?? x.RootNodeId,
            AgentActionRequest x => x.NodeId,
            AgentInputRequest x => x.NodeId,
            AgentBindingRequest x => x.NodeId,
            AgentBindingUpdateRequest x => x.NodeId,
            AgentBindingErrorRequest x => x.NodeId,
            AgentPropertyWatchRequest x => x.NodeId,
            AgentDataContextRequest x => x.NodeId,
            AgentObjectInspectRequest x => x.NodeId,
            AgentObjectWatchRequest x => x.NodeId,
            AgentCommandInspectRequest x => x.NodeId,
            AgentHitTestRequest x => x.NodeId,
            AgentWheelEventRequest x => x.Anchor.NodeId,
            AgentVisualLayoutRequest x => x.NodeId,
            AgentVisualPropertyRequest x => x.NodeId,
            AgentVisualAppearanceRequest x => x.NodeId,
            AgentVisualResourceRequest x => x.NodeId,
            _ => null
        };
        return node?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? request switch
        {
            AgentObjectInspectRequest x => x.Reference,
            AgentObjectReadRequest x => x.Reference,
            AgentObjectWatchRequest x => x.Reference,
            AgentCommandInspectRequest x => x.Reference,
            _ => null
        };
    }
}
