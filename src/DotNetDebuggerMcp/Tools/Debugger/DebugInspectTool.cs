using DotNetDebugger.Engine.Models;
using DotNetDebugger.Session;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.RuntimeHistory;
using ModelContextProtocol.Server;

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 调试观察工具：进程停时读调用栈/线程列表/局部变量。查询立即返回；进程运行中读栈会得到提示。
/// </summary>
[McpServerToolType]
public static class DebugInspectTool
{
    /// <summary>
    /// 一次读取停点现场：调用栈 + 当前帧变量（合并原 debug_frame 与 debug_frame）。
    /// </summary>
    /// <param name="threadId">线程 id；缺省 0 = 用最近停点线程。</param>
    /// <param name="all">列出全部托管线程的调用栈（默认 false）。</param>
    /// <param name="names">变量名白名单（逗号分隔，忽略大小写，默认空=全量）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>调用栈 + 变量文本或错误提示。</returns>
    [McpServerTool]
    [Description("一次读取停点现场：调用栈 + 当前帧变量。缺省读最近停点线程；threadId 指定线程；all=true 或初始冻结态列全部托管线程的栈。names 为变量名白名单（逗号分隔，忽略大小写，空=全量）；异常停点可用 $exception 查看异常对象。停在 async 状态机帧读不到栈时改用 debug_breakpoint(action=set) typeName+line。")]
    public static async Task<string> DebugFrame(
        [Description("线程 id；缺省 0 = 用最近停点线程。")] int threadId = 0,
        [Description("列出全部托管线程的调用栈（默认 false=只读单线程；初始冻结态自动启用）。")] bool all = false,
        [Description("变量名白名单（逗号分隔，忽略大小写，默认空=全量）。")] string names = "",
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireReadable(out var active, out var error)) return error;

        var stop = active.Buffer.LastStop;
        var tid = threadId > 0 ? threadId : active.Buffer.StoppedThreadId;
        var stack = await ReadStackAsync(active, tid, all, cancellationToken);
        if (active.Buffer.CurrentState != DebugSessionState.Stopped || !ReferenceEquals(active.Buffer.LastStop, stop)
            || !ReferenceEquals(DebugSessionService.Manager.Active, active))
            return stack + Environment.NewLine + "变量：当前停点不可读或已变化，请重新读取。";

