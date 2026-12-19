using DotNetDebugger.Session;
using DotNetDebugger.Session.Models;
using DotNetDebuggerMcp.Configuration;
using DotNetDebuggerMcp.RuntimeHistory;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;

using System.ComponentModel;
using System.Text;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 调试会话管理工具：启动/附加/断开 .NET 进程进行动态调试，查询会话状态。
/// 控制工具异步返回（带默认超时），停点信息经 debug_wait/debug_frame 查询。
/// </summary>
[McpServerToolType]
public static class DebugSessionTool
{
    /// <summary>
    /// 启动并附加一个 .NET 进程进行调试（返回时已附加；可解析入口的目标已运行到 Main 入口点首指令前停住）。
    /// 返回会话 id 与实际生效工作目录；agent 设断点后 debug_continue——目标无需任何启动配合。
    /// 入口不可解析的目标回退为附加后冻结于启动期。实时状态经 debug_wait 查询。
    /// </summary>
    /// <param name="commandLine">目标可执行文件路径（可含参数，空格分隔），相对当前工作目录（必填）。</param>
    /// <param name="timeoutSeconds">等待目标 CLR 启动的秒数上限，默认 30。</param>
    /// <param name="workingDirectory">目标进程工作目录（默认空=目标 exe 所在目录，对齐手动启动 exe）。</param>
    /// <param name="environment">附加环境变量（KEY=VALUE 多行或分号分隔，默认空=继承 server 环境）。</param>
    /// <param name="agent">是否同时请求 Startup Hook 自动接入运行时 UI Agent（默认 false=纯 CLR 调试不变）。</param>
    /// <param name="cancellationToken">取消令牌（MCP 客户端取消调用时由框架注入）。</param>
    /// <returns>中文结果提示（会话 id、实际工作目录与初始冻结说明）或错误提示。</returns>
    [McpServerTool]
    [Description("启动并附加 .NET 进程。可解析托管入口时自动运行到入口，冻结在 Main 前（尚未执行首条指令，启动钩子可能已执行），可用 debug_frame 直接读栈。入口停顿失败则启动报错，入口不可解析时冻结在启动期。返回会话 id 和工作目录。设断点后用 debug_continue 运行，待绑定项在模块加载时尝试绑定，可用 debug_breakpoint(action=list) 核对；用 debug_wait 和 debug_frame 确认实际命中。agent=true 时请求 Startup Hook 自动接入 UI Agent（默认 false，不等待 Agent Ready，预检失败只附诊断）。已通过 NuGet 显式接入的运行中应用直接用 ui_instances 发现，需要调试时用 debug_attach。")]
    public static async Task<string> DebugLaunch(
        [Description("目标可执行文件路径（可含参数，如 DebugTarget.exe 3 8；支持带引号路径与 dotnet <dll>），相对当前工作目录（必填）。")] string commandLine,
        [Description("CLR 启动和入口停顿共用的等待预算（秒），默认 30。已开始的原生附加和清理可能使实际耗时超过预算。")] int timeoutSeconds = 30,
        [Description("目标进程工作目录（默认空=目标 exe/dll 所在目录——对齐手动启动，目标产物写自己目录）。可显式传目录覆盖（如 Web 应用传其 bin 或 publish 目录）。")] string workingDirectory = "",
        [Description("附加环境变量，KEY=VALUE 多行或分号分隔（默认空=继承 server 环境）。DOTNET_STARTUP_HOOKS 路径列表须单独一行，保留列表内分号。")] string environment = "",
        [Description("是否请求 Startup Hook 自动接入 .NET 8+ WPF/Avalonia UI Agent。默认 false，不影响应用自身的 NuGet 显式接入。预检失败只返回诊断，目标仍正常启动/调试。")] bool agent = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return "请指定目标可执行文件路径（commandLine 必填）。";

        using var injection = agent
            ? StartupAgentInjection.PrepareForCommandLine(
                commandLine, workingDirectory, environment, StartupAgentLaunch.ResolveHookPath())
            : null;
        try
        {
            var active = await DebugSessionService.Manager.LaunchAndAttachAsync(
                commandLine,
                configureStartInfo: injection is null
                    ? (Action<System.Diagnostics.ProcessStartInfo>?)null
                    : psi => injection.Configure(psi),
                onProcessStarted: injection is null
                    ? (Action<System.Diagnostics.Process>?)null
                    : process => injection.Bind(process),
                timeoutSeconds: timeoutSeconds,
                workingDirectory: workingDirectory,
                environment: environment,
                ct: cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_launch", commandLine, "ok");
            var text = $"已启动并附加调试会话。目标 pid={active.ProcessId}：{commandLine}。会话 id={active.Session.SessionId}。工作目录：{active.WorkingDirectory}。" +
                       (active.InitialEntryStopSerial != 0
                           ? "进程已停在 Main 入口点首指令前；用 debug_breakpoint(action=set) 下断点后 debug_continue 运行（返回待绑定的断点须等模块加载绑定）。"
                           : "进程已冻结在启动期（入口点不可解析的回退状态）；用 debug_breakpoint(action=set) 下断点后 debug_continue 运行。");
            return injection is null ? text : text + Environment.NewLine + injection.Describe("目标仍按纯调试启动。");
        }
        catch (Exception ex)
        {
            return $"启动调试失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 附加到已运行的 .NET 进程进行调试。返回会话 id 与初始状态；后续经 debug_* 工具控制。
    /// </summary>
    /// <param name="processId">目标进程 id（必填）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示或错误提示。</returns>
    [McpServerTool]
    [Description("附加到已运行的 .NET 进程进行调试（不运行到入口点，直接冻结在附加时刻的执行点）。返回目标 pid、会话 id 与初始状态；冻结期间即可直接读栈（debug_frame 缺省列全部线程）。可设断点后 debug_continue 运行至停点（返回待绑定的断点须等模块加载绑定）。若已有活动会话会拒绝（请先 debug_session(action=disconnect)）。")]
    public static async Task<string> DebugAttach(
        [Description("目标进程 id（必填）。")] int processId,
        CancellationToken cancellationToken = default)
    {
        if (processId <= 0)
            return "请指定目标进程 id（processId 必填，正整数）。";

        try
        {
            var active = await DebugSessionService.Manager.AttachAsync(processId, cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_attach", $"pid={processId}", "ok");
            return $"已附加调试会话。目标 pid={processId}。会话 id={active.Session.SessionId}。当前状态：{StateText(active.Buffer.CurrentState)}。" +
                   "用 debug_wait 查询状态；用 debug_breakpoint(action=set) 下断点后 debug_continue 运行。";
        }
        catch (Exception ex)
        {
            DebugSessionService.Manager.Actions.Log("debug_attach", $"pid={processId}", $"fail: {ex.Message}");
            return DescribeAttachFailure(ex);
        }
    }

    /// <summary>
    /// 把附加失败异常转成对 agent 可操作的中文提示：已知的「已被占用/权限」类错误给出恢复路径，
    /// 未识别错误保留原文（不吞信息）。纯函数，可单测。
    /// </summary>
    internal static string DescribeAttachFailure(Exception ex)
    {
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
        {
            var code = unchecked((ClrDebug.HRESULT)cause.HResult);
            if (code == ClrDebug.HRESULT.CORDBG_E_DEBUGGER_ALREADY_ATTACHED)
                return "附加调试失败：目标进程已被调试器附加。请核实调试器身份，本宿主的会话可用 debug_session(action=disconnect) 断开。";
            if (code == ClrDebug.HRESULT.E_ACCESSDENIED)
                return $"附加调试失败：访问被拒绝，请检查目标进程权限。{ex.Message}";
        }
        return $"附加调试失败：{ex.Message}";
    }

    /// <summary>
    /// 调试会话收尾统一入口：按 action 分派到 disconnect/terminate/reset。
    /// </summary>
    /// <param name="action">操作类型：disconnect/terminate/reset。</param>
    /// <param name="exitCode">目标进程退出码（仅 terminate）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示。</returns>
    [McpServerTool]
    [Description("调试会话收尾（action 必填）：disconnect=断开调试、目标继续独立运行 / terminate=强制结束目标进程（默认退出码 0）/ reset=撤销会话并尝试断开，不杀目标。reset 后书签已移除，若释放未确认，须核对原目标状态，不可据无会话推断断开成功。")]
    public static async Task<string> DebugSession(
        [Description("操作类型：disconnect / terminate / reset（必填）。")] string action,
        [Description("目标进程退出码（仅 terminate，默认 0）。")] int exitCode = 0,
        CancellationToken cancellationToken = default)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "disconnect":
                return await DebugDisconnect(cancellationToken);
            case "terminate":
                return await DebugTerminate(exitCode, cancellationToken);
            case "reset":
                return await DebugReset(cancellationToken);
            default:
                return $"未知的 action：{action}。合法取值为 disconnect/terminate/reset。";
        }
    }

    /// <summary>
    /// 断开当前调试会话（目标进程继续独立运行）。无活动会话返回提示。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示。</returns>
    internal static async Task<string> DebugDisconnect(CancellationToken cancellationToken = default)
    {
        if (DebugSessionService.Manager.Active is null)
            return "当前无活动调试会话。";
        try
        {
            await DebugSessionService.Manager.CloseAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            DebugSessionService.Manager.Actions.Log("debug_session(action=disconnect)", "", $"fail: {ex.Message}");
            return $"断开调试会话失败：{ex.Message}";
        }
        DebugSessionService.Manager.Actions.Log("debug_session(action=disconnect)", "", "ok");
        return "已断开调试会话（目标进程继续独立运行）。若目标随后不响应，可能是外部因素（外部调试器残留附加 / NtSuspendProcess / 系统挂起）——可重启目标恢复。";
    }

    /// <summary>
    /// 强制释放当前调试会话（不杀目标进程）：用于会话书签与引擎状态不一致、disconnect 失败残留时收口。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示。</returns>
    [Description("强制释放当前调试会话（**不杀目标进程**，目标继续独立运行）。用于 debug_session(action=disconnect) 失败、或会话书签与引擎状态不一致（报无会话但仍附加）时收口。与 debug_session(action=terminate) 不同：本工具不结束目标进程。注意：若目标被外部调试器残留附加，本工具无法解除（需重启目标）。")]
    public static async Task<string> DebugReset(CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。";
        var pid = active.ProcessId;
        await DebugSessionService.Manager.ForceResetAsync(cancellationToken);
        DebugSessionService.Manager.Actions.Log("debug_session(action=reset)", $"pid={pid}", "ok");
        return $"已强制释放调试会话（pid={pid}，目标进程继续独立运行）。";
    }

    /// <summary>
    /// 终止当前调试会话的目标进程（强制结束，非正常退出）并关闭会话。无活动会话返回提示。
    /// </summary>
    /// <param name="exitCode">目标进程退出码（默认 0）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示。</returns>
    [Description("终止当前调试会话的目标进程（强制结束，非正常退出）并关闭调试会话。用于调试/验证结束后收口——debug_session(action=disconnect) 只断开调试、目标进程继续独立运行；本工具直接结束目标。")]
    public static async Task<string> DebugTerminate(
        [Description("目标进程退出码（默认 0）。")] int exitCode = 0,
        CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null)
            return "当前无活动调试会话。";
        var pid = active.ProcessId;
        try
        {
            var terminated = await DebugSessionService.Manager.TerminateAsync(exitCode, cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_session(action=terminate)", $"pid={pid} exitCode={exitCode}", terminated ? "ok" : "会话已变更");
            return terminated
                ? $"已终止目标进程 pid={pid}（exitCode={exitCode}）并关闭调试会话。"
                : "终止时活动会话已变更（可能已被其它操作关闭）。";
        }
        catch (Exception ex)
        {
            return $"终止目标进程失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 列出当前调试会话已加载的模块（短名 + 磁盘路径）。无活动会话返回提示。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>模块列表文本或提示。</returns>
    [McpServerTool]
    [Description("列出当前调试会话已加载的模块（短名 + 磁盘路径）。用于确认目标程序集是否已加载（断点待绑定/行断点定位排障）——行/成员/源码行断点定位要求模块已加载。")]
    public static async Task<string> DebugModules(CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null)
            return "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";

        try
        {
            var modules = await active.Session.GetModulesAsync(cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_modules", "", $"{modules.Count} 模块");
            if (modules.Count == 0)
                return "当前会话未登记已加载模块（可能 CLR 尚未加载目标程序集——先 debug_continue 再试）。";
            var sb = new StringBuilder($"已加载模块（{modules.Count}）:");
            foreach (var m in modules)
                sb.AppendLine().Append($"  {m.Name}  {m.Path}");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"读模块列表失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 查询当前调试会话状态（有无活动会话、会话状态、最近停点）。立即返回，不等停。
    /// 停点时默认附反编译视图上下文（行号=decompile 输出行号；contextLines=0 关闭）。
    /// </summary>
    /// <param name="active">查询入口确定的活动调试会话。</param>
    /// <param name="contextLines">停点上下文行数预算，默认见 AppConfig（100），0=不附。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>会话摘要文本。</returns>
    [Description("查询当前调试会话状态：有无活动会话、会话状态（Running/Stopped/Exited…）、最近停点现场（断点/异常/单步）。立即返回，不等停；进程停在断点时先调此工具确认 Stopped 再 debug_frame。停点时默认附反编译视图上下文（当前语句周边代码，行号=decompile 输出行号，contextLines 可调/0 关闭）。")]
    internal static async Task<string> DebugState(
        ActiveDebugSession active,
        [Description(ToolParameterText.ContextLinesParam)] int contextLines = AppConfig.DefaultStopContextBudgetLines,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var buffer = active.Buffer;
        var state = buffer.CurrentState;
        var stop = buffer.LastStop;
        RuntimeEvidence.RecordClr(active, "clr-state", null, new { State = state, Stop = stop });
        var lines = new List<string>
        {
            $"目标 pid: {active.ProcessId}，会话 id={active.Session.SessionId}",
            $"会话状态: {StateText(state)}",
            $"最近停点: {StopText(stop)}",
        };
        var context = state == DotNetDebugger.Engine.Models.DebugSessionState.Stopped
            ? await StopContextRenderer.RenderAsync(active, contextLines, cancellationToken)
            : null;
        if (context is not null) lines.Add(context);
        var traces = TracesText(active);
        if (traces is not null) lines.Add(traces);
        var conditionFailures = ConditionFailuresText(buffer);
        if (conditionFailures is not null) lines.Add(conditionFailures);
        var skipped = SkippedExceptionsText(buffer);
        if (skipped is not null) lines.Add(skipped);
        // V3 顺手项：Exited 退出码直达（launch 输出缓冲的 [进程已退出 exitCode=N] 标记仍在 debug_output/debug_wait 可见）
        if (buffer.CurrentState == DotNetDebugger.Engine.Models.DebugSessionState.Exited)
            lines.Add(active.IsAttach
                ? "（attach 会话：退出码不可得——ICorDebug 不提供，目标独立于调试器退出）"
                : active.ExitCode is { } ec ? $"（目标已退出：exitCode={ec}）" : "（目标已退出）");
        // attach 即成功提示：attach 到长活目标且进程在跑——不看起来像卡住（对照 DebugMCP waitForDebugSessionReady 五态）
        if (active.IsAttach && buffer.CurrentState == DotNetDebugger.Engine.Models.DebugSessionState.Running)
            lines.Add("attach 会话：已附加成功，进程继续独立运行（无停点不会自行停下）；设断点后 debug_continue/debug_wait 等待命中。");
        // 初始冻结态（attach/launch 后、尚未 continue）：进程已停住全局、栈可直接读——不必先 debug_continue
        if (DebugInspectTool.IsFrozenReadableState(buffer.CurrentState))
            lines.Add("进程处于初始冻结态（非运行中）——可直接读栈（debug_frame 缺省列全部线程）；debug_continue 后运行至断点停下。");
        // launch 运行到入口的初始停顿：状态为 Stopped 且停点序号与入口停点一致（入口断点已摘除）——同属初始冻结可读。
        else if (buffer.CurrentState == DotNetDebugger.Engine.Models.DebugSessionState.Stopped
                 && DebugInspectTool.IsInitialEntryStop(active))
            lines.Add("进程已停在入口点（初始冻结于 Main 前）——可直接读栈；设断点后 debug_continue 运行至断点停下。");
        DebugSessionService.Manager.Actions.Log("debug_state", "", string.Join("; ", lines));
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>取走并格式化「断点条件求值失败」反馈（P7；无则 null）。消费式：每次调用清零。</summary>
    internal static string? ConditionFailuresText(SessionEventBuffer buffer)
    {
        var (count, breakpointId, lastError) = buffer.ConsumeConditionFailures();
        return count > 0
            ? $"断点 {breakpointId} 条件求值未通过 {count} 次（已放行不停止；最后错误：{lastError}）——条件引用的变量/字段在该命中点不可见或非布尔，请检查条件或改用 hitCount。"
            : null;
    }

    /// <summary>取走并格式化「期间被过滤器跳过的异常」反馈（无则 null）。消费式：每次调用清零。</summary>
    internal static string? SkippedExceptionsText(SessionEventBuffer buffer)
    {
        var (count, lastType) = buffer.ConsumeSkippedExceptions();
        return count > 0 ? $"期间跳过 {count} 个不在过滤范围的异常（如 {lastType}）。" : null;
    }

    /// <summary>取走并格式化 trace 轨迹（P5；无则 null）。消费式：读走即清，防重复吐给 agent。</summary>
    internal static string? TracesText(ActiveDebugSession active)
    {
        var traces = active.Buffer.ConsumeTraces(out var dropped);
        if (traces.Count == 0) return null;
        RuntimeEvidence.RecordClr(active, "clr-trace", null, new { Traces = traces, Dropped = dropped });
        return RenderTraceBlock(traces, dropped);
    }

    /// <summary>将已采集的 trace 轨迹按时间顺序显示。</summary>
    internal static string RenderTraceBlock(IReadOnlyList<DotNetDebugger.Engine.Models.TraceHitPayload> traces, int dropped)
    {
        var sb = new System.Text.StringBuilder();
        var index = 0;
        foreach (var t in traces)
        {
            index++;
            sb.Append($"{Environment.NewLine}  [{index}] {t.UtcTimestamp.LocalDateTime:HH:mm:ss.fff} id={t.BreakpointId} top={t.TopFrame?.ToString() ?? "?"}");
            foreach (var v in t.Variables)
                sb.Append($"{Environment.NewLine}      [{v.Scope}] {v.Name ?? $"slot{v.Slot}"} = {v.Display}");
        }
        var header = $"trace 轨迹（{traces.Count} 条，旧→新{(dropped > 0 ? $"；因环形上限已丢弃最早 {dropped} 条" : "")}）";
        return header + ":" + sb;
    }

    internal static string StateText(DotNetDebugger.Engine.Models.DebugSessionState state) => state switch
    {
        DotNetDebugger.Engine.Models.DebugSessionState.None => "未就绪（会话刚建立，事件缓冲尚未追上——用 debug_wait 查询最新状态）",
        DotNetDebugger.Engine.Models.DebugSessionState.Running => "运行中 (Running)",
        DotNetDebugger.Engine.Models.DebugSessionState.Stopped => "已停止 (Stopped，停在断点/异常/单步)",
        DotNetDebugger.Engine.Models.DebugSessionState.Exited => "已退出 (Exited)",
        DotNetDebugger.Engine.Models.DebugSessionState.Detached => "已断开 (Detached)",
        DotNetDebugger.Engine.Models.DebugSessionState.Launching => "启动中 (Launching，等待 CLR 初始化完成，进程尚冻结)",
        DotNetDebugger.Engine.Models.DebugSessionState.Attaching => "已附加 (Attaching，进程已冻结待放行，可设断点后 debug_continue；launch 冻结在 Main 前，attach 冻结在附加时刻的执行点)",
        _ => state.ToString(),
    };

    internal static string StopText(StopContext? stop)
    {
        if (stop is null) return "（无）";
        var text = $"{stop.Kind} thread={stop.ThreadId} top={stop.TopFrame} reason={stop.Reason}";
        if (!string.IsNullOrEmpty(stop.Message))
            text += $" message=\"{stop.Message}\"";
        return text;
    }
}
