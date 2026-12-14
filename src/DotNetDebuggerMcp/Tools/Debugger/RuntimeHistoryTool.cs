using System.ComponentModel;
using DotNetDebuggerMcp.RuntimeHistory;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>查询宿主已经保存的运行时证据。</summary>
[McpServerToolType]
public static class RuntimeHistoryTool
{
    /// <summary>按条件读取索引或原件页，也可精确定位一条记录。</summary>
    [McpServerTool(Name = "runtime_history", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("按实例、应用、种类、目标或时间查询本宿主已采集的运行时证据。includeEvidence=true 直接读取 entries[].evidence，默认仅索引。翻页保留筛选和 throughId，传 afterId=nextAfterId。budgetLimited 表示受输出预算限制，大原件按 fragment.nextOffset 续读。evictedThroughId 是已淘汰边界，evidenceUnavailableReason 说明原件缺失原因。操作前须重新取得当前实例及目标。")]
    public static RuntimeHistoryResult RuntimeHistory(
        [Description("Agent InstanceId 或 CLR 会话标识，精确匹配。")] string? instance = null,
        [Description("进程名，精确匹配且忽略大小写。")] string? application = null,
        [Description("采集时的进程 ID。PID 会被系统复用，配合 instance 区分运行实例。")] int? pid = null,
        [Description("精确匹配证据种类，如 find、get、binding-inspect、runtime-logs、clr-stack、clr-variables。可省略。")] string? kind = null,
        [Description("证据关联的节点号、对象引用、线程号或属性，使用索引中的 subject。")] string? subject = null,
        [Description("采集时刻下界（包含，ISO 8601，带时区）。")] DateTimeOffset? sinceUtc = null,
        [Description("采集时刻上界（包含，ISO 8601，带时区）。")] DateTimeOffset? untilUtc = null,
        [Description("直接在匹配页中返回原件，合计最多 16 KiB 原件数据。默认仅索引。")] bool includeEvidence = false,
        [Description("精确读取一条记录，仍应用筛选条件。返回 evidence 或大原件的 entry.fragment。")] long? id = null,
        [Description("仅配合 id，传 fragment.nextOffset 续读同一原件。按顺序拼接各段 fragment.json 后解析，nextOffset 为空时结束。")] int offset = 0,
        [Description("仅返回此 ID 之后的记录。第一页省略。")] long afterId = 0,
        [Description("保留第一页返回的 throughId，排除翻页期间新增记录。第一页省略。")] long? throughId = null,
        [Description("每页最多返回的记录条数，范围 1–100。")] int limit = 25,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (id is <= 0 || pid is <= 0 || afterId < 0 || throughId is < 0 || throughId < afterId || sinceUtc > untilUtc
            || offset < 0 || (offset != 0 && id is null) || limit is < 1 or > RuntimeEvidenceHistory.MaxPageSize)
            throw new McpException("历史的 ID、PID、时间范围或分页参数无效。");

        var filter = new RuntimeHistoryFilter(instance, application, pid, kind, subject, sinceUtc, untilUtc);
        if (id is { } entryId)
        {
            RuntimeHistoryResult? detail;
            try { detail = RuntimeEvidence.History.Get(entryId, filter, offset); }
            catch (ArgumentOutOfRangeException ex) when (ex.ParamName == nameof(offset))
            {
                throw new McpException("历史原件偏移无效，请使用该记录的 fragment.nextOffset。");
            }
            if (detail?.Entry is not null) return detail;
            if (detail?.EvictedThroughId is { } evicted)
                throw new McpException($"该记录已从宿主历史淘汰。当前淘汰上界为 {evicted}。");
            throw new McpException("当前宿主内没有匹配该 ID 和筛选条件的历史证据。");
        }

        return RuntimeEvidence.History.List(filter, afterId, throughId, limit, includeEvidence);
    }
}
