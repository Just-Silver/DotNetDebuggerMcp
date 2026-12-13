using DotNetDebugger.Engine.Models;
using DotNetDebugger.Session.Models;
using DotNetDebuggerMcp.Tools.Debugger;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// debug_exceptions(action=status) 纯渲染（确定性接缝）：「当前状态」与「已发生事件」分离输出、
/// 阶段、证据读取失败原因、应用异常原消息。
/// </summary>
public sealed class DebugExceptionStatusTests
{
    [Fact]
    public void Status_Defaults_SaysNoPauseAndGivesObserveGuideWhenNoEvents()
    {
        var text = DebugExceptionTool.BuildStatusText(
            ExceptionDebugConfig.Empty, [], DebugSessionState.Running, null);

        Assert.Contains("异常断点：未设置（默认不暂停任何异常）", text);
        Assert.Contains("观察捕获：关闭", text);
        Assert.Contains("已发生事件：（无）", text);
        Assert.Contains("action=observe", text);   // 无事件时给开启指引，防静默空查
        Assert.Contains("运行中 (Running)", text);
    }

    [Fact]
    public void Status_SeparatesConfigFromEventsAndDisplaysCapturedMessages()
    {
        var bearerValue = new string('x', 24);
        var config = new ExceptionDebugConfig(true, "System.IO.FileNotFoundException", true, 3, false, 500);
        var ts = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        var history = new List<DebugEvent>
        {
            new("s", 1, ts, DebugEventKind.ExceptionHit,
                new ExceptionHitPayload(7, "System.IO.FileNotFoundException", "could not find file",
                    new FrameLocation("DebugTarget.dll", 0x06000003, 0x12), ExceptionPhase.FirstChance)),
            new("s", 2, ts, DebugEventKind.ExceptionObserved,
                new ExceptionObservedPayload(7, "System.DivideByZeroException", $"Bearer {bearerValue}", null,
                    ExceptionPhase.Unhandled, "当前阶段读取 CurrentException 失败：DebugException: S_FALSE")),
            new("s", 3, ts, DebugEventKind.ExceptionSkipped,
                new ExceptionSkippedPayload(7, "System.Net.Sockets.SocketException", null, ExceptionPhase.FirstChance)),
            new("s", 4, ts, DebugEventKind.EngineLog, new EngineLogPayload("info", "非异常事件不得进事件区")),
        };

        var text = DebugExceptionTool.BuildStatusText(config, history, DebugSessionState.Stopped, null);

        // 当前状态区（引擎真实开关）
        Assert.Contains("异常断点：已设置（typeName=System.IO.FileNotFoundException", text);
        Assert.Contains("观察捕获：开启", text);
        Assert.Contains("已捕获 3/500", text);
        // 已发生事件区：只含异常事件（EngineLog 不混入），旧→新
        Assert.Contains("共 3 条", text);
        Assert.DoesNotContain("非异常事件不得进事件区", text);
        var hitIdx = text.IndexOf("[停下 first-chance] t=7 System.IO.FileNotFoundException: could not find file @ DebugTarget.dll!0x06000003+0x12", StringComparison.Ordinal);
        var obsIdx = text.IndexOf("[观察 unhandled] t=7 System.DivideByZeroException", StringComparison.Ordinal);
        var skipIdx = text.IndexOf("[跳过 first-chance] t=7 System.Net.Sockets.SocketException（过滤器不匹配", StringComparison.Ordinal);
        Assert.True(hitIdx >= 0 && obsIdx > hitIdx && skipIdx > obsIdx, "事件应旧→新且阶段文案完整");
        // 证据读取失败显式带因（不吞不伪空）
        Assert.Contains("证据读取失败：当前阶段读取 CurrentException 失败：DebugException: S_FALSE", text);
        Assert.Contains($"Bearer {bearerValue}", text);
    }

    [Fact]
    public void Status_CaptureLimitReached_ReportsAutoStoppedWithReuseHint()
    {
        var config = new ExceptionDebugConfig(false, null, false, 500, true, 500);
        var text = DebugExceptionTool.BuildStatusText(config, [], DebugSessionState.Exited, null);

        Assert.Contains("观察捕获：已达上限自动停止（已捕获 500/500", text);
        Assert.Contains("action=observe) 可重新开启", text);
        Assert.Contains("已退出 (Exited)", text);
    }

    [Fact]
    public void Status_ReportsWhenTheSharedEventHistoryHasEvictedEntries()
    {
        var text = DebugExceptionTool.BuildStatusText(
            ExceptionDebugConfig.Empty, [], DebugSessionState.Running, null, historyEvictedCount: 12);

        Assert.Contains("事件缓冲已淘汰 12 条", text);
        Assert.Contains("事件历史可能不完整", text);
    }
}
