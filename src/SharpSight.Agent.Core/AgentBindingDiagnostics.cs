namespace SharpSight.Agent.Core;

public sealed record AgentBindingRequest(int NodeId, string Property, bool ReadSourceValue = false,
    string? DataContextPath = null);

public sealed record AgentBindingUpdateRequest(int NodeId, string Property, string Direction);

public sealed record AgentPropertyWatchRequest(int NodeId, string Property, int DurationMilliseconds = 2000);

public sealed record AgentDiagnosticValue(string Kind, string? Type = null, string? Value = null);

public sealed record AgentPropertyValueInfo(
    AgentDiagnosticValue Effective, AgentDiagnosticValue Base, AgentDiagnosticValue Local,
    string Priority, bool? IsExpression = null, bool? IsAnimated = null, bool? IsCoerced = null,
    bool? IsCurrent = null);

public sealed record AgentBindingSourceInfo(
    string Kind, AgentDiagnosticValue DataContext, string DataContextPriority,
    AgentDiagnosticValue ActualSource, AgentDiagnosticValue ResolvedOwner, string? ResolvedMember,
    AgentDiagnosticValue SourceValue, string? ReadEvidence = null);

public sealed record AgentBindingInfo(
    string Presence, string Status, string? Description, string? Path, string? Mode, string? Trigger,
    AgentBindingSourceInfo Source, IReadOnlyDictionary<string, string>? Declaration = null);

public sealed record AgentValidationIssue(string Scope, string Kind, string? Message = null);

public sealed record AgentBindingDiagnosticResult(
    int NodeId, string TargetType, string Property, AgentPropertyValueInfo Value, AgentBindingInfo Binding,
    IReadOnlyList<AgentValidationIssue> Validation,
    AgentClrPathEvidence? DataContextProbe = null);

public sealed record AgentClrPathEvidence(
    string State, int? SegmentIndex, string? Segment, AgentDiagnosticValue Value, string? Detail = null);

public sealed record AgentBindingUpdateResult(
    string Direction, string Observation, AgentBindingDiagnosticResult Before, AgentBindingDiagnosticResult After,
    AgentOutcome Outcome = AgentOutcome.Dispatched, IReadOnlyList<string>? FrameworkLogEvidence = null);

public sealed record AgentPropertyChange(DateTimeOffset At, AgentDiagnosticValue OldValue,
    AgentDiagnosticValue NewValue, string Origin = "Unknown");

public sealed record AgentPropertyWatchResult(
    int NodeId, string Property, DateTimeOffset Started, DateTimeOffset Ended, string StopReason,
    AgentDiagnosticValue Initial, AgentDiagnosticValue Current, int Total, IReadOnlyList<AgentPropertyChange> Changes,
    string Cleanup = "Removed");
