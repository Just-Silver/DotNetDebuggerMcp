using System.ComponentModel;
using System.Text;
using DotNetDebugger.Decompiler.Metadata;
using DotNetDebuggerMcp.Formatting;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 运行时命令诊断与执行工具（ui_command_inspect / ui_command_execute）。
/// CanExecute 与 Execute 之间的取消/截止边界由另一代理负责；本文件只移除脱敏逻辑。
/// 与 UiBindingTools 同为 UiTools 分部：复用其实例解析、调试暂停/能力护栏。
/// 日志纪律：scalar/票据等原始内容只记「是否提供」，票据绝不写入日志（回显给调用方用于一次性消费）。
/// </summary>
public static partial class UiTools
{
    private static readonly string[] CommandParameterModes = ["auto", "control", "null", "none", "reference", "string"];

    /// <summary>检查控件命令槽或命令对象（默认只发现，不求值）。</summary>
    [McpServerTool]
    [Description("检查控件的 ICommand 命令槽或命令对象。默认只读取框架已确认的槽，CLR 命令属性可从对象元数据发现。node 与 reference 二选一（必填）。node 检查控件槽，可用 name 选定。reference 使用先前返回的命令对象引用。canExecute=true 显式调用 CanExecute，prepareExecution=true 准备一次性票据，默认均为 false。WPF 仅指定 name 仍只发现，开启主动查询或准备时可能调用该名称的自定义命令属性 getter，消费票据的关联重核会重复读取。Getter 与 CanExecute 可能产生业务副作用。CanExecute 抛错时报告异常类型与有界消息；应用覆写的 Message getter 不调用，只报类型。节点命令的主动检查要求控件及适用的路由目标有有效 UI 根。票据约 1 分钟有效，每实例 64 张，同一张只消费一次。parameterMode 默认 auto，使用有公开证据的控件槽当前参数；缺参数证据时需要显式指定 null、none、reference 或 string。reference 配 parameterReference，string 配 scalar（可为空）。路由目标不可证时返回 TargetUnsupported，该限制不提供用其他动作绕过的路径。CanExecute/Execute 实现的磁盘关联按 MVID 和定义 token 核对。原始选择器、scalar 和票据不写入宿主日志。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiCommandInspect(
        [Description("二选一（默认空）：ui_find 返回的 node=<instanceId>:<nodeId>。不能用 PID、快照 index 或上次实例的引用替换。")] string node = "",
        [Description("二选一（默认空）：先前返回的命令对象引用。只归属产出它的实例；引用不带实例归属时需配合 instance。")] string reference = "",
        [Description("命令槽名（默认空；控件多槽且要求值/准备执行时必填），最长 256 字符。")] string name = "",
        [Description("参数形式（默认 auto）：auto/control/null/none/reference/string。")] string parameterMode = "auto",
        [Description("参数对象引用（仅 parameterMode=reference 时提供；默认空）。")] string parameterReference = "",
        [Description("标量参数（仅 parameterMode=string 时提供；默认空，允许显式空字符串）。原始内容不进日志。")] string scalar = "",
        [Description("是否显式调用 CanExecute（默认 false）。CanExecute 与 WPF 主动读取按 name 选择的自定义 Getter 都可能产生业务副作用。")] bool canExecute = false,
        [Description("是否准备一次性票据（默认 false）。WPF 按 name 准备时可能读取自定义命令属性 Getter，产生业务副作用。票据供 ui_command_execute 使用。")] bool prepareExecution = false,
        [Description("单次调用超时秒数，默认 5，范围 1-300。")] int timeoutSeconds = 5,
        [Description("可选（默认空）；对象引用不带实例归属时必填（InstanceId 或 pid），带归属时必须与归属一致。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_command_inspect";
        if (!TryParseInspectionTarget(node, reference, instance, out var nodeInstance, out var nodeId,
                out var referenceText, out var error))
            return Fail(tool, "", error);
        var nameText = (name ?? "").Trim();
        var modeText = (parameterMode ?? "").Trim().ToLowerInvariant();
        var parameterReferenceText = (parameterReference ?? "").Trim();
        var scalarText = scalar ?? "";
        var target = nodeId is { } id
            ? $"node={FormatNodeReference(nodeInstance, id)}"
            : $"reference={referenceText}";
        var logTarget = nodeId is null ? "referenceSet=true" : target;
        var args = $"{logTarget} nameSet={nameText.Length > 0} canExecute={canExecute}"
            + $" prepareExecution={prepareExecution} parameterReferenceSet={parameterReferenceText.Length > 0}"
            + $" scalarSet={scalarText.Length > 0} timeout={timeoutSeconds}";
        if (referenceText.Length > 0 && nameText.Length > 0)
            return Fail(tool, args, "对象引用方式不支持 name：命令槽名只适用于控件节点。");
        if (nameText.Length > AgentProtocol.MaxDiagnosticPropertyChars)
            return Fail(tool, args, $"name 长度不能超过 {AgentProtocol.MaxDiagnosticPropertyChars} 字符。");
        if (!TryValidateCommandParameter(tool, args, modeText, parameterReferenceText, scalarText, out var failure))
            return failure;
        if (!TryResolveInspectionAgent(tool, args, referenceText, instance, nodeInstance,
                cancellationToken, out var agent, out _, out var resolveFailure))
            return resolveFailure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodCommandInspect, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持命令诊断（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentCommandInspectResult>(agent, AgentProtocol.MethodCommandInspect,
                new AgentCommandInspectRequest(
                    nodeId, referenceText.Length == 0 ? null : referenceText,
                    nameText.Length == 0 ? null : nameText, canExecute, modeText,
                    parameterReferenceText.Length == 0 ? null : parameterReferenceText, prepareExecution,
                    modeText == "string" ? scalarText : null),
                timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatCommandInspect(target, result),
                $"命令数: {result.Commands.Count}，票据已发放: {result.Ticket is not null}");
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"命令诊断失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>消费一次性票据执行命令。</summary>
    [McpServerTool]
    [Description("消费 ui_command_inspect 准备的一次性票据执行命令；请求只包含票据与 instance，不接受其他参数。instance 必填：票据只归属其产出实例（完整 InstanceId 或 pid），票据前缀与 instance 指向的实例不一致时拒绝发送。票据约 1 分钟有效、同一张只消费一次——Stage=TicketUnavailable 只确认本次消费没有调用 Execute，不能判断此前请求（含 OutcomeUnknown）的结果，需独立核验；重新 ui_command_inspect 准备的新票据可能再次执行业务代码，业务不幂等，不要自动重签再执行。票据不写入宿主日志。结果含 Stage：ExecuteReturned=仅 ICommand.Execute 返回（不代表业务完成）、CanExecuteRejected=被 CanExecute 拒绝、CanExecuteUnsupported=查询不可用、CanExecuteThrew/ExecuteThrew=异常类型与有界消息（应用覆写的 Message getter 不调用，只报类型）、AssociationChanged/AssociationUnavailable/AssociationReadFailed/Detached/AttachmentChanged/TargetDetached/TargetAttachmentChanged/Expired*=本次未调用 Execute；Dispatched 不是业务完成，用 ui_get/ui_wait 核验业务完成；OutcomeUnknown 先独立核验业务状态，不要直接重试，也不要自动重新签发票据再执行（进入业务代码后的取消或超时只放弃等待，结果可能已生效）。Getter、CanExecute 与 Execute 的业务副作用无法隔离。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiCommandExecute(
        [Description("（必填；默认空）ui_command_inspect 准备执行返回的一次性票据（32hex:command:32hex）。同一张只消费一次，不写入日志。")] string ticket = "",
        [Description("票据产出实例（必填；默认空）：完整 InstanceId 或 pid，须与票据前缀一致。")] string instance = "",
        [Description("单次调用超时秒数，默认 5，范围 1-300。")] int timeoutSeconds = 5,
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_command_execute";
        var ticketText = (ticket ?? "").Trim();
        if (ticketText.Length == 0)
            return Fail(tool, "", "缺少 ticket（必填）：ui_command_inspect 准备执行后返回的票据。");
        if (!TryParseCommandTicket(ticketText, out var ownerInstance, out var ticketError))
            return Fail(tool, "", ticketError);
        if (string.IsNullOrWhiteSpace(instance))
            return Fail(tool, "", "instance 必填：票据只归属其产出实例（InstanceId 或 pid）。");
        var selector = instance.Trim();
        var args = $"instance={ownerInstance} ticketProvided=true timeout={timeoutSeconds}";
        if (!TryResolveAgent(tool, args, "", selector, cancellationToken, out var agent, out var agentFailure))
            return agentFailure;
        if (!string.Equals(ownerInstance, agent!.InstanceId, StringComparison.OrdinalIgnoreCase))
            return Fail(tool, args, "票据前缀与 instance 指向的实例不一致，未发送请求。");
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodCommandExecute, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持命令执行（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentCommandExecutionResult>(agent, AgentProtocol.MethodCommandExecute,
                new AgentCommandExecuteRequest(ticketText), timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatCommandExecute(result));
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex)
        {
            if (ex.Outcome != AgentOutcome.OutcomeUnknown) return FailAgent(tool, args, ex);
            return LogFailure(tool, args, AgentFailureText.Format(ex)
                + "\n提示: 不要自动重新签发票据再执行——消费新票据可能再次执行业务代码，业务不幂等；先用 ui_get/ui_wait 独立核验业务状态。");
        }
        catch (Exception ex) { return Fail(tool, args, $"命令执行失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>参数形式与参数值成对约束：reference↔parameterReference、string↔scalar，其余模式不得携带参数值。</summary>
    private static bool TryValidateCommandParameter(string tool, string args, string mode,
        string parameterReference, string scalar, out string failure)
    {
        failure = "";
        if (!CommandParameterModes.Contains(mode, StringComparer.Ordinal))
        {
            failure = Fail(tool, args, "parameterMode 只接受 auto/control/null/none/reference/string（默认 auto）。");
            return false;
        }
        switch (mode)
        {
            case "reference":
                if (parameterReference.Length == 0)
                {
                    failure = Fail(tool, args, "parameterMode=reference 需要 parameterReference（对象引用）。");
                    return false;
                }
                if (parameterReference.Length > MaxObjectReferenceChars)
                {
                    failure = Fail(tool, args, $"parameterReference 长度不能超过 {MaxObjectReferenceChars} 字符。");
                    return false;
                }
                if (scalar.Length > 0)
                {
                    failure = Fail(tool, args, "parameterMode=reference 不得同时携带 scalar。");
                    return false;
                }
                break;
            case "string":
                if (parameterReference.Length > 0)
                {
                    failure = Fail(tool, args, "parameterMode=string 不得携带 parameterReference（scalar 允许显式空字符串）。");
                    return false;
                }
                break;
            default:
                if (parameterReference.Length > 0 || scalar.Length > 0)
                {
                    failure = Fail(tool, args, "parameterReference 只用于 parameterMode=reference，scalar 只用于 parameterMode=string。");
                    return false;
                }
                break;
        }
        return true;
    }

    /// <summary>票据格式（父侧定稿）：32hex 产出实例前缀 + ":command:" + 32hex 票据 id。</summary>
    private static bool TryParseCommandTicket(string ticket, out string ownerInstance, out string error)
    {
        ownerInstance = "";
        var parts = ticket.Split(':');
        if (parts.Length != 3 || !string.Equals(parts[1], "command", StringComparison.Ordinal)
            || !Guid.TryParseExact(parts[0], "N", out var owner) || !Guid.TryParseExact(parts[2], "N", out _))
        {
            error = "ticket 格式无效：必须是 ui_command_inspect 返回的 32hex:command:32hex 票据。";
            return false;
        }
        ownerInstance = owner.ToString("N");
        error = "";
        return true;
    }

    private static string FormatCommandInspect(string target, AgentCommandInspectResult result)
    {
        var sb = new StringBuilder();
        sb.Append(target).Append('\n');
        sb.Append("参数证据: ").Append(result.ParameterEvidence).Append('\n');
        if (result.CanExecute is { } can)
            sb.Append("CanExecute: ").Append(can ? "true" : "false").Append('\n');
        if (!string.IsNullOrEmpty(result.QueryOutcome))
        {
            sb.Append("查询: ").Append(result.QueryOutcome).Append('\n');
            if (string.Equals(result.QueryOutcome, "TargetUnsupported", StringComparison.Ordinal))
                sb.Append("提示: 命令已发现，但路由目标不可证——本次未调用 CanExecute、未准备票据；"
                    + "先核对目标证据，不要改用其他动作绕过该检查。\n");
            else if (result.QueryOutcome is "Detached" or "AttachmentChanged" or "TargetDetached" or "TargetAttachmentChanged")
                sb.Append("提示: 命令控件或路由目标没有原 UI 根（可能尚未呈现、已关闭、脱离或迁移），本次未准备票据；恢复有效根后再查。\n");
            else if (result.QueryOutcome is "ExpiredBeforeCanExecute" or "ExpiredAfterCanExecute"
                or "ExpiredBeforePreparation" or "ExpiredBeforeGetter")
                sb.Append("提示: 请求在查询或准备阶段取消或到期，本次没有签发票据；若已调用 Getter 或 CanExecute，仍可能有副作用。\n");
            else if (string.Equals(result.QueryOutcome, "CanExecuteUnsupported", StringComparison.Ordinal))
                sb.Append("提示: 该目标不支持 CanExecute 查询——查询中止，且未准备票据。\n");
        }
        if (!string.IsNullOrEmpty(result.FailureType))
            sb.Append("失败类型: ").Append(result.FailureType).Append('\n');
        if (!string.IsNullOrEmpty(result.FailureMessage))
            sb.Append("失败消息: ").Append(result.FailureMessage).Append('\n');
        sb.Append("--- 命令（观察）---\n");
        if (result.Commands.Count == 0)
            sb.Append("（无）\n");
        for (var i = 0; i < result.Commands.Count; i++)
            AppendCommandInfo(sb, i + 1, result.Commands[i]);
        if (!string.IsNullOrEmpty(result.Ticket))
            sb.Append("票据: ").Append(result.Ticket)
              .Append("\n（一次性：约 1 分钟有效、每实例 64 张，同一张只消费一次；执行用 ui_command_execute，票据不写入日志）\n");
        sb.Append("结果: Completed");
        return sb.ToString();
    }

    private static void AppendCommandInfo(StringBuilder sb, int index, AgentCommandInfo info)
    {
        sb.Append('[').Append(index).Append("] 名称=").Append(info.Name ?? "(未命名)").Append('\n');
        if (info.Owner is { } owner)
            sb.Append("    所有者: ").Append(ObjectValue(owner, "Owner")).Append('\n');
        sb.Append("    命令: ").Append(ObjectValue(info.Command, "Command")).Append('\n');
        sb.Append("    参数: ").Append(ObjectValue(info.Parameter, "CommandParameter")).Append('\n');
        if (info.Target is { } target)
            sb.Append("    目标: ").Append(ObjectValue(target, "Target")).Append('\n');
        sb.Append("    目标证据: ").Append(info.TargetEvidence)
          .Append(" 机制: ").Append(info.Mechanism).Append('\n');
        if (info.CanExecuteMethod is { } canExecuteMethod)
            sb.Append("    CanExecute 实现: ").Append(CodeIdentityEvidence(canExecuteMethod)).Append('\n');
        if (info.ExecuteMethod is { } executeMethod)
            sb.Append("    Execute 实现: ").Append(CodeIdentityEvidence(executeMethod)).Append('\n');
    }

    /// <summary>实现方法身份 + MVID+token 磁盘关联核验；原始路径只送核验、不进输出，动态/生成帧不暗示源码行。</summary>
    private static string CodeIdentityEvidence(AgentCodeIdentity identity)
    {
        var correlation = VerifyCorrelation(identity);
        var sb = new StringBuilder();
        sb.Append(identity.Kind).Append(' ');
        if (!string.IsNullOrEmpty(identity.DeclaringType))
            sb.Append(identity.DeclaringType).Append('.');
        sb.Append(identity.Name ?? "");
        if (!string.IsNullOrEmpty(identity.Token)) sb.Append(" token=").Append(identity.Token);
        if (!string.IsNullOrEmpty(identity.Assembly))
            sb.Append(" 程序集=").Append(identity.Assembly);
        sb.Append(" 关联=").Append(CorrelationTag(correlation));
        // 已核验且非生成型不再重复正文；其余状态（未核验/不一致/无映像/生成型）都携带不暗示源码行的判读。
        if (correlation.Status != CorrelationStatus.Verified || correlation.TypeFullName?.Contains('<') == true)
            sb.Append(CorrelationGuidance(correlation));
        return sb.ToString();
    }

    /// <summary>
    /// 按 Stage 给出「本次是否执行」判读：TicketUnavailable 只确认本次消费没有调用 Execute，不推断此前请求
    /// （含 OutcomeUnknown）的结果；ExecuteReturned 仅表示 Execute 返回，不代表业务完成。
    /// </summary>
    private static string FormatCommandExecute(AgentCommandExecutionResult result)
    {
        var sb = new StringBuilder();
        sb.Append("阶段: ").Append(result.Stage);
        if (!string.IsNullOrEmpty(result.Mechanism))
            sb.Append(" 机制: ").Append(result.Mechanism);
        sb.Append('\n');
        if (result.CanExecute is { } can)
            sb.Append("CanExecute: ").Append(can ? "true" : "false").Append('\n');
        if (!string.IsNullOrEmpty(result.FailureType))
            sb.Append("失败类型: ").Append(result.FailureType).Append('\n');
        if (!string.IsNullOrEmpty(result.FailureMessage))
            sb.Append("失败消息: ").Append(result.FailureMessage).Append('\n');
        sb.Append("结果: ").Append(result.Outcome);
        switch (result.Stage)
        {
            case "ExecuteReturned":
                sb.Append("（仅 ICommand.Execute 返回，不代表业务完成；业务完成用 ui_get/ui_wait 核验）");
                break;
            case "TicketUnavailable":
                sb.Append("（本次未执行：本次消费没有调用 Execute，票据已消费或失效，不能判断此前请求（含 OutcomeUnknown）的结果，需独立核验；"
                    + "同一张票据只消费一次，不要直接重试本票据；消费通过重新 ui_command_inspect 准备的新票据可能再次执行业务代码、不幂等，不要自动重签再执行）");
                break;
            case "AssociationChanged":
            case "AssociationUnavailable":
                sb.Append("（本次消费未调用 Execute：命令关联已变化或不可用）");
                break;
            case "AssociationReadFailed":
                sb.Append("（本次消费未调用 Execute：读取当前命令关联失败）");
                break;
            case "Detached":
            case "AttachmentChanged":
            case "TargetDetached":
            case "TargetAttachmentChanged":
                sb.Append("（本次消费未调用 Execute：命令控件或路由目标已脱离或迁移 UI 根）");
                break;
            case "CanExecuteUnsupported":
                sb.Append("（本次未执行：该目标不支持 CanExecute 查询）");
                break;
            case "ExpiredBeforeCanExecute":
            case "ExpiredAfterCanExecute":
            case "ExpiredBeforeAssociationRead":
            case "ExpiredBeforeGetter":
                sb.Append("（本次消费未调用 Execute：请求已取消或到期）");
                break;
            case "CanExecuteRejected":
                sb.Append("（本次未执行：CanExecute 返回 false）");
                break;
            case "CanExecuteThrew":
            case "ExecuteThrew":
                sb.Append("（报告异常类型与可读取的有界消息；应用覆写的 Message getter 不调用）");
                break;
        }
        if (result.Stage == "ExecuteThrew")
            sb.Append("\n提示: Execute 已调用，抛出异常前可能已改变业务状态。");
        else if (result.Outcome != AgentOutcome.Dispatched && (result.CanExecute is not null || result.Stage == "CanExecuteThrew"))
            sb.Append("\n提示: CanExecute 已调用，可能已改变业务状态。");
        if (result.Stage is "AssociationChanged" or "AssociationUnavailable" or "AssociationReadFailed"
            or "Detached" or "AttachmentChanged" or "TargetDetached" or "TargetAttachmentChanged"
            or "ExpiredBeforeCanExecute" or "ExpiredBeforeAssociationRead" or "ExpiredBeforeGetter")
            sb.Append("\n提示: 若本次已读取业务 Getter，该读取可能已改变业务状态。");
        return sb.ToString();
    }

}
