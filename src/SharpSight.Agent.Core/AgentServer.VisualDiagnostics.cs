using System.Text.Json;

namespace SharpSight.Agent.Core;

public sealed partial class AgentServer
{
    private static bool IsVisualDiagnosticMethod(string? method)
        => method is AgentProtocol.MethodVisualLayout or AgentProtocol.MethodVisualProperty
            or AgentProtocol.MethodVisualAppearance or AgentProtocol.MethodVisualResource;

    private Task<(object? Result, AgentOutcome Status)> DispatchVisualDiagnosticsAsync(string method,
        JsonElement parameters, DateTime deadlineUtc, CancellationToken ct)
    {
        if (_target is not IAgentVisualDiagnosticsTarget target
            || !_instance.Capabilities.Contains(method, StringComparer.Ordinal))
            throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 未启用此 UI 深度诊断能力。");

        return method switch
        {
            AgentProtocol.MethodVisualLayout => RunAsync(
                Bind<AgentVisualLayoutRequest, AgentVisualLayoutResult>(parameters, target.InspectVisualLayout,
                    request => ValidateNode(request.NodeId)), deadlineUtc, ct),
            AgentProtocol.MethodVisualProperty => RunAsync(
                Bind<AgentVisualPropertyRequest, AgentVisualPropertyResult>(parameters, target.InspectVisualProperty,
                    request => ValidateNode(request.NodeId) && IsValidTerm(request.Property)), deadlineUtc, ct),
            AgentProtocol.MethodVisualAppearance => RunAsync(
                Bind<AgentVisualAppearanceRequest, AgentVisualAppearanceResult>(parameters, target.InspectVisualAppearance,
                    IsValidAppearance), deadlineUtc, ct),
            AgentProtocol.MethodVisualResource => RunAsync(
                Bind<AgentVisualResourceRequest, AgentVisualResourceResult>(parameters, target.InspectVisualResource,
                    request => ValidateNode(request.NodeId) && IsValidTerm(request.Key)), deadlineUtc, ct),
            _ => throw new AgentOperationException(AgentOutcome.Unsupported, "未知 UI 深度诊断方法。"),
        };
    }

    private static Func<TResult> Bind<TRequest, TResult>(JsonElement parameters, Func<TRequest, TResult> inspect,
        Func<TRequest, bool> isValid)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new AgentOperationException(AgentOutcome.Rejected, "UI 深度诊断参数必须是对象。");
        TRequest request;
        try
        {
            request = AgentJson.FromElement<TRequest>(parameters);
        }
        catch (AgentException ex) when (ex.Outcome == AgentOutcome.Rejected)
        {
            throw new AgentOperationException(AgentOutcome.Rejected, "UI 深度诊断参数格式无效。");
        }
        catch (JsonException)
        {
            throw new AgentOperationException(AgentOutcome.Rejected, "UI 深度诊断参数格式无效。");
        }
        if (!isValid(request))
            throw new AgentOperationException(AgentOutcome.Rejected, "UI 深度诊断参数无效。");
        return () => inspect(request);
    }

    private static bool ValidateNode(int nodeId) => nodeId > 0;

    private static bool IsValidTerm(string? value)
        => value is { Length: > 0 and <= AgentProtocol.MaxDiagnosticPropertyChars };

    private static bool IsValidAppearance(AgentVisualAppearanceRequest request)
        => ValidateNode(request.NodeId)
           && request.Kind is AgentAppearanceKind.Style or AgentAppearanceKind.Template or AgentAppearanceKind.Theme
           && (request.Filter is null || request.Kind != AgentAppearanceKind.Theme && IsValidTerm(request.Filter));
}
