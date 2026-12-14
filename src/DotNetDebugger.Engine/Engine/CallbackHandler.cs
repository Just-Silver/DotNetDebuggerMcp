using ClrDebug;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;

namespace DotNetDebugger.Engine.Engine;

/// <summary>
/// CorDebugManagedCallback → 事件入队（回调线程只入队，绝不在回调线程调 Continue——与命令并发会导致
/// SUPERFLOUS_CONTINUE/卡死）；事件处理（停点决策 + Continue）由 DebugEngineCore 命令泵线程经
/// <see cref="HandleEvent"/> 统一执行（对齐 sharpdbg：单线程事件循环）。
/// </summary>
public sealed class CallbackHandler
{
    private readonly DebugEngineCore _core;
    private readonly BreakpointManager _breakpoints;
    private volatile ExceptionBreakpointFilter? _exceptionFilter;
    // 观察捕获（Phase 04 显式开关，有界预算）：仅命令泵线程读写（Set/Get 经 PostAsync 投泵）
    private volatile bool _exceptionCapture;
    private readonly ExceptionCaptureBudget _captureBudget = new();

    // attach/launch 初始停：置位时除 ExitProcess 外一切事件不 Continue（进程停在初始同步点供配置）。
    // 外部首次 ContinueAsync 清此标志。
    private volatile bool _initialHold = true;

    public CallbackHandler(DebugEngineCore core, CorDebugManagedCallback cb, BreakpointManager breakpoints)
    {
        _core = core;
        _breakpoints = breakpoints;

        cb.OnAnyEvent += (_, e) =>
        {
            core.EventChannelWriter.TryWrite(e);
            // 泵可能已停止消费队列，退出通知仍需唤醒执行接口清理的 MTA 线程。
            if (e is ExitProcessCorDebugManagedCallbackEventArgs) core.SignalExitCallback();
        };
    }

    /// <summary>设置 first-chance 异常过滤器（null=全部放行）。</summary>
    public void SetExceptionFilter(ExceptionBreakpointFilter? filter) => _exceptionFilter = filter;

    /// <summary>
    /// 开关异常观察捕获（Phase 04）：开启=按真实回调阶段记录证据（不暂停进程），重新开启重置 500 条预算；
    /// 关闭即停止记录。达上限由 <see cref="TryObserveException"/> 自动停止并显式报告（与停点决策独立）。
    /// </summary>
    public void SetExceptionCapture(bool enabled)
    {
        if (enabled) _captureBudget.Reset();
        _exceptionCapture = enabled;
    }

    /// <summary>异常调试配置快照（debug_exceptions status 的当前状态；命令泵内读取）。</summary>
    public ExceptionDebugConfig GetExceptionConfig()
    {
        var (count, limitReached) = _captureBudget.Snapshot();
        var filter = _exceptionFilter;
        return new ExceptionDebugConfig(filter is not null, filter?.TypeName, _exceptionCapture,
            count, limitReached, ExceptionCaptureBudget.Limit);
    }

    /// <summary>外部首次 Continue 清除初始停（由 DebugEngineCore.ContinueAsync 调用）。</summary>
    public void ReleaseInitialHold() => _initialHold = false;

