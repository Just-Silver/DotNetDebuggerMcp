using System.Text.Json;

namespace SharpSight.Agent.Core;

public sealed partial class AgentServer
{
    private readonly AgentObjectRegistry ObjectRegistry;
    private readonly AgentCommandTickets _commandTickets;

    private IAgentRuntimeInspectionTarget RuntimeTarget => _target as IAgentRuntimeInspectionTarget
        ?? throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 不支持运行时对象诊断。");

    private Task<(object? Result, AgentOutcome Status)> DispatchRuntimeInspectionAsync(string method,
        JsonElement parameters, DateTime deadlineUtc, CancellationToken ct)
    {
        if (_target is not IAgentRuntimeInspectionTarget || !_instance.Capabilities.Contains(method, StringComparer.Ordinal))
            throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 未启用此运行时对象能力。");

        return method switch
        {
            AgentProtocol.MethodDataContext => RunRuntimeOperationAsync(
                _ => InspectRuntimeDataContext(AgentJson.FromElement<AgentDataContextRequest>(parameters)), deadlineUtc, ct),
            AgentProtocol.MethodObjectInspect => RunRuntimeOperationAsync(
                _ => InspectRuntimeObject(AgentJson.FromElement<AgentObjectInspectRequest>(parameters)), deadlineUtc, ct),
            AgentProtocol.MethodObjectRead => RunRuntimeOperationAsync(
                _ => ReadRuntimeObject(AgentJson.FromElement<AgentObjectReadRequest>(parameters)), deadlineUtc, ct),
            AgentProtocol.MethodObjectWatch => WatchRuntimeObjectAsync(
                AgentJson.FromElement<AgentObjectWatchRequest>(parameters), deadlineUtc, ct),
            AgentProtocol.MethodCommandInspect => RunRuntimeOperationAsync(
                token => InspectRuntimeCommand(AgentJson.FromElement<AgentCommandInspectRequest>(parameters), deadlineUtc, token), deadlineUtc, ct),
            AgentProtocol.MethodCommandExecute => RunRuntimeOperationAsync(
                token => ExecuteRuntimeCommand(AgentJson.FromElement<AgentCommandExecuteRequest>(parameters), deadlineUtc, token), deadlineUtc, ct),
            _ => throw new AgentOperationException(AgentOutcome.Unsupported, "未知运行时对象能力。"),
        };
    }

    private async Task<(object? Result, AgentOutcome Status)> RunRuntimeOperationAsync<T>(
        Func<CancellationToken, T> operation, DateTime deadlineUtc, CancellationToken ct)
    {
        var remaining = deadlineUtc - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new AgentOperationException(AgentOutcome.NotExecuted, "请求已超过绝对截止时间，未执行。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, uint.MaxValue - 1)));
        var token = deadline.Token;
        const int waiting = 0;
        const int started = 1;
        const int abandoned = 2;
        var state = waiting;

        try
        {
            return await RunAsync(() =>
            {
                if (token.IsCancellationRequested || DateTime.UtcNow >= deadlineUtc
                    || Interlocked.CompareExchange(ref state, started, waiting) != waiting)
                    throw new AgentOperationException(AgentOutcome.NotExecuted, "请求在 Dispatcher 执行前已结束，未执行。");
                return operation(token);
            }, deadlineUtc, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Interlocked.CompareExchange(ref state, abandoned, waiting) == waiting)
        {
            throw new AgentOperationException(AgentOutcome.NotExecuted, "请求在 Dispatcher 执行前已结束，未执行。");
        }
    }

    private AgentDataContextResult InspectRuntimeDataContext(AgentDataContextRequest request)
    {
        if (request.NodeId <= 0)
            throw new AgentOperationException(AgentOutcome.Rejected, "需要有效节点。");

        var state = RuntimeTarget.GetRuntimeDataContext(request.NodeId);
        var comparison = state.ParentEvidence is null ? "Unknown"
            : state.Context is null ? state.ParentContext is null ? "BothNull" : "Different"
            : ReferenceEquals(state.Context, state.ParentContext) ? "SameReference" : "Different";
        return new(request.NodeId, typeof(object).FullName!,
            ObjectRegistry.Capture(state.Control.Value, "Control"),
            ObjectRegistry.Capture(state.Context, AgentDiagnosticLabels.DataContext, includeScalarReference: true),
            state.Source, state.ValueEvidence, state.ParentNodeId,
            state.ParentEvidence is null ? null : ObjectRegistry.Capture(state.ParentContext,
                AgentDiagnosticLabels.DataContext, includeScalarReference: true), comparison, state.ParentEvidence);
    }

    private AgentObjectInspectResult InspectRuntimeObject(AgentObjectInspectRequest request)
    {
        if ((request.NodeId is > 0) == !string.IsNullOrEmpty(request.Reference)
            || request.NodeId is <= 0
            || request.NodeId is null && string.IsNullOrEmpty(request.Reference))
            throw new AgentOperationException(AgentOutcome.Rejected, "请提供一个控件节点或一个对象引用。");
        var inspection = new AgentObjectInspection(ObjectRegistry);
        if (request.NodeId is not { } nodeId)
            return inspection.Inspect(ObjectRegistry.Resolve(request.Reference!), request);
        var control = RuntimeTarget.GetRuntimeObject(nodeId);
        return inspection.Inspect(control.Value, request);
    }

    private AgentObjectReadResult ReadRuntimeObject(AgentObjectReadRequest request)
        => new AgentObjectInspection(ObjectRegistry).Read(request);

    private static bool IsRuntimeInspectionMethod(string? method)
        => method is AgentProtocol.MethodDataContext or AgentProtocol.MethodObjectInspect or AgentProtocol.MethodObjectRead
            or AgentProtocol.MethodObjectWatch or AgentProtocol.MethodCommandInspect or AgentProtocol.MethodCommandExecute;
}
