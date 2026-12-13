using ClrDebug;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 观察捕获控制流（纯内存）：预算最后一档额度用尽时该条仍记录、随之自动停止捕获并只报告一次；
/// 重新 observe 恢复预算。停点决策（filter）不经此路径，观察与停点独立由 ExceptionCaptureTests 覆盖。
/// </summary>
public sealed class CallbackHandlerObservationTests
{
    [Fact]
    public void Observation_最后一档额度用尽时记录该条并随之自动停止只报告一次()
    {
        var core = new DebugEngineCore();
        var handler = new CallbackHandler(core, new CorDebugManagedCallback(), new BreakpointManager());
        handler.SetExceptionCapture(true);
        var evidence = new ExceptionEvidence("System.DivideByZeroException", "value is zero", null);

        for (var i = 0; i < ExceptionCaptureBudget.Limit - 1; i++)
            Assert.True(handler.TryObserveException(evidence, ExceptionPhase.FirstChance, 1, () => null),
                $"第 {i + 1} 条应在预算内记录");

        // 第 500 条（最后一档额度）：记录且随之自动停止——不等下一条异常才切换
        Assert.True(handler.TryObserveException(evidence, ExceptionPhase.FirstChance, 1, () => null),
            "最后一档额度该条仍应记录");
        var cfg = handler.GetExceptionConfig();
        Assert.False(cfg.CaptureEnabled);
        Assert.True(cfg.CaptureLimitReached);
        Assert.Equal(ExceptionCaptureBudget.Limit, cfg.CapturedCount);

        // 第 501 条起：不再记录，报告只出现一次
        Assert.False(handler.TryObserveException(evidence, ExceptionPhase.FirstChance, 1, () => null));
        Assert.False(handler.TryObserveException(evidence, ExceptionPhase.FirstChance, 1, () => null));

        var limitLogs = DrainEngineLogs(core).Where(m => m.Contains("已达上限")).ToList();
        Assert.Single(limitLogs); // 达上限报告只应出现一次

        // 重新 observe：预算恢复
        handler.SetExceptionCapture(true);
        cfg = handler.GetExceptionConfig();
        Assert.True(cfg.CaptureEnabled);
        Assert.Equal(0, cfg.CapturedCount);
        Assert.False(cfg.CaptureLimitReached);
        Assert.True(handler.TryObserveException(evidence, ExceptionPhase.FirstChance, 1, () => null));
        Assert.Equal(1, handler.GetExceptionConfig().CapturedCount);
    }

    [Fact]
    public void Observation_关闭时不记录也不消耗预算()
    {
        var core = new DebugEngineCore();
        var handler = new CallbackHandler(core, new CorDebugManagedCallback(), new BreakpointManager());
        var evidence = new ExceptionEvidence("System.Exception", null, null);

        Assert.False(handler.TryObserveException(evidence, ExceptionPhase.Unhandled, 1, () => null));
        var cfg = handler.GetExceptionConfig();
        Assert.False(cfg.CaptureEnabled);
        Assert.Equal(0, cfg.CapturedCount);
        Assert.Empty(DrainEngineLogs(core));
    }

    /// <summary>未接入事件汇时事件走 channel（可回放），此处一次性排空收集 EngineLog 文本。</summary>
    private static List<string> DrainEngineLogs(DebugEngineCore core)
    {
        var logs = new List<string>();
        while (core.Events.TryRead(out var e))
            if (e.Payload is EngineLogPayload p) logs.Add(p.Message);
        return logs;
    }
}