    /// <summary>
    /// 命令泵线程统一处理一个回调事件：决定停或 Continue。
    /// 停点事件（登记断点命中/步完成/配了过滤器的异常）→ 发布 DebugEvent、不 Continue（进程停）；
    /// 其余（模块加载/线程/未配过滤器的异常/未登记断点/退出）→ Continue（或按初始停/退出规则）。
    /// </summary>
    public void HandleEvent(CorDebugManagedCallbackEventArgs e)
    {
        try
        {
            switch (e)
            {
                case CreateProcessCorDebugManagedCallbackEventArgs cp:
                    if (cp.Process is not null) _core.SetProcess(cp.Process);
                    _core.Log("info", $"CreateProcess pid={cp.Process?.Id}");
                    break;
                case ExitProcessCorDebugManagedCallbackEventArgs:
                    _core.PublishProcessExit();
                    _initialHold = false;
                    return; // 进程已退出：不 Continue
                case LoadModuleCorDebugManagedCallbackEventArgs lm:
                    if (lm.Module is not null)
                    {
                        var rebound = _breakpoints.TrackModule(lm.Module); // pending 断点自动重绑
                        _core.Log("info", $"LoadModule {SafeModuleName(lm.Module)}"
                            + (rebound > 0 ? $"（重绑断点 {rebound} 个）" : ""));
                        if (rebound > 0) _core.PublishBreakpointsChanged();
                    }
                    break;
                case BreakpointCorDebugManagedCallbackEventArgs bp:
                    if (HandleBreakpoint(bp)) return; // 已停
                    break;
                case StepCompleteCorDebugManagedCallbackEventArgs sc:
                    HandleStepComplete(sc);
                    return; // 已停
                case Exception2CorDebugManagedCallbackEventArgs ex2:
                    if (HandleException2(ex2)) return; // 已停
                    break;
            }

            // 默认/其余事件：Continue（停点事件未停时也落到此处继续）
            if (_initialHold) return; // attach 初始停：等外部首次 ContinueAsync
            try { e.Controller?.Continue(false); }
            catch (Exception cex) { _core.Log("warn", $"事件 {e.GetType().Name} Continue 失败: {cex.Message}"); }
        }
        catch (Exception ex)
        {
            _core.Log("error", $"处理事件 {e.GetType().Name} 异常: {ex.Message}");
            // 避免进程卡死：尝试 Continue
            try { e.Controller?.Continue(false); } catch { }
        }
    }

    /// <summary>
    /// 处理断点命中。返回 true = 已停（不 Continue）。
    /// P7：条件先判（条件先于计数，spec §3.4）——false/求值失败放行且不 RegisterHit（失败发
    /// BreakpointConditionFailed 事件供 Session 计数反馈）；条件为真才进入 P5 流程：
    /// RegisterHit → Hits 未达 HitCount 放行；Trace 模式读快照发 TraceHit 后放行
    /// （进程运行时态由本次 Continue 恢复，与 skipped 异常同款「不停即 Continue」）。
    /// </summary>
    private bool HandleBreakpoint(BreakpointCorDebugManagedCallbackEventArgs e)
    {
        if (e.Breakpoint is not CorDebugFunctionBreakpoint fbp) return false; // 非函数断点：继续
        var matched = _breakpoints.Match(fbp);
        if (matched is null) return false; // 非登记断点：继续

        if (matched.Condition is not null && !_core.EvaluateBreakpointCondition(matched, e.Thread))
            return false; // 条件为假/求值失败：放行（失败已发事件）

        matched.RegisterHit();
        if (matched.Hits < matched.HitCount)
        {
            _core.Log("info", $"断点 {matched.Id} 第 {matched.Hits} 次命中（未达目标 {matched.HitCount}），放行");
            return false;
        }

        if (matched.Mode == DebugBreakpointMode.Trace)
        {
            var traceTop = _core.ReadTopFrame(e.Thread);
            var vars = _core.CaptureTraceVariables(e.Thread.Id);
            _core.PublishTraceHit(matched.Id, e.Thread.Id, traceTop, vars);
            return false; // 不停
        }

        var top = _core.ReadTopFrame(e.Thread);
        _core.PublishBreakpointHit(matched.Id, e.Thread.Id, top);
        _core.PublishState(DebugSessionState.Stopped, $"breakpoint {matched.Id}");
        return true; // 停在断点
    }

    /// <summary>处理步完成。始终停。</summary>
    private void HandleStepComplete(StepCompleteCorDebugManagedCallbackEventArgs e)
    {
        var top = _core.ReadTopFrame(e.Thread);
        _core.PublishStepCompleted(e.Thread.Id, top, e.Reason.ToString());
        _core.PublishState(DebugSessionState.Stopped, $"step complete ({e.Reason})");
    }

