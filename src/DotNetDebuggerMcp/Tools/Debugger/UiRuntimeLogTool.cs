using System.ComponentModel;
using System.Globalization;
using System.Text;
using DotNetDebuggerMcp.Formatting;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>runtime-logs 工具面：启动/停止/查询框架公开日志通道的有界历史。</summary>
[McpServerToolType]
public static class UiRuntimeLogTool
{
    private static readonly string[] LogTimeFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

    /// <summary>启停运行时日志采集，或读取已观察到的实例历史。</summary>
    [McpServerTool]
    [Description("用 WPF/Avalonia 进程内 Agent 采集或读取运行期间经框架公开日志通道送达的日志历史。action=query（默认）查询状态和有界历史，start 启用采集，stop 停采并保留历史。不是目标进程的全部日志：WPF 只观察宿主已启用的公开 PresentationTraceSources（Agent 不改开关、不 Refresh、不动其他监听器），Avalonia 只观察实际送达 Logger.Sink 的日志（不改应用 sink 的启用决定；应用未启用日志 sink 时不安装、无可观察内容；链路被替换后状态如实报告）。按 level（最低级别）/category/source/text/sinceUtc 过滤，after 游标增量读取；历史保留真实原始模板与类型化标量参数（实际 null、不可观察对象、截断分别表达），文本按原模板的格式说明渲染，不含任意对象值或 Getter 调用。旧 Agent 返回 Unsupported。")]
    public static async Task<string> UiRuntimeLogs(
        [Description("操作：query（默认）、start、stop。启动或停止时只指定实例及调用超时。")] string action = "query",
        [Description("Agent InstanceId 或 PID（默认空）。必填。")] string instance = "",
        [Description("可选，默认空。记录最近发生时间下界，ISO 8601（包含 Z 或 ±hh:mm 时区）。")] string sinceUtc = "",
        [Description("同一 Agent 实例、同一筛选的下一游标；只返回之后新增或重复发生的记录，默认 0 读取现有历史。")] long after = 0,
        [Description("单页最多返回的历史条数，默认 25，范围 1–100。")] int limit = AgentRuntimeLogProtocol.DefaultResults,
        [Description("可选，默认空=全部。最低级别：Verbose/Debug/Information/Warning/Error/Fatal，只返回该级别及以上。")] string level = "",
        [Description("可选，默认空。类别精确匹配（忽略大小写；WPF=TraceSource 名如 System.Windows.Data，Avalonia=LogArea 如 Binding）。")] string category = "",
        [Description("可选，默认空。来源精确匹配（忽略大小写；Avalonia=日志对象类型名，WPF 记录通常无来源）。")] string source = "",
        [Description("可选，默认空。文本包含匹配（忽略大小写）。")] string text = "",
        [Description("单次调用超时秒数，默认 5，范围 1–300。")] int timeoutSeconds = 5,
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_runtime_logs";
        var mode = (action ?? "").Trim().ToLowerInvariant();
        var args = $"action={(mode is "query" or "start" or "stop" ? mode : "invalid")} after={after} limit={limit}";
        if (mode is not ("query" or "start" or "stop")) return Fail(tool, args, "action 必须为 query、start 或 stop。");

        var selector = (instance ?? "").Trim();
        if (selector.Length == 0) return Fail(tool, args, "请提供 instance（Agent InstanceId 或 PID）。");
        var since = (sinceUtc ?? "").Trim();
        if (!TryParseLogTime(since, out var time))
            return Fail(tool, args, "sinceUtc 必须使用包含时区的 ISO 8601 时间，例如 2026-01-01T00:00:00Z。");
        var minLevel = (level ?? "").Trim();
        var categoryFilter = (category ?? "").Trim();
        var sourceFilter = (source ?? "").Trim();
        var textFilter = (text ?? "").Trim();
        var hasFilters = time is not null || after != 0 || limit != AgentRuntimeLogProtocol.DefaultResults
            || minLevel.Length > 0 || categoryFilter.Length > 0 || sourceFilter.Length > 0 || textFilter.Length > 0;
        if (mode != "query" && hasFilters)
            return Fail(tool, args, "筛选、游标和单页条数只用于 query。");
        if (after < 0 || limit is < 1 or > AgentRuntimeLogProtocol.MaxResults
            || textFilter.Length > AgentRuntimeLogProtocol.MaxTextChars
            || categoryFilter.Length > AgentRuntimeLogProtocol.MaxCategoryChars
            || sourceFilter.Length > AgentRuntimeLogProtocol.MaxSourceChars)
            return Fail(tool, args, "游标、单页条数或筛选长度超出支持范围。");
        if (minLevel.Length > 0 && !AgentRuntimeLogProtocol.Levels.Contains(minLevel, StringComparer.Ordinal))
            return Fail(tool, args, $"level 必须为 {string.Join("、", AgentRuntimeLogProtocol.Levels)} 之一。");
        if (!TryResolveAgent(tool, args, "", selector, cancellationToken, out var agent, out var failure)) return failure;
        if (!agent.Capabilities.Contains(AgentRuntimeLogProtocol.Method, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持运行时日志采集（旧 Agent 需升级）。", AgentOutcome.Unsupported);
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentRuntimeLogResult>(agent, AgentRuntimeLogProtocol.Method,
                new AgentRuntimeLogRequest(mode, time, after, limit, minLevel, categoryFilter, sourceFilter, textFilter),
                timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatRuntimeLogs(result));
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"运行时日志历史请求失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    private static bool TryParseLogTime(string text, out DateTimeOffset? time)
    {
        time = null;
        if (text.Length == 0) return true;
        if (!DateTimeOffset.TryParseExact(text, LogTimeFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) return false;
        time = parsed;
        return true;
    }

    private static string FormatRuntimeLogs(AgentRuntimeLogResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"框架: {result.Framework}  实例: {result.InstanceId}");
        sb.AppendLine($"采集状态: {result.State.Status}  通道: {result.State.Channel}  首次启用: {Timestamp(result.State.StartedAtUtc)}");
        sb.AppendLine($"覆盖: {result.State.Coverage}");
        sb.AppendLine($"历史保留: {result.RetainedRecords}/{result.Capacity}  本页: {result.Records.Count}  仍有匹配: {(result.HasMore ? "是" : "否")}");
        sb.AppendLine($"保留范围: {Timestamp(result.FirstRetainedUtc)} 至 {Timestamp(result.LastRetainedUtc)}");
        sb.AppendLine($"下一游标: {result.NextCursor}  最新游标: {result.CurrentCursor}  淘汰记录: {result.EvictedRecords}（至游标 {result.EvictedThrough}）");
        if (result.HistoryIncomplete) sb.AppendLine("此游标覆盖了已淘汰的历史，结果可能不完整。");
        sb.AppendLine("--- 日志历史（这是采集到的日志，不是目标进程的全部日志）---");
        foreach (var record in result.Records) AppendRuntimeLog(sb, record);
        return sb.Append("结果: Completed").ToString();
    }

    private static void AppendRuntimeLog(StringBuilder sb, AgentRuntimeLogRecord record)
    {
        var detail = record.EventId is { } eventId ? $" 事件号: {eventId}" : "";
        var source = record.Source is { } sourceName ? $"  来源: {sourceName}" : "";
        sb.AppendLine($"#{record.Id} cursor={record.Cursor} {record.Level} {Known(record.Category)} ×{record.Count}{detail}{source}");
        sb.AppendLine($"  首次: {Timestamp(record.FirstOccurredUtc)}  最近: {Timestamp(record.LastOccurredUtc)}");
        sb.AppendLine($"  文本: {(record.Text.Length == 0 ? "（无文本）" : record.Text)}");
    }

    private static string Known(string? value) => string.IsNullOrEmpty(value) ? AgentDiagnosticLabels.Unknown : value;

    private static string Timestamp(DateTimeOffset? time)
        => time?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? AgentDiagnosticLabels.Unknown;

    // ===== 与 UiTools 同口径的解析/落日志帮助（UiTools 为私有成员，本工具独立类型自带最小副本） =====

    private static bool TryResolveAgent(string tool, string args, string process, string instance, CancellationToken ct,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AgentInstance? agent, out string failure)
    {
        agent = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var resolution = AgentUi.Resolve(process, instance);
            agent = resolution.Instance;
            if (agent is not null)
            {
                failure = "";
                return true;
            }
            var target = string.IsNullOrWhiteSpace(instance) ? process : instance;
            var paused = int.TryParse(target, out var pid) && resolution.Status != AgentDiscoveryStatus.Conflict
                && (string.IsNullOrWhiteSpace(process) || string.IsNullOrWhiteSpace(instance)
                    || string.Equals(process.Trim(), instance.Trim(), StringComparison.Ordinal))
                ? AgentUi.DebuggerPausedReason(pid) : null;
            failure = Fail(tool, args, paused ?? resolution.Error ?? AgentDiscovery.UnknownInjection, AgentOutcome.NotExecuted);
        }
        catch (OperationCanceledException) { failure = Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (Exception ex) { failure = Fail(tool, args, $"运行时 Agent 解析失败：{ex.GetType().Name}: {ex.Message}", AgentOutcome.NotExecuted); }
        return false;
    }

    private static string FailAgent(string tool, string args, AgentException ex)
        => LogFailure(tool, args, AgentFailureText.Format(ex));

    private static string Done(string tool, string args, string result)
    {
        DebugSessionService.Manager.Actions.Log(tool, args, Summarize(result));
        return result;
    }

    private static string Fail(string tool, string args, string message, AgentOutcome outcome = AgentOutcome.Rejected)
        => LogFailure(tool, args, $"{message}\n结果: {outcome}");

    private static string LogFailure(string tool, string args, string message)
    {
        DebugSessionService.Manager.Actions.Log(tool, args, "fail: " + Summarize(message));
        return message;
    }

    private static string Summarize(string text)
        => text.Length <= 160 ? text : text.Substring(0, 157) + "...";
}
