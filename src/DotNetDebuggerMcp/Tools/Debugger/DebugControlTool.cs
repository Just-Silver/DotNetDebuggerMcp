using DotNetDebugger.Engine.Models;
using DotNetDebuggerMcp.Configuration;
using DotNetDebuggerMcp.RuntimeHistory;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;

using System.ComponentModel;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 调试执行控制工具：继续运行、单步。控制工具异步返回（进程继续执行，停点后经 debug_wait 查询），带默认超时。
/// </summary>
[McpServerToolType]
public static class DebugControlTool
{
    /// <summary>
    /// 继续执行被调试进程（异步返回，不等停）。进程运行至下个断点/异常停下后，
    /// 用 debug_wait 确认 Stopped，再 debug_frame 观察。
    /// </summary>
    /// <param name="timeoutSeconds">继续操作的等待上限（若进程已在运行则立即返回），默认 30。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示或错误提示。</returns>
    [McpServerTool]
    [Description("继续执行被调试进程（异步返回，不等停）。进程会在下个断点/异常/退出时停下；用 debug_wait 确认 Stopped 后 debug_frame 观察。")]
    public static async Task<string> DebugContinue(
        [Description("继续操作等待秒数上限，默认 30。")] int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";

        try
        {
            await active.Session.ContinueAsync(cancellationToken);
            DebugSessionService.Manager.Actions.Log("debug_continue", "", "ok");
            return "已继续执行。进程将运行至下个断点/异常/退出；用 debug_wait 查询是否停下。";
        }
        catch (Exception ex)
        {
            return $"继续执行失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 等待进程停在断点/异常/单步或退出，最多 waitSeconds 秒。已在停点/已退出立即返回；
    /// 超时返回当前状态提示（不报错）。停点现场可直接接 debug_frame。
    /// 返回默认附停点上下文（反编译视图当前语句周边，行号=decompile 输出行号）与目标进程最近控制台输出。
    /// </summary>
    /// <param name="waitSeconds">默认 0 立即返回，1–300 为最长等待秒数。</param>
    /// <param name="outputLines">随返回附目标输出最近行数，默认 20，0=不附（仅 launch 会话有输出）。</param>
    /// <param name="contains">随返回附的目标输出只保留含该子串的行（忽略大小写），默认空=全部。</param>
    /// <param name="contextLines">停点上下文行数预算，默认见 AppConfig（100），0=不附。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>停点现场、退出提示或超时提示（可附上下文/目标输出）。</returns>
    [McpServerTool]
    [Description("查看或等待停点。waitSeconds=0（默认）立即返回当前会话状态（pid/状态/最近停点/退出码）。waitSeconds>0 等待同一会话的断点、异常、单步、进程退出或会话关闭。继续执行后不会把已离开的停点当成新命中。超时返回状态，取消结束等待，会话替换时请重新查询。默认附停点上下文（contextLines 可调，0 关闭）与目标最近控制台输出（outputLines 可调，0 关闭，可用 contains 筛选）。")]
    public static async Task<string> DebugWait(
        [Description("最长等待秒数：0=不等待、立即返回当前状态（默认）；1-300=等待停点。")] int waitSeconds = 0,
        [Description("随返回附目标进程最近控制台输出的行数，默认 20，0=不附（仅 debug_launch 会话有输出）。")] int outputLines = 20,
        [Description("随返回附的目标输出只保留含该子串的行（忽略大小写），默认空=全部。高频日志下筛关键行。")] string contains = "",
        [Description(ToolParameterText.ContextLinesParam)] int contextLines = AppConfig.DefaultStopContextBudgetLines,
        CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";

        // waitSeconds=0：不等待，直接给会话状态快照（等价原 debug_wait；避免 agent 先查再等白跑一轮）
        if (waitSeconds <= 0)
        {
            var snapshot = await DebugSessionTool.DebugState(active, contextLines, cancellationToken);
            var currentOutput = DebugOutputTool.AppendTargetOutput(active, snapshot, outputLines, contains);
            cancellationToken.ThrowIfCancellationRequested();
            return SessionReplacedText(active, DebugSessionService.Manager.Active)
                ?? currentOutput;
        }

        var seconds = Math.Clamp(waitSeconds, 1, 300);
        var stop = await active.Buffer.WaitForStopAsync(TimeSpan.FromSeconds(seconds), cancellationToken);
        // 旧会话身份复核（Phase 04）：等待期间会话被替换/关闭时，旧 Buffer 的停点与状态不得当作当前会话输出
        var replaced = SessionReplacedText(active, DebugSessionService.Manager.Active);
        if (replaced is not null)
        {
            DebugSessionService.Manager.Actions.Log("debug_wait", $"{seconds}s", "session-replaced");
            return replaced;
        }
        var state = active.Buffer.CurrentState;
        RuntimeEvidence.RecordClr(active, "clr-wait", null, new { State = state, Stop = stop });
        DebugSessionService.Manager.Actions.Log("debug_wait", $"{seconds}s", stop is not null ? "stopped" : "timeout");

        string result;
        if (state == DebugSessionState.Exited)
            result = "进程已退出。";
        else if (state == DebugSessionState.Detached)
            result = "会话已断开（Detached）：调试器已 detach，目标进程继续独立运行，本次等待随之结束；重新 attach 后继续观察。";
        else if (stop is not null)
            result = $"已停下。最近停点: {DebugSessionTool.StopText(stop)}。用 debug_frame 观察；debug_continue 继续运行。";
        else if (DebugInspectTool.IsFrozenReadableState(state))
            result = $"进程处于初始冻结态（{DebugSessionTool.StateText(state)}）——非运行中，可直接读栈（debug_frame 缺省列全部线程）；debug_continue 后运行至断点停下。";
        else
            result = $"等待 {seconds} 秒未停（当前状态: {DebugSessionTool.StateText(state)}）。可再次 debug_wait 继续等待，或 debug_wait 查询。";

        // 停点上下文（P4）：仅在停点时有意义；输出尾部/跳过反馈照旧
        var context = stop is not null ? await StopContextRenderer.RenderAsync(active, contextLines, cancellationToken) : null;
        replaced = SessionReplacedText(active, DebugSessionService.Manager.Active);
        if (replaced is not null) return replaced;
        if (context is not null) result += Environment.NewLine + context;

        var traces = DebugSessionTool.TracesText(active);
        if (traces is not null) result += Environment.NewLine + traces;

        var skipped = DebugSessionTool.SkippedExceptionsText(active.Buffer);
        if (skipped is not null) result += Environment.NewLine + skipped;

        var conditionFailures = DebugSessionTool.ConditionFailuresText(active.Buffer);
        if (conditionFailures is not null) result += Environment.NewLine + conditionFailures;
        result = DebugOutputTool.AppendTargetOutput(active, result, outputLines, contains);
        cancellationToken.ThrowIfCancellationRequested();
        return SessionReplacedText(active, DebugSessionService.Manager.Active) ?? result;
    }

    /// <summary>
    /// 会话身份复核接缝（Phase 04，纯函数；形参用 object 以支持不构造真实会话的确定性单测）：
    /// 等待入口捕获的会话与当前活动会话不是同一实例（被 Activate 替换、或已 Close/ForceReset 置空）时
    /// 返回提示——旧会话的停点/状态/事件不得当作当前会话输出；null = 身份未变可继续输出。
    /// debug_wait 与 debug_run_to 共用。
    /// </summary>
    internal static string? SessionReplacedText(object? started, object? current)
        => ReferenceEquals(started, current)
            ? null
            : "等待期间调试会话已被替换或关闭——本次等待到的停点/状态属于旧会话，已不作数"
              + "（旧会话事件不会带入新会话）。请重新用 debug_wait 查询当前会话状态。";

    /// <summary>
    /// 单步执行（进程需已停在断点/异常）。kind：into=进入被调方法 / over=不进入 / out=步出当前方法。
    /// 单步命令提交后进程将停在新位置（异步，通常瞬时），用 debug_wait 等停或 debug_wait 查询。
    /// 当前停点顶帧在编译器生成的 async 状态机（&lt;X&gt;d__N）内时，返回附行断点引导（async 业务逻辑建议
    /// 改用 typeName+line 断还原源码的 await 行，勿 step into 状态机 MoveNext）。
    /// </summary>
    /// <param name="kind">单步类型：into/over/out，默认 over。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示或错误提示。</returns>
    [McpServerTool]
    [Description("单步执行（进程需停在断点/异常）。kind：into=进入被调方法 / over=不进入 / out=步出。命令提交后进程停在新位置（通常瞬时），用 debug_wait 等停再 debug_frame 观察。停在 async 状态机帧（<Foo>d__N）时附引导：改用 debug_breakpoint typeName+line 断源码 await 行，勿 step into MoveNext。")]
    public static async Task<string> DebugStep(
        [Description("单步类型：into=进入被调方法 / over=不进入 / out=步出当前方法，默认 over。")] string kind = "over",
        CancellationToken cancellationToken = default)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null) return "当前无活动调试会话。先用 debug_launch / debug_attach 建立会话。";
        if (active.Buffer.CurrentState != DebugSessionState.Stopped)
            return "进程未停在断点/异常（当前非 Stopped 状态）。先 debug_continue 运行至断点停下，再单步。";

        try
        {
            // B①：async 引导——step 提交前读最近停点顶帧（step 前必 Stopped，顶帧即即将单步的帧）。
            // 若其所属类型是编译器生成的 async 状态机（<X>d__N），当前已在 MoveNext 生成代码内，
            // 继续任何单步都会困在无源码的生成步骤里；附引导建议改用行断点还原源码 await 行。
            // （每次 step 多一次模块路径查询 + 元数据反查，命中缓存无关；失败静默不加引导。）
            string? stateMachineHint = null;
            if (await StateMachineFrameHelper.TryResolveTopFrameStateMachineAsync(active, active.Buffer.LastStop?.TopFrame, cancellationToken) is { } sm)
            {
                stateMachineHint = $"提示：当前在 async 状态机帧（对应 async 方法 {sm.MethodName}）。" +
                    "async 业务逻辑建议改用行断点：debug_breakpoint(action=set) typeName+line 断还原源码的 await 行 + debug_continue" +
                    "（勿继续 step into——会停在编译器生成的状态机里无源码）。";
            }

            switch (kind.Trim().ToLowerInvariant())
            {
                case "into": await active.Session.StepIntoAsync(cancellationToken); break;
                case "out": await active.Session.StepOutAsync(cancellationToken); break;
                default: await active.Session.StepOverAsync(cancellationToken); break;
            }
            DebugSessionService.Manager.Actions.Log("debug_step", kind, "ok");
            var result = $"已提交 step {kind} 命令。进程将停在新位置（通常瞬时）——用 debug_wait 等停，或 debug_wait 确认 Stopped 后 debug_frame 观察。";
            return stateMachineHint is null ? result : result + Environment.NewLine + stateMachineHint;
        }
        catch (Exception ex)
        {
            return $"单步失败：{ex.Message}";
        }
    }
}