    /// <summary>
    /// 处理异常回调。返回 true = 已停。
    /// 停点决策严格限定 FIRST_CHANCE（USER_FIRST_CHANCE/CATCH_HANDLER_FOUND/UNHANDLED 是同一异常传播的后续阶段，
    /// 重复停/重复计数只会干扰调试）：过滤器 null = 放行（含 UNHANDLED，保持 v1「默认不暂停所有异常」）；
    /// 过滤器命中 → 停（ExceptionHit 携带真实阶段），不命中 → ExceptionSkipped 后放行（Session 计数给 debug_wait 反馈）。
    /// 观察捕获（显式开关）与停点决策**独立**：filter 命中/跳过的 first-chance 同样按预算记录 ExceptionObserved
    /// （不停进程、有界预算，达上限自动停止并显式报告一次）；停点分支已读的证据复用，同一次回调只读一遍。
    /// 证据读取按阶段如实上报：CurrentException/类型/消息读取失败带 EvidenceError，不吞错、不伪称 empty。
    /// 匹配语义：异常类型全名与过滤名相等或以「.过滤名」结尾（忽略大小写）。
    /// </summary>
    private bool HandleException2(Exception2CorDebugManagedCallbackEventArgs e)
    {
        var phase = MapPhase(e.EventType);
        var filter = _exceptionFilter;
        var stopped = false;
        ExceptionEvidence? evidence = null;

        if (phase == ExceptionPhase.FirstChance && filter is not null)
        {
            var firstEvidence = _core.ReadExceptionEvidence(e.Thread);
            evidence = firstEvidence;
            if (!filter.Matches(firstEvidence.TypeName))
            {
                _core.PublishExceptionSkipped(e.Thread.Id, firstEvidence.TypeName, firstEvidence.Message, phase, firstEvidence.Error);
                // 不停：落到默认 Continue
            }
            else
            {
                var top = _core.ReadTopFrame(e.Thread);
                _core.PublishExceptionHit(e.Thread.Id, firstEvidence.TypeName, firstEvidence.Message, top, phase, firstEvidence.Error);
                _core.PublishState(DebugSessionState.Stopped, $"exception {firstEvidence.TypeName}");
                stopped = true;
            }
        }

        if (_exceptionCapture)
        {
            // 停点分支读过的证据直接复用，同一次回调只读一遍
            var observeEvidence = evidence ?? _core.ReadExceptionEvidence(e.Thread);
            TryObserveException(observeEvidence, phase, e.Thread.Id, () => _core.ReadTopFrame(e.Thread));
        }
        return stopped;
    }

    /// <summary>
    /// 观察捕获段（与停点决策独立，任何阶段共用）：预算内按真实阶段发布 ExceptionObserved（top 读取只在
    /// 确认记录时发生）；最后一档额度用尽时该条仍记录，随后自动停止捕获并显式报告一次（重新 observe 可恢复）。
    /// 返回 true = 本条已记录。
    /// </summary>
    internal bool TryObserveException(ExceptionEvidence evidence, ExceptionPhase phase, int threadId,
        Func<FrameLocation?> readTop)
    {
        if (!_exceptionCapture) return false;
        if (_captureBudget.TryConsume(out var limitJustReached))
        {
            _core.PublishExceptionObserved(threadId, evidence.TypeName, evidence.Message, readTop(), phase, evidence.Error);
            if (limitJustReached) StopCaptureWithReport();
            return true;
        }
        if (limitJustReached) StopCaptureWithReport(); // 正常流在最后一档已停止，此处仅防御
        return false;
    }

    /// <summary>达上限自动停止捕获并显式报告（仅一次，由预算的首次达上限信号触发）。</summary>
    private void StopCaptureWithReport()
    {
        _exceptionCapture = false;
        _core.Log("warn", $"异常观察捕获已达上限 {ExceptionCaptureBudget.Limit} 条，已自动停止捕获"
            + "（debug_exceptions(action=observe) 可重新开启，历史仍可在 debug_exceptions(action=status) 查询）");
    }

    /// <summary>ICorDebug 异常回调阶段 → 事件证据阶段（真实区分，不折叠）。</summary>
    internal static ExceptionPhase MapPhase(CorDebugExceptionCallbackType t) => t switch
    {
        CorDebugExceptionCallbackType.DEBUG_EXCEPTION_FIRST_CHANCE => ExceptionPhase.FirstChance,
        CorDebugExceptionCallbackType.DEBUG_EXCEPTION_USER_FIRST_CHANCE => ExceptionPhase.UserFirstChance,
        CorDebugExceptionCallbackType.DEBUG_EXCEPTION_CATCH_HANDLER_FOUND => ExceptionPhase.CatchHandlerFound,
        CorDebugExceptionCallbackType.DEBUG_EXCEPTION_UNHANDLED => ExceptionPhase.Unhandled,
        _ => ExceptionPhase.Unknown,
    };

    private static string SafeModuleName(CorDebugModule m)
    {
        try { return m.Name; } catch { return "<unknown>"; }
    }
}
