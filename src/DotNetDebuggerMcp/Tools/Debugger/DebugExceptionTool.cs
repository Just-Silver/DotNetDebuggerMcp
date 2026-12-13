using DotNetDebugger.Engine.Models;
using DotNetDebugger.Session.Models;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.RuntimeHistory;
using ModelContextProtocol.Server;

using System.ComponentModel;
using System.Text;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 异常工具（Phase 04）：set/clear 管「是否停下」（first-chance 异常断点，默认不暂停任何异常）；
/// observe/unobserve 管「是否记录证据」（观察捕获：按真实回调阶段记录、不暂停、有界 500 条自动停止）；
/// status 分离输出「当前状态」与「已发生事件」（本会话有界事件历史）。
/// </summary>
[McpServerToolType]
public static class DebugExceptionTool
{
    /// <summary>status 输出的已发生事件条数上限（有界历史内再截尾，防单次输出失控）。</summary>
    private const int MaxStatusEvents = 50;

    /// <summary>
    /// 异常统一入口：按 action 分派到 set/clear/observe/unobserve/status。
    /// </summary>
    /// <param name="action">操作类型：set=设置异常断点（默认）/ clear=清除 / observe=开启观察捕获 / unobserve=关闭观察捕获 / status=查看状态与已发生事件。</param>
    /// <param name="typeName">异常类型名（set 时可选，空=全部异常）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示。</returns>
    [McpServerTool]
    [Description("异常断点与异常观察（action 默认 set）：set=设置 first-chance 异常断点（typeName 空=全部异常停下；否则类型全名相等或以「.typeName」结尾才停，不匹配的跳过并在 debug_wait 提示），clear=清除断点（异常不再停下）；observe=开启异常观察捕获——按真实阶段(first-chance/user-first-chance/catch-handler/unhandled)记录类型/消息/位置证据到有界历史，**不暂停进程**，本会话预算 500 条、达上限自动停止；unobserve=停止观察；status=查看当前配置状态与已发生异常事件（当前状态与事件分离展示）。默认不暂停任何异常；观察到的事件也可在 debug_timeline 查看。")]
    public static async Task<string> DebugExceptions(
        [Description("操作类型：set=设置断点（默认）/ clear=清除断点 / observe=开启观察捕获 / unobserve=关闭观察捕获 / status=查看状态与已发生事件。")] string action = "set",
        [Description("异常类型名（set 用）：全名（System.DivideByZeroException）或短名（DivideByZeroException），忽略大小写；空 = 全部异常停下。")] string typeName = "",
        CancellationToken cancellationToken = default)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "" or "set":
                return await SetExceptions(typeName, cancellationToken);
            case "clear":
                return await ClearExceptions(cancellationToken);
            case "observe":
                return await ObserveExceptions(cancellationToken);
            case "unobserve":
                return await UnobserveExceptions(cancellationToken);
            case "status":
                return await StatusExceptions(cancellationToken);
            default:
                return $"未知的 action：{action}。合法取值为 set/clear/observe/unobserve/status。";
        }
    }

    /// <summary>
    /// 设置 first-chance 异常断点：进程后续抛匹配的异常时停下（typeName 空 = 全部异常停下；
    /// 否则异常类型全名与 typeName 相等或以「.typeName」结尾即命中，忽略大小写）。
    /// 不匹配的异常跳过不停，debug_wait 会提示跳过了哪些类型（防类型名写错静默空等）。
    /// 设好后 debug_continue，异常抛出时进程停，用 debug_wait/debug_frame（含 $exception）观察。
    /// </summary>
    /// <param name="typeName">异常类型名（全名如 System.DivideByZeroException 或短名 DivideByZeroException，忽略大小写）；缺省空 = 全部异常停下。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示。</returns>
    internal static async Task<string> SetExceptions(string typeName, CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";

        try
        {
            if (string.IsNullOrWhiteSpace(typeName))
                await active.Session.SetExceptionBreakpointAsync(null, cancellationToken);
            else
                await active.Session.SetExceptionBreakpointAsync(typeName.Trim(), cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_exceptions", typeName, "ok");
            return string.IsNullOrWhiteSpace(typeName)
                ? "已设异常断点：全部 first-chance 异常将停下进程。"
                : $"已设异常断点：异常类型全名与 {typeName.Trim()} 相等或以其结尾（短名，忽略大小写）时停下；不匹配的异常跳过并在 debug_wait 提示。";
        }
        catch (Exception ex)
        {
            return $"设异常断点失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 清除异常断点（异常不再停下进程）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示。</returns>
    internal static async Task<string> ClearExceptions(CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。";

        try
        {
            await active.Session.ClearExceptionBreakpointsAsync(cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_exceptions(action=clear)", "", "ok");
            return "已清除异常断点。";
        }
        catch (Exception ex)
        {
            return $"清除异常断点失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 开启异常观察捕获（Phase 04）：按真实回调阶段记录证据事件，**不暂停进程**；
    /// 本会话有界预算（达上限自动停止并可重新开启）。
    /// </summary>
    internal static async Task<string> ObserveExceptions(CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";

        try
        {
            await active.Session.SetExceptionCaptureAsync(true, cancellationToken);
            var cfg = await active.Session.GetExceptionConfigAsync(cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_exceptions(action=observe)", "", "ok");
            return $"已开启异常观察捕获：异常按阶段（first-chance/user-first-chance/catch-handler/unhandled）记录类型/消息/位置证据，不暂停进程；"
                + $"本会话预算 {cfg.CaptureLimit} 条（已达上限自动停止，可重新 observe）。事件经 debug_exceptions(action=status) 或 debug_timeline 查看。";
        }
        catch (Exception ex)
        {
            return $"开启异常观察失败：{ex.Message}";
        }
    }

    /// <summary>关闭异常观察捕获（停止记录；已记录事件保留在有界历史中）。</summary>
    internal static async Task<string> UnobserveExceptions(CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。";

        try
        {
            await active.Session.SetExceptionCaptureAsync(false, cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_exceptions(action=unobserve)", "", "ok");
            return "已关闭异常观察捕获（不再记录新事件；已记录事件仍可在 debug_exceptions(action=status) 查询）。";
        }
        catch (Exception ex)
        {
            return $"关闭异常观察失败：{ex.Message}";
        }
    }

    /// <summary>查看异常当前状态与已发生事件（分离展示；事件取自本会话有界事件历史）。</summary>
    internal static async Task<string> StatusExceptions(CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";

        try
        {
            var cfg = await active.Session.GetExceptionConfigAsync(cancellationToken);
            var history = active.Buffer.SnapshotHistory(out var evictedCount);
            RuntimeEvidence.RecordClr(active, "clr-exceptions", null, new
            {
                Configuration = cfg,
                EvictedEvents = evictedCount,
                Events = history.Where(e => e.Kind is DebugEventKind.ExceptionHit or DebugEventKind.ExceptionSkipped
                    or DebugEventKind.ExceptionObserved).ToArray()
            });
            var text = BuildStatusText(cfg, history, active.Buffer.CurrentState, active.Buffer.LastStop, evictedCount);
            if (!ReferenceEquals(active, DebugSessionService.Manager.Active))
                return "查询期间调试会话已更换，请重新查询异常状态。";
            DebugSessionService.Manager.Actions.Log("debug_exceptions(action=status)", "", "ok");
            return text;
        }
        catch (Exception ex)
        {
            return $"查询异常状态失败：{ex.Message}";
        }
    }

    /// <summary>
    /// status 纯渲染（确定性测试接缝）：上半「当前状态」（引擎真实开关 + 会话状态/停点）与
    /// 下半「已发生事件」（有界历史中的异常事件，旧→新、截尾 MaxStatusEvents）分离；
    /// </summary>
    internal static string BuildStatusText(ExceptionDebugConfig config, IReadOnlyList<DebugEvent> history,
        DebugSessionState state, StopContext? lastStop, long historyEvictedCount = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine("异常当前状态：");
        sb.AppendLine(config.FilterSet
            ? config.FilterTypeName is null
                ? "- 异常断点：已设置（全部 first-chance 异常将停下进程）"
                : $"- 异常断点：已设置（typeName={config.FilterTypeName}；匹配的 first-chance 异常停下，不匹配跳过并在 debug_wait 提示）"
            : "- 异常断点：未设置（默认不暂停任何异常）");
        sb.AppendLine(config.CaptureEnabled
            ? $"- 观察捕获：开启（按阶段记录证据、不暂停进程；已捕获 {config.CapturedCount}/{config.CaptureLimit}，达上限自动停止）"
            : config.CaptureLimitReached
                ? $"- 观察捕获：已达上限自动停止（已捕获 {config.CapturedCount}/{config.CaptureLimit}；debug_exceptions(action=observe) 可重新开启）"
                : "- 观察捕获：关闭（不记录异常事件；observe 开启后按阶段记录且不暂停进程）");
        sb.AppendLine($"- 会话状态：{DebugSessionTool.StateText(state)}");
        sb.AppendLine($"- 最近停点：{DebugSessionTool.StopText(lastStop)}");
        if (historyEvictedCount > 0)
            sb.AppendLine($"- 历史边界：事件缓冲已淘汰 {historyEvictedCount} 条；事件历史可能不完整，当前仅可查询仍保留记录");

        var events = history.Where(e => e.Kind is DebugEventKind.ExceptionHit
            or DebugEventKind.ExceptionSkipped or DebugEventKind.ExceptionObserved).ToList();
        if (events.Count == 0)
        {
            sb.Append("已发生事件：（无）——默认不记录；先 debug_exceptions(action=observe) 开启观察，或 action=set 设异常断点。");
        }
        else
        {
            var shown = Math.Min(events.Count, MaxStatusEvents);
            sb.AppendLine($"已发生事件（显示最近 {shown} 条 / 共 {events.Count} 条，本会话有界事件历史，旧→新）：");
            foreach (var e in events.TakeLast(MaxStatusEvents))
                sb.AppendLine(EventRow(e));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>单条异常事件行（阶段真实区分；证据读取失败显式带因，不吞不伪空）。</summary>
    private static string EventRow(DebugEvent e) => e.Kind switch
    {
        DebugEventKind.ExceptionHit when e.Payload is ExceptionHitPayload p =>
            $"[停下 {PhaseText(p.Phase)}] t={p.ThreadId} {p.ExceptionType}{MessageSuffix(p.Message)}{FrameSuffix(p.TopFrame)}{ErrorSuffix(p.EvidenceError)}",
        DebugEventKind.ExceptionSkipped when e.Payload is ExceptionSkippedPayload p =>
            $"[跳过 {PhaseText(p.Phase)}] t={p.ThreadId} {p.ExceptionType}{MessageSuffix(p.Message)}（过滤器不匹配，不停进程）{ErrorSuffix(p.EvidenceError)}",
        DebugEventKind.ExceptionObserved when e.Payload is ExceptionObservedPayload p =>
            $"[观察 {PhaseText(p.Phase)}] t={p.ThreadId} {p.ExceptionType}{MessageSuffix(p.Message)}{FrameSuffix(p.TopFrame)}{ErrorSuffix(p.EvidenceError)}",
        _ => e.Kind.ToString(),
    };

    private static string PhaseText(ExceptionPhase phase) => phase switch
    {
        ExceptionPhase.FirstChance => "first-chance",
        ExceptionPhase.UserFirstChance => "user-first-chance",
        ExceptionPhase.CatchHandlerFound => "catch-handler",
        ExceptionPhase.Unhandled => "unhandled",
        _ => phase.ToString(),
    };

    private static string MessageSuffix(string? message)
        => string.IsNullOrEmpty(message) ? "" : ": " + message;

    private static string FrameSuffix(FrameLocation? top) => top is null ? " @ ?" : $" @ {top}";

    private static string ErrorSuffix(string? error) => error is null ? "" : $"（证据读取失败：{error}）";
}
