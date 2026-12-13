using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 异常观察捕获（Phase 04）：显式开关、有界预算、按真实回调阶段记录证据且不暂停进程。
/// 目标 DebugTarget(throw 模式)：delay 后抛未处理 DivideByZeroException，捕获开启后应记录
/// first-chance 与 unhandled 等阶段证据，全程无 ExceptionHit，进程自行跑到退出。
/// </summary>
public sealed class ExceptionCaptureTests
{
    [Fact]
    public async Task ObserveCapture_记录真实阶段证据且不停进程_目标自行跑到退出()
    {
        Assert.True(File.Exists(TestPaths.DebugTargetExe));

        using var target = DebugTargetProcess.Start("1 throw 5");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited, "DebugTarget(throw) 提前退出");

        var events = new List<DebugEvent>();
        await using var session = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);
        var reader = ConsumeAsync(session.Events, events);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        // 初始配置：未设过滤器、捕获关闭（默认不暂停、不记录）
        var cfg0 = await session.GetExceptionConfigAsync(TestContext.Current.CancellationToken);
        Assert.False(cfg0.FilterSet);
        Assert.False(cfg0.CaptureEnabled);
        Assert.Equal(0, cfg0.CapturedCount);
        Assert.False(cfg0.CaptureLimitReached);

        // 显式开启观察捕获
        await session.SetExceptionCaptureAsync(true, TestContext.Current.CancellationToken);
        var cfg1 = await session.GetExceptionConfigAsync(TestContext.Current.CancellationToken);
        Assert.True(cfg1.CaptureEnabled);
        Assert.False(cfg1.CaptureLimitReached);
        Assert.Equal(0, cfg1.CapturedCount);

        await session.ContinueAsync(TestContext.Current.CancellationToken);

        // 等进程退出（未处理异常直接崩）；兜底 20s
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !events.Any(e => e.Kind == DebugEventKind.SessionStateChanged
               && e.Payload is SessionStateChangedPayload { State: DebugSessionState.Exited }))
            await Task.Delay(100, TestContext.Current.CancellationToken);

        // 不暂停：全程无 ExceptionHit，进程自行跑到退出
        Assert.DoesNotContain(events, e => e.Kind == DebugEventKind.ExceptionHit);
        Assert.Contains(events, e => e.Kind == DebugEventKind.SessionStateChanged
            && e.Payload is SessionStateChangedPayload { State: DebugSessionState.Exited });

        var observed = events.Where(e => e.Kind == DebugEventKind.ExceptionObserved)
            .Select(e => Assert.IsType<ExceptionObservedPayload>(e.Payload)).ToList();
        Assert.NotEmpty(observed);

        // first-chance 证据完整：类型全名 + 字段读出的消息 + 有证据的位置（无 getter/ToString/FuncEval）
        var first = observed.First(p => p.Phase == ExceptionPhase.FirstChance);
        Assert.Equal("System.DivideByZeroException", first.ExceptionType);
        Assert.Equal("value is zero", first.Message);
        Assert.NotNull(first.TopFrame);
        Assert.Null(first.EvidenceError);

        // 阶段真实区分：未处理异常必经 UNHANDLED，不能全部折叠成 first-chance
        Assert.Contains(observed, p => p.Phase == ExceptionPhase.Unhandled);

        // 证据诚实：读不到证据必须显式带错，不得吞掉或伪称 empty
        foreach (var p in observed)
            Assert.True(p.EvidenceError is not null || p.ExceptionType != "<不可用>",
                $"阶段 {p.Phase} 证据既无可用类型也无显式错误（疑似吞错/伪称 empty）");

        await session.DisconnectAsync(TestContext.Current.CancellationToken);
        target.WaitForExit(10000);
        await reader.WaitBounded(2000, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// 观察与停点独立（过滤器不匹配）：被过滤器跳过的 first-chance 异常仍按预算记录 ExceptionObserved，
    /// 且观察证据与跳过事件同源一致；进程不停、自行跑到退出。
    /// </summary>
    [Fact]
    public async Task 过滤器跳过的first_chance异常仍按预算记录观察证据且不停进程()
    {
        Assert.True(File.Exists(TestPaths.DebugTargetExe));

        using var target = DebugTargetProcess.Start("1 throw 5");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited, "DebugTarget(throw) 提前退出");

        var events = new List<DebugEvent>();
        await using var session = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);
        var reader = ConsumeAsync(session.Events, events);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        // 过滤器不匹配（目标抛 DivideByZeroException）+ 观察捕获开启
        await session.SetExceptionBreakpointAsync("System.IO.FileNotFoundException", TestContext.Current.CancellationToken);
        await session.SetExceptionCaptureAsync(true, TestContext.Current.CancellationToken);
        await session.ContinueAsync(TestContext.Current.CancellationToken);

        // 等进程跑完退出（未处理异常直接崩）；兜底 20s
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !events.Any(e => e.Kind == DebugEventKind.SessionStateChanged
               && e.Payload is SessionStateChangedPayload { State: DebugSessionState.Exited }))
            await Task.Delay(100, TestContext.Current.CancellationToken);

        // 旧过滤行为保留：跳过不停、无 ExceptionHit
        Assert.DoesNotContain(events, e => e.Kind == DebugEventKind.ExceptionHit);
        var skipped = events.Where(e => e.Kind == DebugEventKind.ExceptionSkipped)
            .Select(e => Assert.IsType<ExceptionSkippedPayload>(e.Payload)).ToList();
        Assert.NotEmpty(skipped);

        // 观察独立：被跳过的 first-chance 同样有独立观察记录，证据同源一致
        var firstSkipped = skipped.First(p => p.Phase == ExceptionPhase.FirstChance);
        var observed = events.Where(e => e.Kind == DebugEventKind.ExceptionObserved)
            .Select(e => Assert.IsType<ExceptionObservedPayload>(e.Payload)).ToList();
        var firstObserved = observed.First(p => p.Phase == ExceptionPhase.FirstChance);
        Assert.Equal(firstSkipped.ExceptionType, firstObserved.ExceptionType);
        Assert.Equal(firstSkipped.Message, firstObserved.Message);
        Assert.Equal("System.DivideByZeroException", firstObserved.ExceptionType);

        var cfg = await session.GetExceptionConfigAsync(TestContext.Current.CancellationToken);
        Assert.True(cfg.CaptureEnabled);
        Assert.True(cfg.CapturedCount >= 1, "first-chance 观察记录应消耗预算");

        await session.DisconnectAsync(TestContext.Current.CancellationToken);
        target.WaitForExit(10000);
        await reader.WaitBounded(2000, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// 观察与停点独立（过滤器命中）：命中的 first-chance 异常照旧停下（ExceptionHit + Stopped），
    /// 同时按预算记录一条 ExceptionObserved，二者证据同源一致。
    /// </summary>
    [Fact]
    public async Task 过滤器命中的first_chance异常停下同时按预算记录观察()
    {
        Assert.True(File.Exists(TestPaths.DebugTargetExe));

        using var target = DebugTargetProcess.Start("1 throw 5");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited, "DebugTarget(throw) 提前退出");

        var events = new List<DebugEvent>();
        await using var session = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);
        var reader = ConsumeAsync(session.Events, events);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        // 过滤器命中（短名匹配 DivideByZeroException）+ 观察捕获开启
        await session.SetExceptionBreakpointAsync("DivideByZeroException", TestContext.Current.CancellationToken);
        await session.SetExceptionCaptureAsync(true, TestContext.Current.CancellationToken);
        await session.ContinueAsync(TestContext.Current.CancellationToken);

        // 等 first-chance 命中停住；兜底 15s
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && !events.Any(e => e.Kind == DebugEventKind.ExceptionHit))
            await Task.Delay(100, TestContext.Current.CancellationToken);

        // 旧停点行为保留：命中即停
        var hit = Assert.Single(events.Where(e => e.Kind == DebugEventKind.ExceptionHit)
            .Select(e => Assert.IsType<ExceptionHitPayload>(e.Payload)));
        Assert.Equal(ExceptionPhase.FirstChance, hit.Phase);
        Assert.Equal("System.DivideByZeroException", hit.ExceptionType);
        Assert.Contains(events, e => e.Kind == DebugEventKind.SessionStateChanged
            && e.Payload is SessionStateChangedPayload { State: DebugSessionState.Stopped });

        // 观察独立：命中的 first-chance 同样入观察预算，证据同源一致
        var observed = events.Where(e => e.Kind == DebugEventKind.ExceptionObserved)
            .Select(e => Assert.IsType<ExceptionObservedPayload>(e.Payload)).ToList();
        var firstObserved = observed.First(p => p.Phase == ExceptionPhase.FirstChance);
        Assert.Equal(hit.ExceptionType, firstObserved.ExceptionType);
        Assert.Equal(hit.Message, firstObserved.Message);

        var cfg = await session.GetExceptionConfigAsync(TestContext.Current.CancellationToken);
        Assert.True(cfg.CaptureEnabled);
        Assert.Equal(1, cfg.CapturedCount);

        await session.DisconnectAsync(TestContext.Current.CancellationToken);
        target.WaitForExit(10000);
        await reader.WaitBounded(2000, TestContext.Current.CancellationToken);
    }

    private static async Task ConsumeAsync(IAsyncEnumerable<DebugEvent> src, List<DebugEvent> into)
    {
        await foreach (var e in src) { lock (into) into.Add(e); }
    }
}
