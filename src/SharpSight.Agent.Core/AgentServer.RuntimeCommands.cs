using System.Windows.Input;

namespace SharpSight.Agent.Core;

public sealed partial class AgentServer
{
    private AgentCommandInspectResult InspectRuntimeCommand(AgentCommandInspectRequest request, DateTime deadlineUtc, CancellationToken ct)
    {
        if ((request.NodeId is > 0) == !string.IsNullOrEmpty(request.Reference)
            || request.NodeId is <= 0 || request.Name?.Length > AgentProtocol.MaxDiagnosticPropertyChars
            || request.NodeId is null && request.Name is not null
            || request.NodeId is null && string.IsNullOrEmpty(request.Reference))
            throw new AgentOperationException(AgentOutcome.Rejected, "请指定控件节点或已读取的 Command 对象引用。命令槽只适用于控件节点。");

        if (request.NodeId is not { } nodeId)
        {
            var direct = ObjectRegistry.Resolve(request.Reference!) as ICommand
                ?? throw new AgentOperationException(AgentOutcome.Rejected, "对象未实现 ICommand。");
            return InspectResolvedCommand(request, direct, null, null, deadlineUtc, ct);
        }

        var active = request.CanExecute || request.PrepareExecution;
        var attachmentRoot = active ? RuntimeTarget.GetRuntimeCommandAttachmentRoot(nodeId) : null;
        if (active && attachmentRoot is null) return new([], "Unknown", QueryOutcome: "Detached");
        IReadOnlyList<AgentFrameworkCommand> discovered;
        try
        {
            discovered = active && request.Name is { Length: > 0 } name
                ? ReadNamedCommandSlots(nodeId, name, attachmentRoot!, deadlineUtc, ct)
                : RuntimeTarget.GetRuntimeCommands(nodeId);
        }
        catch (CommandReadBlocked ex)
        {
            return new([], "Unknown", QueryOutcome: ex.Stage);
        }
        if (active && CommandAttachmentFailure(nodeId, attachmentRoot) is { } failure)
            return new([], "Unknown", QueryOutcome: failure);
        var choices = discovered.Where(item => request.Name is null || item.Name == request.Name).Take(17).ToArray();
        if (choices.Length == 1)
            return InspectResolvedCommand(request, choices[0].Command, choices[0], attachmentRoot, deadlineUtc, ct);
        if (request.PrepareExecution || request.CanExecute || request.ParameterMode != "auto"
            || request.ParameterReference is not null || request.Scalar is not null)
            throw new AgentOperationException(AgentOutcome.Rejected, choices.Length == 0
                ? "未发现符合条件的实际命令槽。" : "检查 CanExecute 或准备执行前，必须用名称选定一个实际命令槽。");
        return new(choices.Take(16).Select(item => DescribeCommand(item.Command, item, item.Parameter, item.ParameterKnown)).ToArray(),
            choices.Length switch { 0 => "Unknown", > 16 => "CommandSlotsTruncated", _ => "ControlCurrent" });
    }