        var variables = await ReadVariablesAsync(active, tid, names, cancellationToken);
        return stack + Environment.NewLine + variables;
    }

    /// <summary>
    /// 读取调用栈（进程需停在断点/异常/单步）。缺省读最近停点线程；threadId 指定时读该线程。
    /// 每帧输出 类型.方法 [token]，附位置（模块!token+ILoffset，仅当类型/方法名缺失时）。
    /// </summary>
    /// <param name="threadId">线程 id；缺省 0 = 用最近停点线程。</param>
    /// <param name="all">列出全部托管线程的调用栈（默认 false）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>调用栈文本或错误提示。</returns>
    [Description("读取调用栈（进程需停在断点/异常/单步，或处于 attach/launch 后的初始冻结态）。每帧输出 类型.方法 [token]（解析失败降级为 模块!token+ILoffset）。缺省读最近停点线程；threadId 指定时读该线程；all=true 或进程处于初始冻结态（无停点线程）时列出全部托管线程的栈（死锁/卡死排查）。停在编译器生成的 async 状态机帧时可能读不到栈（返回空栈提示）——此时改用 debug_breakpoint(action=set) typeName+line 断还原源码的 await 行。")]
    internal static Task<string> DebugStack(
        [Description("线程 id；缺省 0 = 用最近停点线程（初始冻结态下无此线程则列全部线程）。")] int threadId = 0,
        [Description("列出全部托管线程的调用栈（默认 false=只读单线程；初始冻结态自动启用）。死锁/卡死排查用。")] bool all = false,
        CancellationToken cancellationToken = default)
        => TryRequireReadable(out var active, out var error)
            ? ReadStackAsync(active, threadId > 0 ? threadId : active.Buffer.StoppedThreadId, all, cancellationToken)
            : Task.FromResult(error);

    private static async Task<string> ReadStackAsync(ActiveDebugSession active, int tid, bool all, CancellationToken cancellationToken)
    {
        // 冻结态（Attaching/Launching/None）或显式 all 时：无单一停点线程，列全部线程
        var listAll = all || tid <= 0;
        try
        {
            if (listAll) return await RenderAllThreadsAsync(active, cancellationToken);

            var frames = await active.Session.GetStackFramesAsync(tid, cancellationToken);
            RuntimeEvidence.RecordClr(active, "clr-stack", tid.ToString(System.Globalization.CultureInfo.InvariantCulture), frames);
            if (frames.Count == 0) return "调用栈为空（可能停在非托管/无 IL 帧处；async 状态机帧亦常见）。";
            DebugSessionService.Manager.Actions.Log("debug_stack", $"thread={tid}", $"{frames.Count} 帧");
            return $"调用栈（thread={tid}，{frames.Count} 帧）:{Environment.NewLine}{string.Join(Environment.NewLine, frames.Select(RenderFrame))}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return $"读调用栈失败：{ex.Message}";
        }
    }

    /// <summary>列全部托管线程的调用栈（冻结态缺省 / all=true；各线程读不到帧给占位、不整体失败）。</summary>
    private static async Task<string> RenderAllThreadsAsync(DotNetDebugger.Session.ActiveDebugSession active, CancellationToken ct)
    {
        var threads = await active.Session.GetThreadsAsync(ct);
        RuntimeEvidence.RecordClr(active, "clr-threads", null, threads);
        if (threads.Count == 0) return "未读到托管线程（进程可能未就绪或已退出）。";
        var sb = new StringBuilder($"调用栈（全部线程，共 {threads.Count} 个）:");
        var total = 0;
        foreach (var t in threads)
        {
            IReadOnlyList<DotNetDebugger.Engine.Models.DebugStackFrame> frames;
            try
            {
                frames = await active.Session.GetStackFramesAsync(t.ThreadId, ct);
                RuntimeEvidence.RecordClr(active, "clr-stack", t.ThreadId.ToString(System.Globalization.CultureInfo.InvariantCulture), frames);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { frames = []; }
            sb.AppendLine().Append($"  thread {t.ThreadId}（{frames.Count} 帧）");
            if (frames.Count == 0) sb.Append("    （该线程无 IL 帧/不可读）");
            else foreach (var f in frames) sb.AppendLine().Append("  " + RenderFrame(f));
            total += frames.Count;
        }
        DebugSessionService.Manager.Actions.Log("debug_stack", "all", $"{threads.Count} 线程 / {total} 帧");
        return sb.ToString();
    }

    private static string RenderFrame(DotNetDebugger.Engine.Models.DebugStackFrame f)
    {
        var loc = f.Location;
        // 仅当类型名与方法名都解析出才组合真名（单侧成功会拼出 "Ns.Foo." / ".Bar" 残形）
        var name = f.TypeName is not null && f.MethodName is not null ? $"{f.TypeName}.{f.MethodName}" : null;
        // C④：类型名是编译器生成的 async 状态机（Ns.Outer+<Foo>d__N）时，在帧名上标注原 async 方法并归一化方法名。
        if (name is not null && StateMachineFrameHelper.TryParseStateMachine(f.TypeName!) is { } sm)
            name = $"{f.TypeName} (状态机 {sm.MethodName}).{f.MethodName}";
        var tokenSuffix = $"  [{loc.MethodTokenText}]"; // token 保留，供 debug_breakpoint(action=set) 下断点
        var pos = $"{loc.ModuleName}!{loc.MethodTokenText}+0x{loc.IlOffset:x}";
        return $"  {f.FrameIndex}: {name ?? pos}{tokenSuffix}";
    }

    /// <summary>
    /// 列出被调试进程的托管线程。返回线程 id 列表。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>线程列表文本。</returns>
    [McpServerTool]
    [Description("列出被调试进程的托管线程（线程 id）。")]
    public static async Task<string> DebugThreads(CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。";

        try
        {
            var threads = await active.Session.GetThreadsAsync(cancellationToken);
            RuntimeEvidence.RecordClr(active, "clr-threads", null, threads);
            var lines = threads.Select(t => $"  thread {t.ThreadId}").ToList();
            DebugSessionService.Manager.Actions.Log("debug_threads", "", $"{threads.Count} 线程");
            return $"托管线程（{threads.Count}）:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return $"读线程列表失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 读取栈顶帧的局部变量与参数（进程需停）。names 白名单（逗号分隔，空=全量）按展示名精确忽略大小写过滤；
    /// 输出每个局部变量/参数的值（v1 标量），异常停点额外返回 $exception 节（当前异常对象：类型/Message/一级字段）。
    /// </summary>
    /// <param name="threadId">线程 id；缺省 0 = 用最近停点线程。</param>
    /// <param name="names">按名白名单（逗号分隔，空=全量）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>变量文本或错误提示。</returns>
    [Description("读取栈顶帧的局部变量与参数（进程需停）；异常停点额外返回 $exception 节（当前异常对象：类型/Message/一级字段）。")]
    internal static Task<string> DebugVariables(
        [Description("线程 id；缺省 0 = 用最近停点线程。")] int threadId = 0,
        [Description("按名白名单（逗号分隔，空=全量）。精确忽略大小写匹配 局部/参数名（无符号名用 slotN）与 $exception；最多 50 项；未知名会在返回中列出可用名。")] string names = "",
        CancellationToken cancellationToken = default)
        => TryRequireStopped(out var active, out var error)
            ? ReadVariablesAsync(active, threadId > 0 ? threadId : active.Buffer.StoppedThreadId, names, cancellationToken)
            : Task.FromResult(error);

    private static async Task<string> ReadVariablesAsync(ActiveDebugSession active, int tid, string names,
        CancellationToken cancellationToken)
    {
        if (tid <= 0) return "无停点线程可读（先 debug_continue 运行至断点停下）。";

        var requested = SplitNames(names);
        if (requested is { Count: > MaxNamesWhitelist })
            return $"names 项数 {requested.Count} 超上限 {MaxNamesWhitelist}——请缩小白名单或用空 names 取全量。";

        try
        {
            var vars = await active.Session.GetVariablesAsync(tid, cancellationToken);
            RuntimeEvidence.RecordClr(active, "clr-variables", tid.ToString(System.Globalization.CultureInfo.InvariantCulture), vars);
            var (lines, hits) = BuildVariablesLines(vars, requested);
            var detail = requested is not null ? $"thread={tid}，names={requested.Count}" : $"thread={tid}";
            DebugSessionService.Manager.Actions.Log("debug_variables", detail, "ok");
            var header = $"局部变量/参数（thread={tid}";
            if (requested is not null) header += $"，白名单 {requested.Count} 项 → 命中 {hits} 项";
            header += "）";
            return $"{header}:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return $"读变量失败：{ex.Message}";
        }
    }

    /// <summary>DB2 names 白名单项数上限（防 agent 传整帧当白名单，逼其用空 names 取全量）。</summary>
    internal const int MaxNamesWhitelist = 50;

    /// <summary>
    /// 解析 names 白名单：空/空白=null（全量模式）；否则按逗号 split、trim、忽略空项、忽略大小写去重。
    /// </summary>
    internal static List<string>? SplitNames(string names)
    {
        if (string.IsNullOrWhiteSpace(names)) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in names.Split(','))
        {
            var t = raw.Trim();
            if (t.Length > 0 && seen.Add(t)) result.Add(t);
        }
        return result;
    }

    /// <summary>按展示名匹配（DB2）：有符号名按名、无符号名按 slot{Slot}，精确忽略大小写。
    /// $exception 伪变量 Name="$exception" 即其展示名，按名命中无需特判。</summary>
    internal static bool MatchName(DotNetDebugger.Engine.Models.DebugVariable v, List<string> requested)
    {
        var display = v.Name ?? $"slot{v.Slot}";
        foreach (var r in requested)
            if (string.Equals(r, display, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// 同名变量可以出现在多个作用域。白名单返回所有命中，并用当前帧名称解释未命中的条目。
    /// </summary>
    internal static (List<string> Lines, int Hits) BuildVariablesLines(
        IReadOnlyDictionary<string, IReadOnlyList<DotNetDebugger.Engine.Models.DebugVariable>> vars,
        List<string>? requested)
    {
        var lines = new List<string>();
        var hits = 0;

        if (requested is null)
        {
            foreach (var (scope, list) in vars)
            {
                lines.Add($"[{scope}]");
                foreach (var v in list)
                    lines.Add(RenderVariable(v, depth: 1));
            }
            return (lines, hits);
        }

        var available = new List<string>();                              // 各作用域顶层展示名（不含值）
        var availableSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (scope, list) in vars)
        {
            foreach (var v in list)
            {
                var display = v.Name ?? $"slot{v.Slot}";
                if (availableSeen.Add(display)) available.Add(display);
            }
            var wanted = list.Where(v => MatchName(v, requested)).ToList();
            if (wanted.Count == 0) continue;
            lines.Add($"[{scope}]");
            foreach (var v in wanted)
            {
                hits++;
                lines.Add(RenderVariable(v, depth: 1));
            }
        }

        var missing = requested.Where(r => !availableSeen.Contains(r)).ToList();
        if (missing.Count > 0)
        {
            var namesText = available.Count > 0 ? $"当前帧可用名：{string.Join("、", available)}——" : "当前帧无可用名——";
            lines.Add($"未找到：{string.Join("、", missing)}（{namesText}白名单需精确匹配，忽略大小写）。");
        }
        return (lines, hits);
    }

    /// <summary>递归显示引擎实际读取的变量和子项。</summary>
    internal static string RenderVariable(DotNetDebugger.Engine.Models.DebugVariable v, int depth)
    {
        var indent = new string(' ', depth * 2);
        var line = $"{indent}{v.Name ?? $"slot{v.Slot}"} = {v.Value.Display}";
        if (v.Value.Children is not { } children) return line;
        foreach (var c in children)
            line += Environment.NewLine + RenderVariable(c, depth + 1);
        return line;
    }

    /// <summary>
    /// 前置校验：存在活动调试会话且进程处于 Stopped（断点/异常/单步停点）。
    /// 返回 false 时 <paramref name="active"/> 为 null、<paramref name="error"/> 带中文提示（调用方直接返回该提示）。
    /// debug_set 等等停点读取类工具共用（**含写内存**——冻结态不放行）。
    /// </summary>
    internal static bool TryRequireStopped(
        [NotNullWhen(true)] out DotNetDebugger.Session.ActiveDebugSession? active,
        [NotNullWhen(false)] out string? error)
    {
        active = DebugSessionService.Manager.Active;
        if (active is null)
        {
            error = "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";
            return false;
        }
        if (active.Buffer.CurrentState != DebugSessionState.Stopped)
        {
            error = "进程未停在断点/异常（当前非 Stopped 状态）。先 debug_continue 运行至断点停下，再读栈/变量。";
            return false;
        }
        if (IsInitialEntryStop(active))
        {
            // launch 的入口停顿是内部同步点（非用户停点）：栈顶帧是 Main 入口而非业务现场，
            // 求值/读值/写值须等用户断点命中后才有意义，与旧「初始同步点非停点」契约一致。
            error = "进程未停在断点/异常（launch 初始停在入口点、尚未命中业务停点）。先 debug_continue 运行至断点停下，再读栈/变量。";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>
    /// **仅 <c>debug_frame</c> 用**的前置校验：会话存在且进程**可读栈**——停点态（Stopped）或 attach/launch 后的**初始冻结态**
    /// （None/Attaching/Launching，引擎已停住全局）。冻结态下**没有停点线程**，故 <c>debug_frame</c> 必须列全部线程；
    /// 需要「某线程栈顶帧」的工具（variables/evaluate/object/读值）**不得**用它——冻结态给不出栈顶帧，放行只会产出
    /// 半截提示（回归 <c>DebugObject_DrillTree_...AndNotStopped</c>）。
    /// </summary>
    internal static bool TryRequireReadable(
        [NotNullWhen(true)] out DotNetDebugger.Session.ActiveDebugSession? active,
        [NotNullWhen(false)] out string? error)
    {
        active = DebugSessionService.Manager.Active;
        if (active is null)
        {
            error = "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";
            return false;
        }
        if (active.Buffer.CurrentState == DebugSessionState.Stopped || IsFrozenReadableState(active.Buffer.CurrentState))
        {
            error = null;
            return true;
        }
        error = "进程未停在断点/异常（当前非 Stopped 状态）。先 debug_continue 运行至断点停下，再读栈/变量。";
        return false;
    }

    /// <summary>
    /// 是否「初始冻结可读」态：attach/launch 后引擎停住全局、进程冻结，栈可读但无停点线程。
    /// <c>None</c> 亦纳入——会话刚建立、事件缓冲尚未追上时进程同样是冻结的（否则 attach 后立刻读栈会竞态失败）。
    /// </summary>
    internal static bool IsFrozenReadableState(DebugSessionState state)
        => state is DebugSessionState.None or DebugSessionState.Attaching or DebugSessionState.Launching;

    /// <summary>当前停点是否为 launch 运行到入口的初始停顿（序号与会话记录一致、断点已摘除）：
    /// 与用户业务断点停点区分，供「可读栈但不可求值/写值」与初始冻结注释共用。</summary>
    internal static bool IsInitialEntryStop(DotNetDebugger.Session.ActiveDebugSession active)
        => active.InitialEntryStopSerial != 0
           && active.Buffer.LastStop?.StopSerial == active.InitialEntryStopSerial;
}
