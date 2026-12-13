using System.Text.RegularExpressions;

namespace DotNetDebuggerMcp.Pagination;

/// <summary>
/// lines 分页请求（1-based 含两端）：解析、按范围切领域实体、下一页推导的最小可复用分页机制。
/// 直接对领域实体列表分页，不要求先渲染成文本；调用方自行决定每行/每项的展示。
/// </summary>
/// <param name="Start">起始位置（1-based，含）。</param>
/// <param name="End">结束位置（1-based，含）。</param>
public readonly record struct PageSpec(int Start, int End)
{
    /// <summary>
    /// 解析 lines 参数（格式 "start-end"）；口径与 OutputFormatter 输出一致。
    /// </summary>
    /// <param name="linesParam">lines 参数原文，如 "200-400"。</param>
    /// <returns>分页请求；非法时 Error 非空（Page 为零值）。</returns>
    public static (PageSpec Page, string? Error) Parse(string linesParam)
    {
        var match = Regex.Match(linesParam.Trim(), @"^(\d+)-(\d+)$");
        if (!match.Success)
        {
            return (default, $"lines 参数格式应为 \"start-end\"，例如 \"200-400\"，实际为 \"{linesParam}\"");
        }
        if (!int.TryParse(match.Groups[1].Value, out var start) || !int.TryParse(match.Groups[2].Value, out var end))
        {
            return (default, "lines 行号超出可表示范围，请使用合理的行号。");
        }
        if (start < 1) return (default, "lines 起始行号需 >= 1");
        if (start > end) return (default, $"lines 起始行号 {start} 不能大于结束行号 {end}");
        return (new PageSpec(start, end), null);
    }

    /// <summary>
    /// 按本页范围直接取领域实体，范围超出末尾时截到末尾；起始越界返回空。
    /// </summary>
    /// <param name="items">领域实体列表（不预读、不转文本）。</param>
    /// <returns>本页实体，按原顺序。</returns>
    public IReadOnlyList<T> Take<T>(IReadOnlyList<T> items)
    {
        if (items is null || Start < 1 || Start > items.Count) return Array.Empty<T>();
        var end = Math.Min(End, items.Count);
        var count = end - Start + 1;
        var slice = new List<T>(count);
        for (var i = Start - 1; i < Start - 1 + count; i++) slice.Add(items[i]);
        return slice;
    }

    /// <summary>
    /// 下一页请求（跨页阅读）：保持本页宽度给出下一页；本页已到末尾或起始越界时返回 null。
    /// </summary>
    /// <param name="total">数据总项数。</param>
    /// <returns>下一页分页请求；无下一页返回 null。</returns>
    public PageSpec? Next(int total)
    {
        if (Start < 1 || Start > total || End >= total) return null;
        var width = End - Start + 1;
        var nextStart = End + 1;
        return new PageSpec(nextStart, nextStart + width - 1);
    }
}