    private AgentCommandInspectResult InspectResolvedCommand(AgentCommandInspectRequest request, ICommand command,
        AgentFrameworkCommand? source, object? attachmentRoot, DateTime deadlineUtc, CancellationToken ct)
    {
        var mode = request.ParameterMode == "auto" ? (source is { ParameterKnown: true } ? "control" : "unspecified") : request.ParameterMode;
        var parameter = ResolveCommandParameter(mode, source, request.ParameterReference, request.Scalar);
        if (mode == "unspecified" && (request.CanExecute || request.PrepareExecution))
            throw new AgentOperationException(AgentOutcome.Rejected, "命令参数缺少当前槽证据，请明确提供参数形式（null、none、reference 或 string）。");
        var info = DescribeCommand(command, source, parameter, parameterKnown: mode != "unspecified");
        var parameterEvidence = mode switch
        {
            "control" => "ControlCurrent",
            "null" => "ExplicitNull",
            "none" => "ExplicitNoArgument",
            "reference" => "ObjectReference",
            "string" => "ExplicitString",
            _ => "Unknown",
        };

        var active = request.CanExecute || request.PrepareExecution;
        var target = source?.Target;
        if (active && !RuntimeTarget.HasRuntimeCommandTarget(command, target))
            return new([info], parameterEvidence, QueryOutcome: "TargetUnsupported");
        var routingRoot = active && target is not null ? RuntimeTarget.GetRuntimeRoutingAttachmentRoot(target) : null;
        if (active && target is not null && routingRoot is null)
            return new([info], parameterEvidence, QueryOutcome: "TargetDetached");

        bool? allowed = null;
        // CanExecute/Execute 之间的取消与截止边界由另一端实施；此处只保留命令检查与执行接线。
        if (request.CanExecute)
        {
            if (CommandAttachmentFailure(request.NodeId, attachmentRoot) is { } beforeQueryFailure)
                return new([info], parameterEvidence, QueryOutcome: beforeQueryFailure);
            if (IsCommandRequestExpired(deadlineUtc, ct))
                return new([info], parameterEvidence, QueryOutcome: "ExpiredBeforeCanExecute");
            try { allowed = RuntimeTarget.CanExecuteRuntimeCommand(command, parameter, target); }
            catch (AgentOperationException ex) when (ex.Outcome == AgentOutcome.Unsupported)
            {
                return new([info], parameterEvidence, QueryOutcome: "CanExecuteUnsupported");
            }
            catch (Exception ex) when (IsRecoverableCommandFailure(ex))
            {
                return new([info], parameterEvidence, QueryOutcome: "CanExecuteThrew",
                    FailureType: ex.GetType().Name, FailureMessage: AgentExceptionText.TryReadMessage(ex));
            }
            if (IsCommandRequestExpired(deadlineUtc, ct))
                return new([info], parameterEvidence, allowed, "ExpiredAfterCanExecute");
            var failure = CommandAttachmentFailure(request.NodeId, attachmentRoot)
                ?? RoutingAttachmentFailure(target, routingRoot);
            if (failure is not null) return new([info], parameterEvidence, allowed, failure);
        }
        if (request.PrepareExecution)
        {
            if (CommandAttachmentFailure(request.NodeId, attachmentRoot) is { } beforePreparationFailure)
                return new([info], parameterEvidence, allowed, beforePreparationFailure);
            if (IsCommandRequestExpired(deadlineUtc, ct))
                return new([info], parameterEvidence, allowed, "ExpiredBeforePreparation");
        }
        var ticket = request.PrepareExecution
            ? _commandTickets.Prepare(request, source, command, parameter, target, attachmentRoot, routingRoot, mode) : null;
        return new([info], parameterEvidence, allowed,
            request.PrepareExecution && ticket is null ? "PreparationUnavailable" : allowed.HasValue ? "CanExecuteReturned" : null,
            ticket);
    }

    private AgentCommandInfo DescribeCommand(ICommand command, AgentFrameworkCommand? source, object? parameter, bool parameterKnown)
        => new(AgentDiagnosticValues.Describe(null, source?.Name),
            source is null ? null : ObjectRegistry.Capture(source.Owner, "Owner"),
            ObjectRegistry.Capture(command, "Command"),
            parameterKnown ? ObjectRegistry.Capture(parameter, "CommandParameter")
                : new(AgentDiagnosticValues.Unknown),
            source?.Target is { } target ? ObjectRegistry.Capture(target, "Target") : null,
            source?.TargetEvidence ?? "NoControlAssociation", source?.Mechanism ?? RuntimeTarget.GetRuntimeCommandMechanism(command),
            DescribeRuntimeCommandMethod(command, nameof(ICommand.CanExecute)),
            DescribeRuntimeCommandMethod(command, nameof(ICommand.Execute)));

    private AgentCodeIdentity? DescribeRuntimeCommandMethod(ICommand command, string method)
    {
        try { return AgentObjectInspection.DescribeCodeIdentity(RuntimeTarget.GetRuntimeCommandMethod(command, method)); }
        catch (Exception ex) when (IsRecoverableCommandFailure(ex)) { return null; }
    }

