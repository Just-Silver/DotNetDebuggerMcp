using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using Xunit;

namespace DotNetDebugger.Session.Tests;

/// <summary>
/// SessionEventBuffer.WaitForStopAsync：无会话事件的超时路径（纯内存）+ 真实 attach 的停点唤醒路径。
/// </summary>
public sealed class SessionEventBufferTests
{
    [Fact]
    public async Task WaitForStop_NoEvents_TimesOutReturnsNull()
    {
        await using var buffer = new SessionEventBuffer();
        var stop = await buffer.WaitForStopAsync(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        Assert.Null(stop); // 无事件：放弃等待
        Assert.Equal(DebugSessionState.None, buffer.CurrentState);
    }

    [Fact]
    public async Task WaitForStop_PreCanceledToken_ThrowsOperationCanceled()
    {
        await using var buffer = new SessionEventBuffer();
        // Phase 04 修正：取消显式传播（OCE），不再吞成 null 与超时混淆
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            buffer.WaitForStopAsync(TimeSpan.FromSeconds(30), new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task WaitForStop_ExternalCancellationMidWait_ThrowsOperationCanceledInsteadOfNull()
    {
        await using var buffer = new SessionEventBuffer();
        using var cts = new CancellationTokenSource();
        var wait = buffer.WaitForStopAsync(TimeSpan.FromSeconds(30), cts.Token);
        cts.Cancel(); // 等待进行中取消（debug_wait 客户端取消的真实形态）
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    [Fact]
    public async Task WaitForStop_DetachedTerminal_ReturnsWithoutWaitingFullTimeout()
    {
        await using var buffer = new SessionEventBuffer();
        buffer.Feed(new[]
        {
            new DebugEvent("s", 1, DateTimeOffset.UtcNow, DebugEventKind.SessionStateChanged,
                new SessionStateChangedPayload(DebugSessionState.Detached, "detached")),
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var stop = await buffer.WaitForStopAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        sw.Stop();
        Assert.Null(stop); // Detached 无停点快照
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Detached 应作终态立即返回，实际耗时 {sw.Elapsed}");
    }

    [Fact]
    public async Task WaitForStop_ClosingBufferWithoutTerminalEvent_ReleasesTheWaitingCaller()
    {
        await using var buffer = new SessionEventBuffer();
        var ct = TestContext.Current.CancellationToken;
        var waiter = buffer.WaitForStopAsync(TimeSpan.FromSeconds(30), ct);

        await buffer.DisposeAsync();

        Assert.Null(await waiter.WaitAsync(TimeSpan.FromSeconds(2), ct));
    }

    [Fact]
    public async Task StopSerial_FlowsFromHitPayloadIntoStopContext()
    {
        await using var buffer = new SessionEventBuffer();
        // 写值等副作用操作要用 StopContext.StopSerial 绑定停点：它必须与引擎事件负载同值原样透传。
        buffer.Feed(new[]
        {
            new DebugEvent("s", 1, DateTimeOffset.UtcNow, DebugEventKind.BreakpointHit,
                new BreakpointHitPayload(3, 8, null, StopSerial: 7)),
        });
        Assert.Equal(7, buffer.LastStop?.StopSerial);

        buffer.Feed(new[]
        {
            new DebugEvent("s", 2, DateTimeOffset.UtcNow, DebugEventKind.StepCompleted,
                new StepCompletedPayload(8, null, "STEP_NORMAL", StopSerial: 9)),
        });
        Assert.Equal(9, buffer.LastStop?.StopSerial);

        buffer.Feed(new[]
        {
            new DebugEvent("s", 3, DateTimeOffset.UtcNow, DebugEventKind.ExceptionHit,
                new ExceptionHitPayload(8, "System.Exception", "boom", null, StopSerial: 11)),
        });
        Assert.Equal(11, buffer.LastStop?.StopSerial);
    }

    [Fact]
    public async Task WaitForStop_RealBreakpointHit_ReturnsStopContextWithBreakpointId()
    {
        var exe = TestTarget.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        using var target = TestTarget.StartDebugTarget("2 4");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited);

        var workToken = ReadMethodToken(Path.ChangeExtension(exe, ".dll"), "Work");
        Assert.True(workToken > 0);

        await using var session = await DebugSession.AttachAsync(target.Id, ExpressionConditionEvaluator.Instance, TestContext.Current.CancellationToken);
        await using var buffer = new SessionEventBuffer();
        buffer.Start(session);
        await Task.Delay(200, TestContext.Current.CancellationToken); // 让消费任务追上缓冲事件

        var bp = await session.SetBreakpointAsync("DebugTarget.dll", workToken, ilOffset: 0, ct: TestContext.Current.CancellationToken);
        Assert.True(bp.IsBound);

        // 先等后继续：WaitForStopAsync 应在断点命中时被 SnapshotChanged 唤醒
        var waitTask = buffer.WaitForStopAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await session.ContinueAsync(TestContext.Current.CancellationToken);

        var stop = await waitTask.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.NotNull(stop);
        Assert.Equal(bp.Id, stop.BreakpointId);
        Assert.Equal(DebugEventKind.BreakpointHit, stop.Kind);
        Assert.Equal(DebugSessionState.Stopped, buffer.CurrentState);

        await session.ContinueAsync(TestContext.Current.CancellationToken); // 恢复让目标退出
        var exitDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < exitDeadline && !target.HasExited) await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.True(target.HasExited, "DebugTarget 在断点恢复后未正常退出");
    }

    [Fact]
    public async Task History_KeepsKeptKindsAndDropsOldestBeyondCap()
    {
        await using var buffer = new SessionEventBuffer();
        var events = new List<DebugEvent>();
        // 投喂 MaxHistory+5=505 条 BreakpointHit + 1 条 EngineLog（共 506）：500 上限挤掉最早 6 条 BP，EngineLog 最后入队必保留
        for (var i = 0; i < SessionEventBuffer.MaxHistory + 5; i++)
            events.Add(new DebugEvent("s", i, DateTimeOffset.UtcNow.AddMilliseconds(i), DebugEventKind.BreakpointHit, null));
        events.Add(new DebugEvent("s", 10_000, DateTimeOffset.UtcNow, DebugEventKind.EngineLog, new EngineLogPayload("info", "hello")));
        buffer.Feed(events);                                         // internal 同步接缝：返回后断言无竞态
        var snap = buffer.SnapshotHistory(out var evictedCount);
        Assert.Equal(SessionEventBuffer.MaxHistory, snap.Count);             // 环形上限
        Assert.Contains(snap, e => e.Kind is DebugEventKind.EngineLog);      // 最新 EngineLog 保留
        Assert.Equal(6, snap[0].Sequence);                 // 最早保留 seq=6（seq 0..5 六条 BP 被挤掉）
        Assert.Equal(10_000L, snap[^1].Sequence);          // 最新一条是 EngineLog
        Assert.Equal(6, evictedCount);                   // 淘汰边界可被查询方如实报告
        for (var i = 1; i < snap.Count; i++) Assert.True(snap[i].Sequence >= snap[i - 1].Sequence); // 按 Sequence 升序
    }

    [Fact]
    public async Task History_OnlyKeepsConfiguredKinds()
    {
        await using var buffer = new SessionEventBuffer();
        // 被排除 kind（BreakpointConditionFailed/BreakpointsChanged/ThreadsChanged）不入历史 → 快照为空
        buffer.Feed(new DebugEvent[] {
            new("s", 1, DateTimeOffset.UtcNow, DebugEventKind.BreakpointConditionFailed, new BreakpointConditionFailedPayload(1, 1, "e")),
            new("s", 2, DateTimeOffset.UtcNow, DebugEventKind.BreakpointsChanged, new BreakpointsChangedPayload([])),
            new("s", 3, DateTimeOffset.UtcNow, DebugEventKind.ThreadsChanged, null),
        });
        Assert.Empty(buffer.SnapshotHistory());
    }

    [Fact]
    public async Task History_ExceptionObserved_KeptForBoundedQuery()
    {
        await using var buffer = new SessionEventBuffer();
        // Phase 04：观察事件复用既有 500 条环形历史（debug_exceptions 查询数据源），不停不改状态
        buffer.Feed(new[]
        {
            new DebugEvent("s", 1, DateTimeOffset.UtcNow, DebugEventKind.ExceptionObserved,
                new ExceptionObservedPayload(3, "System.DivideByZeroException", "value is zero",
                    new FrameLocation("DebugTarget.dll", 0x06000003, 0x10), ExceptionPhase.Unhandled)),
        });
        var snap = buffer.SnapshotHistory();
        var kept = Assert.Single(snap);
        Assert.Equal(DebugEventKind.ExceptionObserved, kept.Kind);
        Assert.Equal(DebugSessionState.None, buffer.CurrentState);   // 观察不改状态
        Assert.Null(buffer.LastStop);                                // 观察不产生停点
    }

    /// <summary>用 System.Reflection.Metadata 读 dll 中指定名方法的 mdMethodDef token。</summary>
    private static int ReadMethodToken(string dllPath, string methodName)
    {
        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs);
        var mr = pe.GetMetadataReader();
        foreach (var th in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(th);
            foreach (var mh in td.GetMethods())
            {
                var md = mr.GetMethodDefinition(mh);
                if (mr.GetString(md.Name) == methodName)
                    return MetadataTokens.GetToken(mh);
            }
        }
        return 0;
    }
}
