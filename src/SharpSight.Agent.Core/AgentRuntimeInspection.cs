using System.Reflection;
using System.Windows.Input;

namespace SharpSight.Agent.Core;

public sealed record AgentDataContextRequest(int NodeId);

public sealed record AgentObjectInspectRequest(string? Reference = null, int? NodeId = null,
    string Kind = "all", int Offset = 0, int Limit = 25);

public sealed record AgentObjectReadRequest(string Reference, string? Path = null,
    string? Field = null, int? Offset = null, int Limit = 25);

public sealed record AgentObjectWatchRequest(string? Reference = null, int? NodeId = null,
    string Kind = "property", string? Property = null, int DurationMilliseconds = 2000);

public sealed record AgentCommandInspectRequest(int? NodeId = null, string? Reference = null,
    string? Name = null, bool CanExecute = false, string ParameterMode = "auto",
    string? ParameterReference = null, bool PrepareExecution = false, string? Scalar = null);

public sealed record AgentCommandExecuteRequest(string Ticket);

public sealed record AgentObjectValue(AgentDiagnosticValue Value, string? Reference = null,
    string? ReferenceStatus = null);

public sealed record AgentDataContextResult(int NodeId, string DeclaredType, AgentObjectValue Control,
    AgentObjectValue Context, string Source, AgentPropertyValueInfo ValueEvidence,
    int? ParentNodeId, AgentObjectValue? ParentContext, string ParentComparison, string? ParentEvidence);

public sealed record AgentCommandInfo(string? Name, AgentObjectValue? Owner, AgentObjectValue Command,
    AgentObjectValue Parameter, AgentObjectValue? Target, string TargetEvidence, string Mechanism,
    AgentCodeIdentity? CanExecuteMethod = null, AgentCodeIdentity? ExecuteMethod = null);

public sealed record AgentCommandInspectResult(IReadOnlyList<AgentCommandInfo> Commands,
    string ParameterEvidence, bool? CanExecute = null, string? QueryOutcome = null,
    string? Ticket = null, string? FailureType = null, string? FailureMessage = null);

public sealed record AgentCommandExecutionResult(AgentOutcome Outcome, string Stage,
    string? Mechanism = null, bool? CanExecute = null, string? FailureType = null,
    string? FailureMessage = null);

/// <summary>框架在其 Dispatcher 上读取的短生命周期证据。只在进程内使用。</summary>
public sealed record AgentFrameworkObject(object Value);

public sealed record AgentFrameworkDataContext(AgentFrameworkObject Control, object? Context,
    string Source, AgentPropertyValueInfo ValueEvidence, int? ParentNodeId = null,
    object? ParentContext = null, string? ParentEvidence = null);

public sealed record AgentFrameworkCommand(string Name, object Owner, ICommand Command, object? Parameter,
    object? Target, string TargetEvidence, string Mechanism, bool ParameterKnown = true);

/// <summary>框架适配器从公开控件 API 提供对象和命令证据。</summary>
public interface IAgentRuntimeInspectionTarget
{
    AgentFrameworkObject GetRuntimeObject(int nodeId);
    AgentFrameworkDataContext GetRuntimeDataContext(int nodeId);

    /// <summary>读取实际槽值。引用类型使用框架或控件当前持有的对象。</summary>
    IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId);
    /// <summary>主动解析指定的命令属性。默认实现沿用框架已确认的槽位。</summary>
    IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId, string explicitPropertyName)
        => GetRuntimeCommands(nodeId);
    IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId, string explicitPropertyName, Action beforeGetter)
    {
        beforeGetter();
        return GetRuntimeCommands(nodeId, explicitPropertyName);
    }
    string GetRuntimeCommandMechanism(ICommand command) => "ICommand";
    bool HasRuntimeCommandTarget(ICommand command, object? target) => true;
    /// <summary>框架 UI 节点的当前根。无 UI 树的适配器以自身作为稳定边界。</summary>
    object? GetRuntimeCommandAttachmentRoot(int nodeId) => this;
    object? GetRuntimeRoutingAttachmentRoot(object target) => this;
    MethodInfo? GetRuntimeCommandMethod(ICommand command, string method)
    {
        var map = command.GetType().GetInterfaceMap(typeof(ICommand));
        for (var index = 0; index < map.InterfaceMethods.Length; index++)
            if (map.InterfaceMethods[index].Name == method) return map.TargetMethods[index];
        return null;
    }
    bool CanExecuteRuntimeCommand(ICommand command, object? parameter, object? target);
    void ExecuteRuntimeCommand(ICommand command, object? parameter, object? target);
    AgentPropertyObservation StartDataContextObservation(int nodeId);
}