    private object? ResolveCommandParameter(string? mode, AgentFrameworkCommand? source, string? reference, string? scalar)
    {
        if (mode == "reference" && reference is not null && scalar is null)
            return ObjectRegistry.Resolve(reference);
        if (mode == "string" && scalar is { Length: <= AgentProtocol.MaxDiagnosticPathChars } && reference is null)
            return scalar;
        if (reference is null && scalar is null)
        {
            if (mode == "control" && source is { ParameterKnown: true }) return source.Parameter;
            if (mode is "none" or "null" or "unspecified") return null;
        }
        throw new AgentOperationException(AgentOutcome.Rejected,
            "参数形式与参数值不一致、超过限制或含受保护内容。可选择 control、null、none、reference 或 string。");
    }

    private AgentCommandExecutionResult ExecuteRuntimeCommand(AgentCommandExecuteRequest request,
        DateTime deadlineUtc, CancellationToken ct)
    {
        if (IsCommandRequestExpired(deadlineUtc, ct))
            return new(AgentOutcome.NotExecuted, "ExpiredBeforeCanExecute");
        var ticket = _commandTickets.Take(request.Ticket);
        if (ticket is null) return new(AgentOutcome.NotExecuted, "TicketUnavailable");
        var resolved = ResolvePreparedCommand(ticket, deadlineUtc, ct);
        if (resolved.Command is not { } command)
            return new(AgentOutcome.NotExecuted, resolved.Failure!, FailureType: resolved.FailureType,
                FailureMessage: resolved.FailureMessage);
        var mechanism = resolved.Source?.Mechanism ?? RuntimeTarget.GetRuntimeCommandMechanism(command);
        return RunPreparedCommand(ticket, resolved, mechanism, deadlineUtc, ct);
    }

    private AgentCommandExecutionResult RunPreparedCommand(AgentCommandTickets.Ticket ticket, PreparedCommand resolved,
        string mechanism, DateTime deadlineUtc, CancellationToken ct)
    {
        var command = resolved.Command!;
        if (IsCommandRequestExpired(deadlineUtc, ct))
            return new(AgentOutcome.NotExecuted, "ExpiredBeforeCanExecute", mechanism);
        try
        {
            if (!RuntimeTarget.CanExecuteRuntimeCommand(command, resolved.Parameter, resolved.Source?.Target))
                return new(AgentOutcome.Rejected, "CanExecuteRejected", mechanism, false);
        }
        catch (AgentOperationException ex) when (ex.Outcome == AgentOutcome.Unsupported)
        {
            return new(AgentOutcome.Unsupported, "CanExecuteUnsupported", mechanism);
        }
        catch (Exception ex) when (IsRecoverableCommandFailure(ex))
        {
            return new(AgentOutcome.Failed, "CanExecuteThrew", mechanism,
                FailureType: ex.GetType().Name, FailureMessage: AgentExceptionText.TryReadMessage(ex));
        }
        if (IsCommandRequestExpired(deadlineUtc, ct))
            return new(AgentOutcome.NotExecuted, "ExpiredAfterCanExecute", mechanism, true);
        if (CheckPreparedRoutingTarget(ticket, resolved.Source?.Target) is { } routeFailure)
            return new(AgentOutcome.NotExecuted, routeFailure, mechanism, true);
        var current = ResolvePreparedCommand(ticket, deadlineUtc, ct);
        if (current.Command is null)
            return new(AgentOutcome.NotExecuted, current.Failure!, mechanism, true, current.FailureType,
                current.FailureMessage);
        if (IsCommandRequestExpired(deadlineUtc, ct))
            return new(AgentOutcome.NotExecuted, "ExpiredAfterCanExecute", mechanism, true);
        try
        {
            RuntimeTarget.ExecuteRuntimeCommand(command, resolved.Parameter, current.Source?.Target);
            return new(AgentOutcome.Dispatched, "ExecuteReturned", mechanism, true);
        }
        catch (Exception ex) when (IsRecoverableCommandFailure(ex))
        {
            return new(AgentOutcome.Failed, "ExecuteThrew", mechanism, true, ex.GetType().Name,
                AgentExceptionText.TryReadMessage(ex));
        }
    }

