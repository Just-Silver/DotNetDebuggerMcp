using System.ComponentModel;
using System.Globalization;
using System.Text;
using DotNetDebugger.Decompiler.Metadata;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 运行时对象诊断工具（ui_datacontext / ui_object_inspect / ui_object_read / ui_object_watch）。
/// 与 UiBindingTools 同为 UiTools 分部：复用其实例解析、调试暂停/能力护栏。
/// 日志纪律：path/property 等原始选择器只记「是否提供」不进 args；对象引用按产出实例归属解析后再发请求；
/// 模块原始路径只送 RuntimeCodeCorrelation.Verify，不进输出字段。
/// </summary>
public static partial class UiTools
{
    /// <summary>对象引用长度上限（防御性；Core 注册表引用语法 32hex:object:n 远短于此）。</summary>
    private const int MaxObjectReferenceChars = 512;

    private static readonly string[] InspectKinds =
        ["all", "type", "capabilities", "field", "fields", "property", "properties", "method", "methods", "event", "events"];

    private static readonly string[] WatchKinds = ["property", "collection", "datacontext"];

    /// <summary>读取控件 DataContext 及父级证据（只读框架快照）。</summary>
    [McpServerTool(Name = "ui_datacontext")]
    [Description("由 WPF/Avalonia 进程内 Agent 读取一个控件的 DataContext 证据（只读框架快照，不调用业务 getter、无业务副作用）。node 必填（ui_find 返回的 instanceId:nodeId）。输出均为观察事实：控件对象与当前 DataContext 对象（带可下钻的对象引用，交给 ui_object_read / ui_object_inspect 使用）、来源、值证据，以及父级控件的 DataContext 对比（SameReference / Different / BothNull / Unknown）与证据。对象引用只归属产出它的实例，跨实例使用无效。timeoutSeconds 到期或取消只放弃等待，结果未知（OutcomeUnknown）先查实际状态、不要直接重试。旧 Agent（无 data-context 能力）返回 Unsupported，需升级进程内 Agent。")]
    public static async Task<string> UiDataContext(
        [Description("ui_find 返回的 node=<instanceId>:<nodeId>（必填；默认空）。不能用 PID、快照 index 或上次实例的引用替换。")] string node = "",
        [Description("单次调用超时秒数，默认 5，范围 1-300。")] int timeoutSeconds = 5,
        [Description("可选（默认空）；若提供，必须是与 node 前缀一致的完整 InstanceId，不能传 PID。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_datacontext";
        if (!TryParsePointReference(node, instance, out var instanceId, out var nodeId, out var error))
            return Fail(tool, "", error);
        var args = $"node={FormatNodeReference(instanceId, nodeId)} timeout={timeoutSeconds}";
        if (!TryResolveAgent(tool, args, "", instanceId, cancellationToken, out var agent, out var agentFailure))
            return agentFailure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodDataContext, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持 DataContext 诊断（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentDataContextResult>(
                agent, AgentProtocol.MethodDataContext, new AgentDataContextRequest(nodeId),
                timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatDataContext(instanceId, result), "结果: Completed");
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"DataContext 诊断失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>检查一个运行时对象的成员结构（元数据只来自反射声明形状，不取值）。</summary>
    [McpServerTool]
    [Description("由进程内 Agent 检查一个运行时对象的成员结构（kind 默认 all，offset/limit 分页）。node 与 reference 二选一（必填）：node 检查控件对象（ui_find 返回的 instanceId:nodeId）；reference 使用先前 ui_datacontext / ui_object_inspect 返回的对象引用——引用只归属产出它的实例，跨实例无效。默认非求值：只读反射声明形状（类型、成员签名、能力位），不执行属性 getter、索引器、枚举器与 ToString。输出含按 MVID+token 的磁盘 PE 关联核验（Verified 才可作关联证据；Candidate 仅为未核验候选；动态模块或生成型不暗示源码行）。原始模块路径只用于核验、不进输出字段。timeoutSeconds 到期或取消只放弃等待（OutcomeUnknown 先查状态、不要直接重试）。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiObjectInspect(
        [Description("二选一（默认空）：ui_find 返回的 node=<instanceId>:<nodeId>。不能用 PID、快照 index 或上次实例的引用替换。")] string node = "",
        [Description("二选一（默认空）：先前 ui_datacontext / ui_object_inspect 返回的对象引用。只归属产出它的实例；引用不带实例归属时需配合 instance。")] string reference = "",
        [Description("要检查的类别（默认 all）：all/type/capabilities/field/property/method/event（含复数别名 fields/properties/methods/events）。")] string kind = "all",
        [Description("分页起点（默认 0，不能为负）。")] int offset = 0,
        [Description("单页条数（默认 25，范围 1-100）。")] int limit = 25,
        [Description("单次调用超时秒数，默认 5，范围 1-300。")] int timeoutSeconds = 5,
        [Description("可选（默认空）；对象引用不带实例归属时必填（InstanceId 或 pid），带归属时必须与归属一致。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_object_inspect";
        if (!TryParseInspectionTarget(node, reference, instance, out var nodeInstance, out var nodeId,
                out var referenceText, out var error))
            return Fail(tool, "", error);
        var kindText = (kind ?? "").Trim().ToLowerInvariant();
        var target = nodeId is { } id
            ? $"node={FormatNodeReference(nodeInstance, id)}"
            : $"reference={referenceText}";
        var logTarget = nodeId is null ? "referenceSet=true" : target;
        var args = $"{logTarget} offset={offset} limit={limit} timeout={timeoutSeconds}";
        if (!InspectKinds.Contains(kindText, StringComparer.Ordinal))
            return Fail(tool, args, "不支持的 kind；支持 all、type、capabilities、field、property、method、event。");
        if (offset < 0)
            return Fail(tool, args, "offset 不能为负（默认 0）。");
        if (limit is < 1 or > 100)
            return Fail(tool, args, "limit 须在 1–100（默认 25）。");
        if (!TryResolveInspectionAgent(tool, args, referenceText, instance, nodeInstance,
                cancellationToken, out var agent, out _, out var failure))
            return failure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodObjectInspect, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持运行时对象检查（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentObjectInspectResult>(agent, AgentProtocol.MethodObjectInspect,
                new AgentObjectInspectRequest(
                    referenceText.Length == 0 ? null : referenceText, nodeId, kindText, offset, limit),
                timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatObjectInspect(target, result),
                $"状态: {result.State}");
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"对象检查失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>按对象引用读取指定成员，或显式分页读取根集合。</summary>
    [McpServerTool]
    [Description("按对象引用读取运行时对象的值。reference 必填，只归属产出它的实例。可选择 path 读取成员路径，或选择 field 显式读取实例字段。显式提供 offset 且省略 path 和 field 时直接分页读取引用指向的集合。getter、索引器或枚举器可能执行应用代码。offset 默认 -1（省略分页），limit 默认 25（1–100）。原始路径和值不写入宿主行动日志。timeoutSeconds 到期或取消只放弃等待（OutcomeUnknown 先查状态、不要直接重试）。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiObjectRead(
        [Description("（必填；默认空）先前 ui_datacontext / ui_object_inspect 返回的对象引用。只归属产出它的实例；引用不带实例归属时需配合 instance。")] string reference = "",
        [Description("公开成员路径（默认空），如 Config.Name、Items[0]，最长 256 字符；与 field 互斥。")] string path = "",
        [Description("显式实例字段名（默认空），最长 256 字符；与 path 互斥。")] string field = "",
        [Description("分页起点（默认 -1 = 不提供；提供时范围 0-1024）。")] int offset = -1,
        [Description("单页条数（默认 25，范围 1-100）。")] int limit = 25,
        [Description("单次调用超时秒数，默认 5，范围 1-300。")] int timeoutSeconds = 5,
        [Description("可选（默认空）；对象引用不带实例归属时必填（InstanceId 或 pid），带归属时必须与归属一致。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_object_read";
        var referenceText = (reference ?? "").Trim();
        var pathText = (path ?? "").Trim();
        var fieldText = (field ?? "").Trim();
        if (referenceText.Length == 0)
            return Fail(tool, "", "缺少 reference（必填）：先前 ui_datacontext / ui_object_inspect 返回的对象引用。");
        if (referenceText.Length > MaxObjectReferenceChars)
            return Fail(tool, "", $"reference 长度不能超过 {MaxObjectReferenceChars} 字符。");
        var args = $"referenceSet=true pathSet={pathText.Length > 0} fieldSet={fieldText.Length > 0}"
            + $" offset={offset} limit={limit} timeout={timeoutSeconds}";
        if (pathText.Length > 0 && fieldText.Length > 0)
            return Fail(tool, args, "path 与 field 只能指定一个。");
        if (pathText.Length == 0 && fieldText.Length == 0 && offset == -1)
            return Fail(tool, args, "请指定 path 或 field，或显式提供 offset 以分页读取根集合。");
        if (pathText.Length > AgentProtocol.MaxDiagnosticPathChars)
            return Fail(tool, args, $"path 长度不能超过 {AgentProtocol.MaxDiagnosticPathChars} 字符。");
        if (fieldText.Length > AgentProtocol.MaxDiagnosticPropertyChars)
            return Fail(tool, args, $"field 长度不能超过 {AgentProtocol.MaxDiagnosticPropertyChars} 字符。");
        if (offset is < -1 or > 1024)
            return Fail(tool, args, "offset 默认 -1（不提供）；提供时范围 0-1024。");
        if (limit is < 1 or > 100)
            return Fail(tool, args, "limit 须在 1–100（默认 25）。");
        if (!TryResolveInspectionAgent(tool, args, referenceText, instance, nodeInstance: "",
                cancellationToken, out var agent, out _, out var failure))
            return failure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodObjectRead, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持对象读取（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentObjectReadResult>(agent, AgentProtocol.MethodObjectRead,
                new AgentObjectReadRequest(referenceText,
                    pathText.Length == 0 ? null : pathText,
                    fieldText.Length == 0 ? null : fieldText,
                    offset < 0 ? null : offset, limit),
                timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatObjectRead($"reference={referenceText}", result),
                $"状态: {result.State}");
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"对象读取失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>在一次可取消调用内有界观察对象变化（node↔datacontext、reference↔property/collection）。</summary>
    [McpServerTool]
    [Description("在一次可取消的 IPC 调用内有界观察对象变化。node 与 reference 二选一（必填）：控件节点使用 kind=datacontext。对象引用使用 kind=property（可按 CLR 属性名过滤）或 collection。durationMilliseconds 默认 2000（100–15000）。返回起止时间、停止原因、初值和现值证据、变化次数与最多 100 条样本，含通知线程与集合动作。退订状态单列（Removed=已释放、PendingDispatcher=等待 Dispatcher、CleanupFailed=退订未确认）。timeoutSeconds 默认 0（自动为观察时长向上取整后加 10 秒）。到期、取消、断线都会结束采集并尝试退订。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiObjectWatch(
        [Description("二选一（默认空）：ui_find 返回的 node=<instanceId>:<nodeId>（此时 kind 必须为 datacontext）。不能用 PID、快照 index 替换。")] string node = "",
        [Description("二选一（默认空）：先前 ui_datacontext / ui_object_inspect 返回的对象引用（此时 kind 为 property 或 collection）。只归属产出它的实例。")] string reference = "",
        [Description("观察类别（默认 property）：property/collection/datacontext；与 node/reference 的搭配见参数说明。")] string kind = "property",
        [Description("kind=property 时可用的 CLR 属性名过滤（默认空，接收全部通知）；原始内容不进日志。")] string property = "",
        [Description("观察时长毫秒（默认 2000，范围 100-15000）。")] int durationMilliseconds = 2000,
        [Description("单次调用超时秒数，默认 0（自动 = 观察时长向上取整 + 10 秒）；显式值至少为观察时长向上取整 +2、最大 300。")] int timeoutSeconds = 0,
        [Description("可选（默认空）；对象引用不带实例归属时必填（InstanceId 或 pid），带归属时必须与归属一致。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_object_watch";
        if (!TryParseInspectionTarget(node, reference, instance, out var nodeInstance, out var nodeId,
                out var referenceText, out var error))
            return Fail(tool, "", error);
        var kindText = (kind ?? "").Trim().ToLowerInvariant();
        var propertyText = (property ?? "").Trim();
        var target = nodeId is { } id
            ? $"node={FormatNodeReference(nodeInstance, id)}"
            : $"reference={referenceText}";
        var logTarget = nodeId is null ? "referenceSet=true" : target;
        var args = $"{logTarget} propertySet={propertyText.Length > 0}"
            + $" duration={durationMilliseconds} timeout={timeoutSeconds}";
        if (!WatchKinds.Contains(kindText, StringComparer.Ordinal))
            return Fail(tool, args, "kind 必须为 property、collection 或 datacontext。");
        if (nodeId is not null && kindText != "datacontext")
            return Fail(tool, args, "控件节点观察的 kind 必须为 datacontext。");
        if (referenceText.Length > 0 && kindText == "datacontext")
            return Fail(tool, args, "对象引用观察的 kind 必须为 property 或 collection。");
        if (propertyText.Length > AgentProtocol.MaxDiagnosticPropertyChars)
            return Fail(tool, args, $"property 长度不能超过 {AgentProtocol.MaxDiagnosticPropertyChars} 字符。");
        if (kindText != "property" && propertyText.Length > 0)
        {
            return Fail(tool, args, kindText == "collection"
                ? "集合观察不支持属性过滤。"
                : "datacontext 观察不支持属性过滤。");
        }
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
        if (!TryResolveInspectionAgent(tool, args, referenceText, instance, nodeInstance,
                cancellationToken, out var agent, out _, out var resolveFailure))
            return resolveFailure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodObjectWatch, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持对象变化观察（旧 Agent 需升级）。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentObjectWatchResult>(agent, AgentProtocol.MethodObjectWatch,
                new AgentObjectWatchRequest(
                    referenceText.Length == 0 ? null : referenceText, nodeId, kindText,
                    propertyText.Length == 0 ? null : propertyText, durationMilliseconds),
                effectiveTimeout, cancellationToken);
            return Done(tool, args, FormatObjectWatch(target, result),
                $"退订状态: {result.Cleanup}");
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"对象观察失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    /// <summary>节点与对象引用二选一；引用不携带归属时由调用方结合 instance 再解析。</summary>
    private static bool TryParseInspectionTarget(string node, string reference, string instance,
        out string nodeInstance, out int? nodeId, out string referenceText, out string error)
    {
        nodeInstance = "";
        nodeId = null;
        referenceText = (reference ?? "").Trim();
        var hasNode = !string.IsNullOrWhiteSpace(node);
        if (!hasNode && referenceText.Length == 0)
        {
            error = "请提供 node（ui_find 返回的 instanceId:nodeId）或 reference（先前返回的对象引用），二选一。";
            return false;
        }
        if (hasNode && referenceText.Length > 0)
        {
            error = "node 与 reference 只能提供一个。";
            return false;
        }
        if (referenceText.Length > MaxObjectReferenceChars)
        {
            error = $"reference 长度不能超过 {MaxObjectReferenceChars} 字符。";
            return false;
        }
        if (!hasNode)
        {
            error = "";
            return true;
        }
        if (!TryParsePointReference(node, instance, out nodeInstance, out var id, out error))
            return false;
        nodeId = id;
        return true;
    }

    /// <summary>
    /// 解析目标实例：节点沿用 node 前缀；对象引用按产出归属（32hex: 前缀）或显式 instance，
    /// 引用归属与 instance 并存且不一致时拒绝（引用只归属产出它的实例）。
    /// </summary>
    private static bool TryResolveInspectionAgent(string tool, string args, string reference, string instance,
        string nodeInstance, CancellationToken ct,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AgentInstance? agent,
        out string instanceId, out string failure)
    {
        agent = null;
        instanceId = "";
        failure = "";
        if (nodeInstance.Length > 0)
        {
            if (!TryResolveAgent(tool, args, "", nodeInstance, ct, out agent, out failure))
                return false;
            instanceId = nodeInstance;
            return true;
        }

        var owner = ReferenceOwnerInstance(reference);
        if (owner.Length == 0 && string.IsNullOrWhiteSpace(instance))
        {
            failure = Fail(tool, args, "对象引用不携带实例归属，请用 instance 指定产出该引用的实例（InstanceId 或 pid）。");
            return false;
        }
        var selector = string.IsNullOrWhiteSpace(instance) ? owner : instance.Trim();
        if (!TryResolveAgent(tool, args, "", selector, ct, out agent, out failure))
            return false;
        instanceId = agent!.InstanceId;
        if (owner.Length > 0 && !string.Equals(owner, instanceId, StringComparison.OrdinalIgnoreCase))
        {
            agent = null;
            failure = Fail(tool, args, "对象引用归属实例与 instance 不一致，未发送请求。");
            return false;
        }
        return true;
    }

    /// <summary>引用前缀归属：&lt;32hex&gt;: 开头视为产出实例 Id，否则返回空串（需显式 instance）。</summary>
    private static string ReferenceOwnerInstance(string reference)
    {
        var span = (reference ?? "").AsSpan().Trim();
        return span.Length > 33 && span[32] == ':' && Guid.TryParseExact(span[..32], "N", out _)
            ? span[..32].ToString()
            : "";
    }

    private static string FormatDataContext(string instanceId, AgentDataContextResult result)
    {
        var sb = new StringBuilder();
        sb.Append("node=").Append(FormatNodeReference(instanceId, result.NodeId))
          .Append(" 类型=").Append(result.DeclaredType).Append('\n');
        sb.Append("--- 控件与上下文（观察）---\n");
        sb.Append("控件: ").Append(ObjectValue(result.Control, "Control")).Append('\n');
        sb.Append("上下文: ").Append(ObjectValue(result.Context, AgentDiagnosticLabels.DataContext)).Append('\n');
        sb.Append("来源: ").Append(result.Source).Append('\n');
        sb.Append("--- 值证据（观察）---\n");
        AppendDataContextValueEvidence(sb, result.ValueEvidence);
        sb.Append("--- 父级（观察）---\n");
        if (result.ParentNodeId is { } parent)
            sb.Append("node=").Append(FormatNodeReference(instanceId, parent)).Append('\n');
        if (result.ParentContext is { } parentContext)
            sb.Append("父上下文: ").Append(ObjectValue(parentContext, "ParentDataContext")).Append('\n');
        sb.Append("对比: ").Append(result.ParentComparison).Append('\n');
        if (!string.IsNullOrEmpty(result.ParentEvidence))
            sb.Append("证据: ").Append(result.ParentEvidence).Append('\n');
        sb.Append("结果: Completed");
        return sb.ToString();
    }

    private static void AppendDataContextValueEvidence(StringBuilder sb, AgentPropertyValueInfo info)
    {
        var key = AgentDiagnosticLabels.DataContext;
        sb.Append("有效值: ").Append(DiagnosticValue(info.Effective, key)).Append('\n');
        sb.Append("基值: ").Append(DiagnosticValue(info.Base, key)).Append('\n');
        sb.Append("本地值: ").Append(DiagnosticValue(info.Local, key)).Append('\n');
        sb.Append("优先级: ").Append(info.Priority).Append('\n');
        var flags = ValueFlags(info);
        if (flags.Length > 0) sb.Append(flags).Append('\n');
    }

    private static string FormatObjectInspect(string target, AgentObjectInspectResult result)
    {
        var sb = new StringBuilder();
        sb.Append(target).Append('\n');
        sb.Append("--- 检查（观察）---\n");
        sb.Append("状态: ").Append(result.State).Append('\n');
        if (!string.IsNullOrEmpty(result.Detail))
            sb.Append("详情: ").Append(result.Detail).Append('\n');
        if (result.Self is { } self)
            sb.Append("对象: ").Append(ObjectValue(self, "Object")).Append('\n');
        if (result.Type is { } type)
            AppendTypeInfo(sb, type);
        if (result.Module is { } module)
        {
            AppendModuleInfo(sb, module);
            AppendCorrelation(sb, module);
        }
        if (result.Capabilities is { } capabilities)
            AppendObjectCapabilities(sb, capabilities);
        if (result.Members is { } members)
            AppendMembers(sb, members, result.Paging);
        else if (result.Paging is { } page)
            sb.Append("分页: ").Append(DescribePaging(page)).Append('\n');
        if (result.Notes is { Count: > 0 } notes)
        {
            sb.Append("备注:\n");
            for (var i = 0; i < notes.Count; i++)
                sb.Append("  ").Append(notes[i]).Append('\n');
        }
        sb.Append("结果: Completed");
        return sb.ToString();
    }

    private static void AppendTypeInfo(StringBuilder sb, AgentObjectTypeInfo type)
    {
        sb.Append("类型: ").Append(type.Name).Append(' ')
          .Append(type.Kind).Append(' ')
          .Append(type.Access).Append('\n');
        if (type.BaseTypes.Count > 0)
            sb.Append("基类链: ").Append(string.Join(" → ", type.BaseTypes.Select(t => t))).Append('\n');
        if (type.Interfaces.Count > 0)
            sb.Append("接口: ").Append(string.Join("、", type.Interfaces.Select(t => t))).Append('\n');
        if (type.IsGenericType && type.GenericArguments.Count > 0)
            sb.Append("泛型参数: ").Append(string.Join("、", type.GenericArguments.Select(t => t))).Append('\n');
    }

    /// <summary>模块证据只给 MVID/token/加载上下文等定位字段；原始磁盘路径只送关联核验、不进输出。</summary>
    private static void AppendModuleInfo(StringBuilder sb, AgentObjectModuleInfo module)
    {
        sb.Append("模块: MVID=").Append(string.IsNullOrEmpty(module.Mvid) ? "无" : module.Mvid);
        if (!string.IsNullOrEmpty(module.Token)) sb.Append(" token=").Append(module.Token);
        sb.Append(" 加载=").Append(module.LoadContext);
        if (!string.IsNullOrEmpty(module.Assembly))
            sb.Append(" 程序集=").Append(module.Assembly);
        sb.Append(" 动态=").Append(module.IsDynamic ? "是" : "否")
          .Append(" 可回收=").Append(module.IsCollectible ? "是" : "否").Append('\n');
    }

    private static void AppendObjectCapabilities(StringBuilder sb, AgentObjectCapabilities capabilities)
    {
        sb.Append("能力: INotifyPropertyChanged=").Append(capabilities.NotifyPropertyChanged ? "是" : "否")
          .Append(" INotifyCollectionChanged=").Append(capabilities.NotifyCollectionChanged ? "是" : "否")
          .Append(" IsCommand=").Append(capabilities.IsCommand ? "是" : "否").Append('\n');
        sb.Append("命令属性: ").Append(DescribeNames(capabilities.CommandProperties)).Append('\n');
        sb.Append("命令字段: ").Append(DescribeNames(capabilities.CommandFields)).Append('\n');
    }

    private static string DescribeNames(IReadOnlyList<string>? names)
        => names is null || names.Count == 0
            ? "（无）"
            : string.Join("、", names.Select(n => n));

    private static void AppendMembers(StringBuilder sb, IReadOnlyList<AgentObjectMember> members, AgentObjectPage? page)
    {
        sb.Append("成员: ").Append(members.Count).Append(" 个");
        if (page is not null) sb.Append("（").Append(DescribePaging(page)).Append('）');
        sb.Append('\n');
        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            sb.Append('[').Append(i + 1).Append("] ").Append(member.Kind).Append(' ')
              .Append(member.Name);
            if (member.Access.Length > 0) sb.Append(' ').Append(member.Access);
            if (member.Parameters is { Count: > 0 })
                sb.Append('(').Append(string.Join(", ", member.Parameters.Select(p => p))).Append(')');
            if (member.IndexParameters is { Count: > 0 })
                sb.Append('[').Append(string.Join(", ", member.IndexParameters.Select(p => p))).Append(']');
            if (!string.IsNullOrEmpty(member.Type))
                sb.Append(" 类型=").Append(member.Type);
            if (member.IsStatic) sb.Append(" static");
            if (member.IsVirtual) sb.Append(" virtual");
            if (member.IsAbstract) sb.Append(" abstract");
            if (member.IsOverride) sb.Append(" override");
            if (member.GenericArity > 0) sb.Append(" 泛型=").Append(member.GenericArity);
            if (!string.IsNullOrEmpty(member.DeclaringType))
                sb.Append(" 声明类型=").Append(member.DeclaringType);
            if (!string.IsNullOrEmpty(member.GetAccess)) sb.Append(" getter=").Append(member.GetAccess);
            if (!string.IsNullOrEmpty(member.SetAccess)) sb.Append(" setter=").Append(member.SetAccess);
            if (!string.IsNullOrEmpty(member.Token) && !string.IsNullOrEmpty(member.ModuleMvid))
                sb.Append(" token=").Append(member.Token).Append(" MVID=").Append(member.ModuleMvid);
            if (!string.IsNullOrEmpty(member.Assembly))
                sb.Append(" 程序集=").Append(member.Assembly);
            sb.Append('\n');
        }
    }

    private static string DescribePaging(AgentObjectPage page)
        => FormattableString.Invariant(
            $"offset={page.Offset} limit={page.Limit} returned={page.Returned} total={page.Total?.ToString() ?? "未知"} hasMore={(page.HasMore ? "true" : "false")} nextOffset={page.NextOffset?.ToString(CultureInfo.InvariantCulture) ?? "无"}");

    private static string FormatObjectRead(string target, AgentObjectReadResult result)
    {
        var sb = new StringBuilder();
        sb.Append(target).Append('\n');
        sb.Append("--- 读取结果（观察）---\n");
        sb.Append("状态: ").Append(result.State);
        if (!string.IsNullOrEmpty(result.Mechanism))
            sb.Append(" 机制: ").Append(result.Mechanism);
        if (result.SegmentIndex is { } segmentIndex)
            sb.Append(" 段#").Append(segmentIndex);
        if (!string.IsNullOrEmpty(result.Segment))
            sb.Append(' ').Append(result.Segment);
        sb.Append('\n');
        if (result.Value is { } value)
            sb.Append("值: ").Append(ObjectValue(value, "Value")).Append('\n');
        if (result.Items is { } items)
        {
            sb.Append("项目: ").Append(items.Count).Append(" 个");
            if (result.Paging is { } page) sb.Append("（").Append(DescribePaging(page)).Append('）');
            sb.Append('\n');
            for (var i = 0; i < items.Count; i++)
                sb.Append('[').Append(i + 1).Append("] ").Append(ObjectValue(items[i], "Value")).Append('\n');
        }
        else if (result.Paging is { } paging)
        {
            sb.Append("分页: ").Append(DescribePaging(paging)).Append('\n');
        }
        if (result.Notes is { Count: > 0 } notes)
        {
            sb.Append("备注:\n");
            for (var i = 0; i < notes.Count; i++)
                sb.Append("  ").Append(notes[i]).Append('\n');
        }
        if (!string.IsNullOrEmpty(result.Detail))
            sb.Append("详情: ").Append(result.Detail).Append('\n');
        sb.Append("结果: Completed");
        return sb.ToString();
    }

    /// <summary>观察结果按旧 Cleanup 约定单列退订状态；采集结束与退订相互独立。</summary>
    private static string FormatObjectWatch(string target, AgentObjectWatchResult result)
    {
        var sb = new StringBuilder();
        sb.Append(target).Append(" kind=").Append(result.Kind);
        if (result.Property.Length > 0) sb.Append(" property=").Append(result.Property);
        sb.Append('\n');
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
                  .Append(" 线程=").Append(change.ThreadId);
                if (!string.IsNullOrEmpty(change.ThreadName))
                    sb.Append('/').Append(change.ThreadName);
                if (change.Property.Length > 0)
                    sb.Append(" 属性=").Append(change.Property);
                if (change.OldValue is { } oldValue)
                    sb.Append(" 旧: ").Append(DiagnosticValue(oldValue, change.Property));
                if (change.NewValue is { } newValue)
                    sb.Append(" → 新: ").Append(DiagnosticValue(newValue, change.Property));
                if (change.CollectionAction is { } action)
                    sb.Append(" 集合: ").Append(action)
                      .Append(" 条数=").Append(change.CollectionCount?.ToString() ?? "?")
                      .Append(" 索引=").Append(change.CollectionIndex?.ToString() ?? "?");
                sb.Append('\n');
            }
            if (result.Changes.Count < result.Total)
                sb.Append($"（变化样本已按上限 {AgentProtocol.MaxPropertyChangeSamples} 截断）\n");
        }
        sb.Append("结果: Completed（观察采集结束，与退订状态相互独立）\n");
        sb.Append("退订状态: ").Append(result.Cleanup);
        return sb.ToString();
    }

    /// <summary>对象证据渲染：值原样展示；引用原样保留供后续下钻（功能输出，不作请求侧回显）。</summary>
    private static string ObjectValue(AgentObjectValue value, string label)
    {
        var text = DiagnosticValueKind(value.Value);
        if (!string.IsNullOrEmpty(value.Value.Value))
            text += "=" + value.Value.Value;
        if (!string.IsNullOrEmpty(value.Reference))
            text += " 引用=" + value.Reference;
        if (!string.IsNullOrEmpty(value.ReferenceStatus))
            text += " 引用状态=" + value.ReferenceStatus;
        return text;
    }

    /// <summary>按 MVID+token 做磁盘 PE 关联核验（UNC/设备路径由 Verify 侧拒绝隐式 IO）。</summary>
    private static CorrelationResult VerifyCorrelation(AgentObjectModuleInfo module)
        => RuntimeCodeCorrelation.Verify(module.Path, ParseMvid(module.Mvid), ParseCorrelationToken(module.Token));

    private static CorrelationResult VerifyCorrelation(AgentCodeIdentity identity)
        => RuntimeCodeCorrelation.Verify(identity.Path, ParseMvid(identity.Mvid), ParseCorrelationToken(identity.Token));

    private static Guid? ParseMvid(string? mvid)
        => Guid.TryParse(mvid, out var parsed) ? parsed : null;

    private static int? ParseCorrelationToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(token.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)
                ? hex : null;
        return int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : null;
    }

    private static string CorrelationTag(CorrelationResult correlation) => correlation.Status switch
    {
        CorrelationStatus.Verified => "Verified（MVID+token 已核验）",
        CorrelationStatus.Candidate => "Candidate（definition candidate，未核验）",
        CorrelationStatus.Mismatch => "Mismatch（磁盘与运行时不一致）",
        CorrelationStatus.NoFile => "NoFile（无磁盘映像）",
        CorrelationStatus.NoDefinition => "NoDefinition（无关联定义）",
        _ => correlation.Status.ToString(),
    };

    /// <summary>关联判读：只有 Verified 才可作关联证据；动态/生成帧与未核验状态一律不暗示源码行。</summary>
    private static string CorrelationGuidance(CorrelationResult correlation)
    {
        var generated = correlation.TypeFullName is not null && correlation.TypeFullName.Contains('<');
        return correlation.Status switch
        {
            CorrelationStatus.Verified => generated
                ? "（MVID 与磁盘一致、token 解析成功；生成型不暗示源码行）"
                : "（MVID 与磁盘一致、token 解析成功——可作关联证据）",
            CorrelationStatus.Candidate => "（同一性未核验，仅候选——不作源码命中依据）",
            CorrelationStatus.Mismatch => "（磁盘与运行时不一致：同名不同文件或已被替换——不作源码命中依据）",
            CorrelationStatus.NoFile => "（动态模块或无磁盘映像——不暗示源码行）",
            CorrelationStatus.NoDefinition => "（token 不是本模块可关联的定义——不作源码命中依据）",
            _ => "",
        };
    }

    private static void AppendCorrelation(StringBuilder sb, AgentObjectModuleInfo module)
    {
        var correlation = VerifyCorrelation(module);
        sb.Append("--- 磁盘关联核验（核验）---\n");
        sb.Append("状态: ").Append(CorrelationTag(correlation));
        if (!string.IsNullOrEmpty(correlation.TokenKind))
            sb.Append(" token种类: ").Append(correlation.TokenKind);
        if (!string.IsNullOrEmpty(correlation.TypeFullName))
            sb.Append(" 类型: ").Append(correlation.TypeFullName);
        if (!string.IsNullOrEmpty(correlation.MemberName))
            sb.Append(" 成员: ").Append(correlation.MemberName);
        if (correlation.DiskModuleVersionId is { } diskMvid)
            sb.Append(" 磁盘MVID: ").Append(diskMvid.ToString("D"));
        sb.Append('\n');
        if (!string.IsNullOrEmpty(correlation.Message))
            sb.Append("说明: ").Append(correlation.Message).Append('\n');
        sb.Append(CorrelationGuidance(correlation)).Append('\n');
    }
}
