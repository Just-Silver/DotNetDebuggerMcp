using System.ComponentModel;
using DotNetDebuggerMcp.RuntimeHistory;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>查询宿主已经保存的运行时证据。</summary>
[McpServerToolType]
public static class RuntimeHistoryTool
{
    /// <summary>读取索引页或一条历史记录。</summary>
    [McpServerTool(Name = "runtime_history", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("查询本宿主已采集的运行时证据。先用实例、应用、种类、目标或时间范围查索引，再用 id 取一条内容。翻页保留相同筛选和 throughId，使用 nextAfterId 继续。evictedThroughId 是已淘汰边界。证据来自当时的运行实例，操作前须重新取得当前实例及目标。")]
    public static RuntimeHistoryResult RuntimeHistory(
        [Description("Agent InstanceId 或 CLR 会话标识，精确匹配。")] string? instance = null,
        [Description("进程名，精确匹配且忽略大小写。")] string? application = null,
        [Description("采集时的进程 ID。PID 会被系统复用，配合 instance 区分运行实例。")] int? pid = null,
        [Description("证据种类，使用索引中的 kind 值精确匹配。")] string? kind = null,
        [Description("证据关联的节点号、对象引用、线程号或属性，使用索引中的 subject。")] string? subject = null,
        [Description("采集时刻下界（包含，ISO 8601，带时区）。")] DateTimeOffset? sinceUtc = null,
        [Description("采集时刻上界（包含，ISO 8601，带时区）。")] DateTimeOffset? untilUtc = null,
        [Description("按索引记录 ID 读取一条历史证据。省略时查询索引。")] long? id = null,
        [Description("索引仅返回此 ID 之后的记录。第一页省略。")] long afterId = 0,
        [Description("保留第一页返回的 throughId，排除翻页期间新增记录。第一页省略。")] long? throughId = null,
        [Description("每页最多返回的索引条数，范围 1–100。")] int limit = 25,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (id is <= 0 || pid is <= 0 || afterId < 0 || throughId is < 0 || throughId < afterId || sinceUtc > untilUtc
            || limit is < 1 or > RuntimeEvidenceHistory.MaxPageSize)
            throw new McpException("历史的 ID、PID、时间范围或分页参数无效。");

        var filter = new RuntimeHistoryFilter(instance, application, pid, kind, subject, sinceUtc, untilUtc);
        if (id is { } entryId)
        {
            var detail = RuntimeEvidence.History.Get(entryId, filter);
            if (detail?.Entry is not null) return detail;
            if (detail?.EvictedThroughId is { } evicted)
                throw new McpException($"该记录已从宿主历史淘汰。当前淘汰上界为 {evicted}。");
            throw new McpException("当前宿主内没有匹配该 ID 和筛选条件的历史证据。");
        }

        return RuntimeEvidence.History.List(filter, afterId, throughId, limit);
    }
}
