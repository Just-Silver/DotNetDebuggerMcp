using System.ComponentModel;
using System.Globalization;
using System.Text;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Tools.Debugger;

public static partial class UiTools
{
    private static readonly string[] BindingErrorTimeFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

    /// <summary>启停绑定错误采集，或读取已观察到的实例历史。</summary>
    [McpServerTool]
    [Description("用 WPF/Avalonia 进程内 Agent 采集或读取运行期间发生的绑定错误。action=query（默认）查询历史和通道状态。start 在应用运行时显式启用采集，stop 停采并保留该实例的历史。WPF 沿用应用的绑定 trace，并接收绑定声明启用的 Validation.Error。Avalonia 启用时需避免应用同时替换进程日志 sink，被替换后保持应用的设置。历史描述实际收录的事件，当前状态请用 ui_binding_inspect。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiBindingErrors(
        [Description("操作：query（默认）、start、stop。启动或停止时只指定实例及调用超时。")]
        string action = "query",
        [Description("Agent InstanceId 或 PID（默认空）。不指定 node 时必填。")]
        string instance = "",
        [Description("可选，默认空。用 ui_find 返回的 instanceId:nodeId 过滤已有可靠关联的历史记录。")]
        string node = "",
        [Description("可选，默认空。按记录中的目标控件类型精确匹配，忽略大小写。")]
        string targetType = "",
        [Description("可选，默认空。按记录中的目标框架属性精确匹配，忽略大小写。")]
        string property = "",
        [Description("可选，默认空。记录最近发生时间下界，ISO 8601（包含 Z 或 ±hh:mm 时区）。")]
        string sinceUtc = "",
        [Description("同一 Agent 实例、同一筛选的下一游标；只返回之后新增或重复发生的记录，默认 0 读取现有历史。")]
        long after = 0,
        [Description("单页最多返回的历史条数，默认 25，范围 1–100。")]
        int limit = AgentProtocol.DefaultBindingErrorResults,
        [Description("单次调用超时秒数，默认 5，范围 1–300。")]
        int timeoutSeconds = 5,
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_binding_errors";
        var mode = (action ?? "").Trim().ToLowerInvariant();
        var args = $"action={(mode is "query" or "start" or "stop" ? mode : "invalid")} after={after} limit={limit}";
        if (mode is not ("query" or "start" or "stop")) return Fail(tool, args, "action 必须为 query、start 或 stop。");

        var selector = (instance ?? "").Trim();
        var usesPid = int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out var pid);
        int? filterNode = null;
        if (!string.IsNullOrWhiteSpace(node))
        {
            if (!TryParsePointReference(node, usesPid ? "" : selector, out selector, out var id, out var error))
                return Fail(tool, args, error);
            filterNode = id;
        }
        var type = (targetType ?? "").Trim();
        var propertyName = (property ?? "").Trim();
        var since = (sinceUtc ?? "").Trim();
        if (!TryParseBindingErrorTime(since, out var time))
            return Fail(tool, args, "sinceUtc 必须使用包含时区的 ISO 8601 时间，例如 2026-01-01T00:00:00Z。");
        if (mode != "query" && (filterNode is not null || type.Length > 0 || propertyName.Length > 0 || time is not null
            || after != 0 || limit != AgentProtocol.DefaultBindingErrorResults))
            return Fail(tool, args, "筛选、游标和单页条数只用于 query。");
        if (after < 0 || limit is < 1 or > AgentProtocol.MaxBindingErrorResults
            || propertyName.Length > AgentProtocol.MaxDiagnosticPropertyChars || type.Length > AgentProtocol.MaxDiagnosticPathChars)
            return Fail(tool, args, "游标、单页条数或目标筛选长度超出支持范围。");
        if (!TryResolveAgent(tool, args, "", selector, cancellationToken, out var agent, out var failure)) return failure;
        if (filterNode is not null && usesPid && pid != agent.Pid)
            return Fail(tool, args, "node 所属实例与 instance 指定的进程不一致，未发送请求。");
        if (!agent.Capabilities.Contains(AgentProtocol.MethodBindingErrors, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持持续绑定错误采集（旧 Agent 需升级）。", AgentOutcome.Unsupported);
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentBindingErrorResult>(agent, AgentProtocol.MethodBindingErrors,
                new AgentBindingErrorRequest(mode, filterNode, type, propertyName, time, after, limit), timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatBindingErrors(result));
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"绑定错误历史请求失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    private static bool TryParseBindingErrorTime(string text, out DateTimeOffset? time)
    {
        time = null;
        if (text.Length == 0) return true;
        if (!DateTimeOffset.TryParseExact(text, BindingErrorTimeFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) return false;
        time = parsed;
        return true;
    }

    private static string FormatBindingErrors(AgentBindingErrorResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"框架: {result.Framework}  实例: {result.InstanceId}");
        sb.AppendLine($"采集状态: {result.State.Status}  通道: {result.State.Channel}  首次启用: {ErrorTimestamp(result.State.StartedAtUtc)}");
        sb.AppendLine($"覆盖: {result.State.Coverage}");
        sb.AppendLine($"历史保留: {result.RetainedRecords}/{result.Capacity}  本页: {result.Records.Count}  仍有匹配: {(result.HasMore ? "是" : "否")}");
        sb.AppendLine($"保留范围: {ErrorTimestamp(result.FirstRetainedUtc)} 至 {ErrorTimestamp(result.LastRetainedUtc)}");
        sb.AppendLine($"下一游标: {result.NextCursor}  最新游标: {result.CurrentCursor}  淘汰记录: {result.EvictedRecords}（至游标 {result.EvictedThrough}）");
        if (result.HistoryIncomplete) sb.AppendLine("此游标覆盖了已淘汰的历史，结果可能不完整。");
        sb.AppendLine("--- 历史观察（查看当前绑定请用 ui_binding_inspect）---");
        foreach (var record in result.Records) AppendBindingError(sb, result.InstanceId, record);
        return sb.Append("结果: Completed").ToString();
    }

    private static void AppendBindingError(StringBuilder sb, string instanceId, AgentBindingErrorRecord record)
    {
        var node = record.NodeId is { } id ? FormatNodeReference(instanceId, id) : AgentDiagnosticLabels.Unknown;
        sb.AppendLine($"#{record.Id} cursor={record.Cursor} {record.Level} {record.Reason} ×{record.Count}");
        sb.AppendLine($"  首次: {ErrorTimestamp(record.FirstOccurredUtc)}  最近: {ErrorTimestamp(record.LastOccurredUtc)}");
        sb.AppendLine($"  类型: {Known(record.TargetType)}  属性: {Known(record.Property)}  节点: {node}");
        sb.AppendLine($"  当时路径: {Known(record.Path)}  失败位置: {Known(record.FailurePoint)}  事件号: {Known(record.EventId?.ToString(CultureInfo.InvariantCulture))}");
    }

    private static string Known(string? value) => value ?? AgentDiagnosticLabels.Unknown;

    private static string ErrorTimestamp(DateTimeOffset? time)
        => time?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? AgentDiagnosticLabels.Unknown;
}
