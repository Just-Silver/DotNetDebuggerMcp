using DotNetDebugger.Engine.Engine;
using ClrDebug;
using DotNetDebugger.Engine.Models;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 异常观察捕获预算（纯内存边界）：上限 500 条，最后一档额度用尽时该条仍记录并随之报告一次、
/// 拒绝后不再重复报告，重新开启恢复。
/// </summary>
public sealed class ExceptionCaptureBudgetTests
{
    [Theory]
    [InlineData(CorDebugExceptionCallbackType.DEBUG_EXCEPTION_FIRST_CHANCE, ExceptionPhase.FirstChance)]
    [InlineData(CorDebugExceptionCallbackType.DEBUG_EXCEPTION_USER_FIRST_CHANCE, ExceptionPhase.UserFirstChance)]
    [InlineData(CorDebugExceptionCallbackType.DEBUG_EXCEPTION_CATCH_HANDLER_FOUND, ExceptionPhase.CatchHandlerFound)]
    [InlineData(CorDebugExceptionCallbackType.DEBUG_EXCEPTION_UNHANDLED, ExceptionPhase.Unhandled)]
    public void CallbackPhase_ReportsTheClrPhaseWithoutCollapsingItsMeaning(
        CorDebugExceptionCallbackType callbackPhase, ExceptionPhase expected)
        => Assert.Equal(expected, CallbackHandler.MapPhase(callbackPhase));

    [Fact]
    public void UnknownCallbackPhase_DoesNotBecomeFirstChance()
        => Assert.Equal(ExceptionPhase.Unknown, CallbackHandler.MapPhase((CorDebugExceptionCallbackType)int.MaxValue));

    [Fact]
    public void Budget_ReachesLimit_StopsWithSingleReport_ReuseAfterReset()
    {
        var budget = new ExceptionCaptureBudget();
        Assert.Equal(500, ExceptionCaptureBudget.Limit);

        for (var i = 0; i < ExceptionCaptureBudget.Limit - 1; i++)
        {
            Assert.True(budget.TryConsume(out var earlyReport), $"第 {i + 1} 次应在预算内");
            Assert.False(earlyReport, "预算内不应报告达上限");
        }

        // 第 500 条（最后一档额度）：该条记录成功且随之报告达上限——调用方据此记录后立即自动停止
        Assert.True(budget.TryConsume(out var lastReport), "最后一档额度应允许记录该条");
        Assert.True(lastReport, "最后一档额度用尽应随该条报告达上限");

        // 第 501 条起：拒绝且不重复报告（报告只出现一次）
        Assert.False(budget.TryConsume(out var report), "超限后应拒绝捕获");
        Assert.False(report, "达上限报告只应出现一次");

        var (count, limitReached) = budget.Snapshot();
        Assert.Equal(ExceptionCaptureBudget.Limit, count);
        Assert.True(limitReached);

        // 重新开启（Reset）：预算恢复
        budget.Reset();
        Assert.False(budget.Snapshot().LimitReached);
        Assert.True(budget.TryConsume(out report));
        Assert.False(report);
    }
}
