using System.ComponentModel;
using System.Globalization;
using System.Text;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 绑定与属性诊断工具（ui_binding_inspect / ui_binding_update / ui_property_watch）。
/// 与 UiPointTools 同为 UiTools 分部：复用其实例解析、调试暂停/能力护栏。
/// 注：[Description] 需编译期常量，其中的数值上限为字面量，须与 AgentProtocol.MaxDiagnostic* / *PropertyWatch* 常量同步；
/// 运行时校验与输出文案一律插值引用该组常量。
/// </summary>
public static partial class UiTools
{
    /// <summary>检查一个控件属性的值来源、绑定配置与验证错误（默认只读框架快照）。</summary>
    [McpServerTool]
    [Description("由 WPF/Avalonia 进程内 Agent 检查一个控件属性的值来源、绑定配置与验证错误（默认只读框架快照）。node 必填（ui_find 返回的 instanceId:nodeId），property 必填（框架属性名，如 Text、IsChecked）。输出只包含同一快照的观察事实：值、绑定、验证与可选的独立探测；推理与根因判断由调用方完成。readSourceValue=true 会主动读取源对象属性，该读数是独立观测，不作为绑定引擎执行的证据。dataContextPath 默认空 = 不探测（只读框架快照）；提供时调用控件 DataContext 的公开 CLR getter/索引器，结果仅是对 DataContext 的独立读数，不能证明绑定路径或实际绑定源。读取在目标应用 UI 线程同步执行并真实调用业务 getter/索引器（可能产生业务副作用）；getter/索引器抛异常时只报失败段与异常类型、不回传异常消息。timeoutSeconds 到期或取消只放弃等待、不会中断已开始的读取，结果未知（OutcomeUnknown）时先查实际状态、不要直接重试。旧 Agent（无 binding-inspect 能力）返回 Unsupported，需升级进程内 Agent。")]
    public static async Task<string> UiBindingInspect(
        [Description("ui_find 返回的 node=<instanceId>:<nodeId>（必填；默认空）。不能用 PID、快照 index 或上次实例的引用替换。")] string node = "",
        [Description("要检查的框架属性名（必填；默认空），如 Text、IsChecked、SelectedValue。")] string property = "",
        [Description("是否主动读取绑定源对象的属性值（默认 false）。true 的读数是独立观测，不作为绑定引擎执行的证据。")] bool readSourceValue = false,
        [Description("可选（默认空 = 不探测，只读框架快照）：从控件 DataContext 读取的公开 CLR 属性/索引器路径，如 Config.Name、Items[0]，最长 256 字符。提供时会调用业务对象的公开 getter/索引器，结果仅是对 DataContext 的独立读数，不能证明绑定路径或实际绑定源。")] string dataContextPath = "",
        [Description("单次调用超时秒数，默认 5，范围 1-300。")] int timeoutSeconds = 5,
        [Description("可选（默认空）；若提供，必须是与 node 前缀一致的完整 InstanceId，不能传 PID。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_binding_inspect";
        if (!TryParsePointReference(node, instance, out var instanceId, out var nodeId, out var error))
            return Fail(tool, "", error);
        var dataContextPathText = (dataContextPath ?? "").Trim();
        // 路径可能含索引器业务 key：args 只记是否提供，不回显原始字串。
        var args = $"node={FormatNodeReference(instanceId, nodeId)} property={property} readSourceValue={readSourceValue} dataContextPathSet={dataContextPathText.Length > 0} timeout={timeoutSeconds}";
        if (!TryRequireProperty(tool, args, property, out var propertyText, out var failure)) return failure;
        if (dataContextPathText.Length > AgentProtocol.MaxDiagnosticPathChars)
            return Fail(tool, args, $"dataContextPath 长度不能超过 {AgentProtocol.MaxDiagnosticPathChars} 字符。");
        if (!TryResolveAgent(tool, args, "", instanceId, cancellationToken, out var agent, out var agentFailure))
            return agentFailure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodBindingInspect, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持属性级绑定诊断（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentBindingDiagnosticResult>(
                agent, AgentProtocol.MethodBindingInspect,
                new AgentBindingRequest(nodeId, propertyText, readSourceValue,
                    dataContextPathText.Length == 0 ? null : dataContextPathText),
                timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatInspect(instanceId, result, readSourceValue, dataContextPathText));
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"绑定诊断失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>对已有绑定显式请求一次方向性更新（有业务副作用）。</summary>
    [McpServerTool]
    [Description("对指定属性的绑定显式请求一次方向性更新，可能改动目标或源属性。node、property 必填，direction 必填且只接受 source（请求写回绑定源）或 target（请求刷新目标）。返回更新前后的可观察状态。框架更新抛错时报告异常类型和可安全读取的有界消息，不调用应用覆写的 Message。Dispatched 只表示框架更新调用已返回，不等于业务完成。使用 ui_get/ui_wait 核验目标，用 ui_binding_inspect 复核可读来源。无可用绑定表达式时拒绝执行。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiBindingUpdate(
        [Description("ui_find 返回的 node=<instanceId>:<nodeId>（必填；默认空）。不能用 PID、快照 index 或上次实例的引用替换。")] string node = "",
        [Description("要更新的框架属性名（必填；默认空），如 Text、IsChecked、SelectedValue。")] string property = "",
        [Description("更新方向（必填；默认空）：source 或 target，其它值一律拒绝。")] string direction = "",
        [Description("单次调用超时秒数，默认 5，范围 1-300。")] int timeoutSeconds = 5,
        [Description("可选（默认空）；若提供，必须是与 node 前缀一致的完整 InstanceId，不能传 PID。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_binding_update";
        if (!TryParsePointReference(node, instance, out var instanceId, out var nodeId, out var error))
            return Fail(tool, "", error);
        var args = $"node={FormatNodeReference(instanceId, nodeId)} property={property} direction={direction} timeout={timeoutSeconds}";
        if (!TryRequireProperty(tool, args, property, out var propertyText, out var failure)) return failure;
        var directionText = (direction ?? "").Trim().ToLowerInvariant();
        if (directionText is not ("source" or "target"))
            return Fail(tool, args, "direction 必填且只接受 source（把值写回绑定源）或 target（把源值写到目标属性）。");
        if (!TryResolveAgent(tool, args, "", instanceId, cancellationToken, out var agent, out var agentFailure))
            return agentFailure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodBindingUpdate, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持显式绑定更新（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentBindingUpdateResult>(
                agent, AgentProtocol.MethodBindingUpdate,
                new AgentBindingUpdateRequest(nodeId, propertyText, directionText), timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatUpdate(instanceId, result));
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"绑定更新请求失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>在一次可取消调用内有界观察一个属性的变化。</summary>
    [McpServerTool]
    [Description("在一次可取消的 IPC 调用内有界观察已附着节点上一个属性的变化。返回起止时间、停止原因、初值/现值、有效变化次数和最多 100 条样本。变化修改者缺少证据时为 Unknown。到期、取消、断线、脱树或 Agent 停止都会结束采集并尝试退订。同一 Dispatcher 最多四个观察名额，未确认退订的观察继续占用名额，直到退订或确认 Dispatcher 终止。Completed 表示采集结束，退订状态另列（Removed=已释放、PendingDispatcher=等待 Dispatcher、CleanupFailed=退订动作未确认成功）。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiPropertyWatch(
        [Description("ui_find 返回的 node=<instanceId>:<nodeId>（必填；默认空）。不能用 PID、快照 index 或上次实例的引用替换。")] string node = "",
        [Description("要观察的框架属性名（必填；默认空），如 Text、IsChecked、SelectedValue。")] string property = "",
        [Description("观察时长（默认 2000），范围 100-15000 毫秒。")] int durationMilliseconds = 2000,
        [Description("单次调用超时秒数，默认 0（自动 = 观察时长向上取整 + 10 秒）。显式值最大 300 秒，至少为观察时长向上取整后再加 2 秒，预留退订与响应时间。")] int timeoutSeconds = 0,
        [Description("可选（默认空）；若提供，必须是与 node 前缀一致的完整 InstanceId，不能传 PID。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_property_watch";
        if (!TryParsePointReference(node, instance, out var instanceId, out var nodeId, out var error))
            return Fail(tool, "", error);
        var args = $"node={FormatNodeReference(instanceId, nodeId)} property={property} duration={durationMilliseconds} timeout={timeoutSeconds}";
        if (!TryRequireProperty(tool, args, property, out var propertyText, out var failure)) return failure;
        if (durationMilliseconds is < AgentProtocol.MinPropertyWatchMilliseconds
            or > AgentProtocol.MaxPropertyWatchMilliseconds)
            return Fail(tool, args,
                $"durationMilliseconds 须在 {AgentProtocol.MinPropertyWatchMilliseconds}–{AgentProtocol.MaxPropertyWatchMilliseconds} 毫秒内（默认 2000）。");
        var observationSeconds = (durationMilliseconds + 999) / 1000;
        var minimumTimeout = observationSeconds + 2;
        if (timeoutSeconds != 0 && (timeoutSeconds < minimumTimeout || timeoutSeconds > 300))
            return Fail(tool, args,
                $"timeoutSeconds 须为 0（自动）或 {minimumTimeout}–300 秒，预留退订与响应时间。");
        var effectiveTimeout = timeoutSeconds == 0 ? observationSeconds + 10 : timeoutSeconds;
        if (!TryResolveAgent(tool, args, "", instanceId, cancellationToken, out var agent, out var agentFailure))
            return agentFailure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodPropertyWatch, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持属性变化观察（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentPropertyWatchResult>(
                agent, AgentProtocol.MethodPropertyWatch,
                new AgentPropertyWatchRequest(nodeId, propertyText, durationMilliseconds), effectiveTimeout, cancellationToken);
            return Done(tool, args, FormatWatch(instanceId, result));
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"属性观察失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>property 缺省/超长在发请求前拒绝（与 Agent 端校验同口径，错误先于连接）。</summary>
    private static bool TryRequireProperty(
        string tool, string args, string property, out string propertyText, out string failure)
    {
        propertyText = (property ?? "").Trim();
        if (propertyText.Length == 0)
        {
            failure = Fail(tool, args, "缺少 property（必填）：框架属性名，如 Text、IsChecked。");
            return false;
        }
        if (propertyText.Length > AgentProtocol.MaxDiagnosticPropertyChars)
        {
            failure = Fail(tool, args, $"property 长度不能超过 {AgentProtocol.MaxDiagnosticPropertyChars} 字符。");
            return false;
        }
        failure = "";
        return true;
    }

    private static string FormatInspect(string instanceId, AgentBindingDiagnosticResult result, bool readSourceValue, string dataContextPath)
    {
        var sb = new StringBuilder();
        sb.Append("node=").Append(FormatNodeReference(instanceId, result.NodeId))
          .Append(" 类型=").Append(result.TargetType)
          .Append(" 属性=").Append(result.Property).Append('\n');
        AppendDiagnosticBody(sb, result, readSourceValue, dataContextPath);
        sb.Append("结果: Completed");
        return sb.ToString();
    }

    private static string FormatUpdate(string instanceId, AgentBindingUpdateResult result)
    {
        var sb = new StringBuilder();
        sb.Append("node=").Append(FormatNodeReference(instanceId, result.Before.NodeId))
          .Append(" 属性=").Append(result.Before.Property)
          .Append(" 方向=").Append(result.Direction).Append('\n');
        sb.Append("--- 更新调用（观察）---\n观察: ").Append(result.Observation).Append('\n');
        sb.Append("结果: ").Append(result.Outcome);
        if (result.Outcome == AgentOutcome.Dispatched) sb.Append("（更新请求已派发，非业务完成）");
        sb.Append('\n');
        if (result.FrameworkLogEvidence is { Count: > 0 })
        {
            sb.Append("--- 框架日志证据（观察）---\n");
            for (var i = 0; i < result.FrameworkLogEvidence.Count; i++)
                sb.Append('[').Append(i + 1).Append("] ").Append(result.FrameworkLogEvidence[i]).Append('\n');
        }
        sb.Append("--- 更新前（观察）---\n");
        AppendDiagnosticBody(sb, result.Before, activeRead: false, dataContextPath: "");
        sb.Append("--- 更新后（观察）---\n");
        AppendDiagnosticBody(sb, result.After, activeRead: false, dataContextPath: "");
        sb.Append("提示: Dispatched 表示更新请求已派发。用 ui_get/ui_wait 核验目标，"
                  + "用 ui_binding_inspect 复核可读来源，再判断业务是否完成。");
        return sb.ToString();
    }

    private static string FormatWatch(string instanceId, AgentPropertyWatchResult result)
    {
        var sb = new StringBuilder();
        sb.Append("node=").Append(FormatNodeReference(instanceId, result.NodeId))
          .Append(" 属性=").Append(result.Property).Append('\n');
        sb.Append("观察期: ").Append(Stamp(result.Started)).Append(" → ").Append(Stamp(result.Ended))
          .Append(" 停止原因: ").Append(result.StopReason).Append('\n');
        sb.Append("初值: ").Append(DiagnosticValue(result.Initial, result.Property)).Append('\n');
        sb.Append("现值: ").Append(DiagnosticValue(result.Current, result.Property)).Append('\n');
        sb.Append("有效变化: ").Append(result.Total).Append(" 次（样本 ").Append(result.Changes.Count)
          .Append(" 条，上限 ").Append(AgentProtocol.MaxPropertyChangeSamples).Append("）\n");
        sb.Append("--- 变化样本（观察）---\n");
        if (result.Changes.Count == 0)
        {
            sb.Append("（无）\n");
        }
        else
        {
            for (var i = 0; i < result.Changes.Count; i++)
            {
                var change = result.Changes[i];
                sb.Append('[').Append(i + 1).Append("] ").Append(Stamp(change.At))
                  .Append(" 旧: ").Append(DiagnosticValue(change.OldValue, result.Property))
                  .Append(" → 新: ").Append(DiagnosticValue(change.NewValue, result.Property))
                  .Append(" 修改者: ").Append(change.Origin).Append('\n');
            }
            if (result.Changes.Count < result.Total)
                sb.Append($"（变化样本已按上限 {AgentProtocol.MaxPropertyChangeSamples} 截断）\n");
        }
        sb.Append("结果: Completed（观察采集结束，与退订状态相互独立）\n");
        sb.Append("退订状态: ").Append(result.Cleanup);
        return sb.ToString();
    }

    /// <summary>诊断主体：值/绑定/探测/验证全部标「观察」——只输出事实，不输出推断。</summary>
    private static void AppendDiagnosticBody(StringBuilder sb, AgentBindingDiagnosticResult result, bool activeRead, string dataContextPath)
    {
        var property = result.Property;
        var value = result.Value;
        sb.Append("--- 值（观察）---\n");
        sb.Append("有效值: ").Append(DiagnosticValue(value.Effective, property)).Append('\n');
        sb.Append("基值: ").Append(DiagnosticValue(value.Base, property)).Append('\n');
        sb.Append("本地值: ").Append(DiagnosticValue(value.Local, property)).Append('\n');
        sb.Append("优先级: ").Append(value.Priority).Append('\n');
        var flags = ValueFlags(value);
        if (flags.Length > 0) sb.Append(flags).Append('\n');
        sb.Append("--- 绑定（观察）---\n");
        AppendBinding(sb, result.Binding, property, activeRead);
        if (result.DataContextProbe is { } probe)
            AppendDataContextProbe(sb, probe, dataContextPath);
        sb.Append("--- 验证（观察）---\n");
        AppendValidation(sb, result.Validation);
    }

    /// <summary>
    /// DataContext 独立探测段：只展示证据字段，不回显用户输入的原始路径（索引器可能含业务 key）。
    /// </summary>
    private static void AppendDataContextProbe(StringBuilder sb, AgentClrPathEvidence probe, string dataContextPath)
    {
        sb.Append("--- DataContext 探测（独立读数，非绑定证据）---\n");
        sb.Append("状态: ").Append(probe.State);
        if (probe.SegmentIndex is { } index)
        {
            sb.Append(" 段#").Append(index);
            // Core 已把索引器操作数归一为 [index]，成员段是标识符——展示证据段不等于回显原始路径。
            if (!string.IsNullOrEmpty(probe.Segment)) sb.Append(' ').Append(probe.Segment);
        }
        sb.Append('\n');
        sb.Append("值: ").Append(ProbeValue(probe)).Append('\n');
        if (!string.IsNullOrEmpty(probe.Detail))
            sb.Append("细节: ").Append(probe.Detail).Append('\n');
        sb.Append("（该探测只调用控件 DataContext 的公开 CLR getter/索引器，是独立读数：不能证明绑定路径，也不能证明实际绑定源）\n");
    }

    private static string ValueFlags(AgentPropertyValueInfo info)
    {
        var parts = new List<string>(4);
        if (info.IsExpression is { } expression) parts.Add($"表达式={(expression ? "是" : "否")}");
        if (info.IsAnimated is { } animated) parts.Add($"动画={(animated ? "是" : "否")}");
        if (info.IsCoerced is { } coerced) parts.Add($"强制={(coerced ? "是" : "否")}");
        if (info.IsCurrent is { } current) parts.Add($"当前值={(current ? "是" : "否")}");
        return parts.Count == 0 ? "" : "标记: " + string.Join(" ", parts);
    }

    private static void AppendBinding(StringBuilder sb, AgentBindingInfo binding, string property, bool activeRead)
    {
        sb.Append("存在: ").Append(binding.Presence).Append(" 状态: ").Append(binding.Status);
        if (!string.IsNullOrEmpty(binding.Description)) sb.Append(" 描述: ").Append(binding.Description);
        if (!string.IsNullOrEmpty(binding.Path)) sb.Append(" 声明路径: ").Append(binding.Path);
        if (!string.IsNullOrEmpty(binding.Mode)) sb.Append(" 配置模式: ").Append(binding.Mode);
        if (!string.IsNullOrEmpty(binding.Trigger)) sb.Append(" 配置触发: ").Append(binding.Trigger);
        sb.Append('\n');

        var source = binding.Source;
        sb.Append("来源线索: ").Append(source.Kind).Append('\n');
        sb.Append("DataContext: ").Append(DiagnosticValue(source.DataContext, property))
          .Append("（优先级: ").Append(source.DataContextPriority).Append("）\n");
        sb.Append("实际数据项: ").Append(DiagnosticValue(source.ActualSource, property)).Append('\n');
        sb.Append("绑定终点对象: ").Append(DiagnosticValue(source.ResolvedOwner, property));
        if (!string.IsNullOrEmpty(source.ResolvedMember)) sb.Append(" 成员: ").Append(source.ResolvedMember);
        sb.Append('\n');
        sb.Append("源值: ").Append(DiagnosticValue(source.SourceValue, property)).Append('\n');
        if (activeRead)
            sb.Append("已请求源值独立读取，取得的证据见下方。\n");
        if (!string.IsNullOrEmpty(source.ReadEvidence))
            sb.Append("读取证据: ").Append(source.ReadEvidence).Append('\n');
        if (binding.Declaration is { Count: > 0 })
        {
            sb.Append("声明: ");
            var first = true;
            foreach (var pair in binding.Declaration)
            {
                if (!first) sb.Append("；");
                first = false;
                sb.Append(pair.Key).Append('=').Append(pair.Value);
            }
            sb.Append('\n');
        }
    }

    private static void AppendValidation(StringBuilder sb, IReadOnlyList<AgentValidationIssue> validation)
    {
        if (validation.Count == 0)
        {
            sb.Append("（无）\n");
            return;
        }
        for (var i = 0; i < validation.Count; i++)
        {
            var issue = validation[i];
            sb.Append('[').Append(i + 1).Append("] ").Append(issue.Scope)
              .Append(' ').Append(issue.Kind);
            if (!string.IsNullOrEmpty(issue.Message)) sb.Append(": ").Append(issue.Message);
            sb.Append('\n');
        }
    }

    /// <summary>诊断值渲染：类型与值直接展示。</summary>
    private static string DiagnosticValue(AgentDiagnosticValue value, string property)
    {
        var kind = DiagnosticValueKind(value);
        if (string.IsNullOrEmpty(value.Value)) return kind;
        return kind + "=" + value.Value;
    }

    /// <summary>探测值渲染：路径本身不进入输出。</summary>
    private static string ProbeValue(AgentClrPathEvidence probe)
    {
        var kind = DiagnosticValueKind(probe.Value);
        if (string.IsNullOrEmpty(probe.Value.Value)) return kind;
        return kind + "=" + probe.Value.Value;
    }

    private static string DiagnosticValueKind(AgentDiagnosticValue value)
        => string.IsNullOrEmpty(value.Type)
            ? value.Kind
            : string.Create(CultureInfo.InvariantCulture, $"{value.Kind}({value.Type})");

    private static string Stamp(DateTimeOffset at)
        => at.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
}