    private PreparedCommand ResolvePreparedCommand(AgentCommandTickets.Ticket ticket, DateTime deadlineUtc, CancellationToken ct)
    {
        try
        {
            AgentFrameworkCommand? source = null;
            if (ticket.NodeId is { } nodeId && ticket.Name is { } name)
            {
                if (IsCommandRequestExpired(deadlineUtc, ct)) return new(null, null, null, "ExpiredBeforeAssociationRead");
                var attachmentRoot = RuntimeTarget.GetRuntimeCommandAttachmentRoot(nodeId);
                if (attachmentRoot is null) return new(null, null, null, "Detached");
                if (!ticket.AttachmentRoot.IsSame(attachmentRoot)) return new(null, null, null, "AttachmentChanged");
                if (ReadNamedCommandSlots(nodeId, name, attachmentRoot, deadlineUtc, ct)
                    .Where(item => item.Name == name).Take(2).ToArray() is [var selected])
                    source = selected;
                if (CommandAttachmentFailure(nodeId, attachmentRoot) is { } failure)
                    return new(null, null, null, failure);
            }
            var command = ticket.NodeId is null ? ObjectRegistry.Resolve(ticket.Reference!) as ICommand : source?.Command;
            if (command is null || !ticket.Owner.IsSame(source?.Owner) || !ticket.Command.IsSame(command)
                || !ticket.Target.IsSame(source?.Target)
                || ticket.ControlParameter is { } expected && !expected.IsSame(source?.Parameter))
                return new(null, null, null, "AssociationChanged");
            if (CheckPreparedRoutingTarget(ticket, source?.Target) is { } routeFailure)
                return new(null, null, null, routeFailure);
            return new(command, source, ResolveCommandParameter(ticket.Mode, source, ticket.ParameterReference, ticket.Scalar));
        }
        catch (CommandReadBlocked ex)
        {
            return new(null, null, null, ex.Stage);
        }
        catch (OperationCanceledException) { throw; }
        catch (AgentException)
        {
            return new(null, null, null, "AssociationUnavailable");
        }
        catch (Exception ex) when (IsRecoverableCommandFailure(ex))
        {
            return new(null, null, null, "AssociationReadFailed", ex.GetType().Name,
                AgentExceptionText.TryReadMessage(ex));
        }
    }

    private IReadOnlyList<AgentFrameworkCommand> ReadNamedCommandSlots(int nodeId, string name, object attachmentRoot,
        DateTime deadlineUtc, CancellationToken ct)
    {
        var startedGetter = false;
        var slots = RuntimeTarget.GetRuntimeCommands(nodeId, name, () =>
        {
            if (CommandAttachmentFailure(nodeId, attachmentRoot) is { } failure)
                throw new CommandReadBlocked(failure);
            if (IsCommandRequestExpired(deadlineUtc, ct)) throw new CommandReadBlocked("ExpiredBeforeGetter");
            startedGetter = true;
        });
        if (startedGetter && IsCommandRequestExpired(deadlineUtc, ct)) throw new OperationCanceledException(ct);
        return slots;
    }

    private string? CommandAttachmentFailure(int? nodeId, object? expected)
    {
        if (nodeId is not { } id) return null;
        var current = RuntimeTarget.GetRuntimeCommandAttachmentRoot(id);
        return current is null ? "Detached" : ReferenceEquals(current, expected) ? null : "AttachmentChanged";
    }

    private string? RoutingAttachmentFailure(object? target, object? expected)
    {
        if (target is null) return null;
        var current = RuntimeTarget.GetRuntimeRoutingAttachmentRoot(target);
        return current is null ? "TargetDetached" : ReferenceEquals(current, expected) ? null : "TargetAttachmentChanged";
    }

    private string? CheckPreparedRoutingTarget(AgentCommandTickets.Ticket ticket, object? target)
    {
        if (target is null) return null;
        var current = RuntimeTarget.GetRuntimeRoutingAttachmentRoot(target);
        return current is null ? "TargetDetached" : ticket.RoutingRoot.IsSame(current) ? null : "TargetAttachmentChanged";
    }

    private static bool IsCommandRequestExpired(DateTime deadlineUtc, CancellationToken ct)
        => ct.IsCancellationRequested || DateTime.UtcNow >= deadlineUtc;

    private sealed class CommandReadBlocked(string stage) : Exception
    {
        public string Stage => stage;
    }

    private sealed record PreparedCommand(ICommand? Command, AgentFrameworkCommand? Source, object? Parameter,
        string? Failure = null, string? FailureType = null, string? FailureMessage = null);

    private static bool IsRecoverableCommandFailure(Exception ex)
        => ex is not (OutOfMemoryException or AccessViolationException);
}
