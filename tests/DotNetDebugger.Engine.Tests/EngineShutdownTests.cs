using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 引擎关闭/释放回归：释放必须在 MTA 泵线程内 detach、不得用停点态裸 detach 打死目标；
/// 释放期间排队的命令必须有终结（执行或显式失败），不得留在无人读取的队列里悬挂；
/// 事件 SessionId 必须与 <see cref="DebugSession.SessionId"/> 一致。
/// </summary>
public sealed class EngineShutdownTests
{
    [Fact]
    public async Task 释放_停在断点时_目标继续运行且可再次附加()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        // 8s 启动延迟提供 attach 窗口；Work 2000 次 ×10ms 提供释放后的可观察运行时间。
        using var target = DebugTargetProcess.Start("2000 8");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited);

        var workToken = ReadMethodToken(Path.ChangeExtension(exe, ".dll"), "Work");
        Assert.True(workToken > 0, "DebugTarget 中未找到 Work 方法");

        var events = new List<DebugEvent>();
        var session = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);
        var reader = ConsumeAsync(session.Events, events);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        await session.SetBreakpointAsync("DebugTarget.dll", workToken, ilOffset: 0,
            ct: TestContext.Current.CancellationToken);
        await session.ContinueAsync(TestContext.Current.CancellationToken);

        var hitDeadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < hitDeadline && !events.Any(e => e.Kind == DebugEventKind.BreakpointHit))
            await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Contains(events, e => e.Kind == DebugEventKind.BreakpointHit);

        // 事件身份：所有事件（含引导期回放）必须携带真实会话 id，而不是占位符。
        Assert.NotEqual("session", session.SessionId);
        lock (events) Assert.All(events, e => Assert.Equal(session.SessionId, e.SessionId));

        // 关键：进程停在断点时释放。停点态裸 detach 会 fail-fast 打死目标；正确实现应先恢复再断开。
        var before = SnapshotOutput(target);
        await session.DisposeAsync();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        var after = before;
        while (DateTime.UtcNow < deadline)
        {
            after = SnapshotOutput(target);
            if (after.Length > before.Length) break; // 有新输出 = 真的恢复运行
            if (target.HasExited) break;             // 退出：稍后断言失败（不得当 PASS）
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
        Assert.False(target.HasExited, $"释放后目标进程退出（exitCode={(target.HasExited ? target.Process.ExitCode : (int?)null):X}）——不应被杀。输出：{after}");
        Assert.True(after.Length > before.Length, $"释放后目标未恢复运行（stdout 无新输出）。输出：{after}");

        // 可再次附加 = 没有残留附加。
        var session2 = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);
        await session2.TerminateAsync(exitCode: 0, ct: TestContext.Current.CancellationToken);

        await reader.WaitBounded(2000, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void 构造时传入的会话id_事件原样携带()
    {
        var core = new DebugEngineCore("real-session-id");
        core.Log("info", "引导事件");

        Assert.True(core.Events.TryRead(out var e));
        Assert.Equal("real-session-id", e.SessionId);
    }

    [Fact]
    public async Task 释放期间排队命令必然终结_不悬挂()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        using var target = DebugTargetProcess.Start("sleep 30");
        await Task.Delay(800, TestContext.Current.CancellationToken);

        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, TestContext.Current.CancellationToken);

        // 用一条可控阻塞命令占住泵，再排一条普通命令——释放开始后队列中已有命令（可控竞态）。
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = core.PostForTestAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var queued = core.PostForTestAsync(() => Task.CompletedTask, TestContext.Current.CancellationToken);

        var dispose = core.DisposeAsync().AsTask();
        release.TrySetResult();

        // 排队命令必须执行或显式失败；旧实现会在泵退出后把它永久留在队列里 → 这里超时（红）。
        try { await queued.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); }
        catch (ObjectDisposedException) { /* 显式失败也是终结 */ }
        await blocking.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await dispose.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        // 释放后的投递/结果查询必须立即失败（结果查询曾因忽略投递失败而悬挂）。
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            core.PostForTestAsync(() => Task.CompletedTask, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            core.GetBreakpointsAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        try { target.Process.Kill(entireProcessTree: true); } catch { /* 已退出/已释放 */ }
    }

    [Fact]
    public async Task 排队未开始的命令被取消_不执行且抛类型化未执行异常()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        using var target = DebugTargetProcess.Start("sleep 30");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, TestContext.Current.CancellationToken);

        // 占住泵，确保下一条命令取消时仍在队列（未开始）。
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = core.PostForTestAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var sideEffectRan = false;
        using var cts = new CancellationTokenSource();
        var queued = core.PostForTestAsync(() =>
        {
            sideEffectRan = true;
            return Task.CompletedTask;
        }, cts.Token);
        cts.Cancel();

        var canceled = await Assert.ThrowsAsync<DebugCommandCanceledException>(() =>
            queued.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.IsAssignableFrom<OperationCanceledException>(canceled);

        release.TrySetResult();
        await blocking.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        // 排一条标记命令：它完成时取消命令必然已被出队处理（跳过或错误执行），断言无副作用。
        await core.PostForTestAsync(() => Task.CompletedTask, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(sideEffectRan, "已取消的排队命令不得在出队后执行");

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public async Task 执行中的命令取消_等真实结果不伪报未执行()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        using var target = DebugTargetProcess.Start("sleep 30");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, TestContext.Current.CancellationToken);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var running = core.PostForTestAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        cts.Cancel();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted, "命令已开始执行时取消不得打断等待/伪报未执行");

        release.TrySetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public async Task 取消排队的Terminate_目标仍存活()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        using var target = DebugTargetProcess.Start("sleep 30");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, TestContext.Current.CancellationToken);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = core.PostForTestAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource();
        var terminate = core.TerminateAsync(exitCode: 0, ct: cts.Token);
        await Task.Delay(150, TestContext.Current.CancellationToken); // 确保已排入队列且未开始
        cts.Cancel();
        await Assert.ThrowsAsync<DebugCommandCanceledException>(() => terminate);

        release.TrySetResult();
        await blocking.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await core.PostForTestAsync(() => Task.CompletedTask, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited, "取消前未执行的 Terminate 不得在出队后杀死目标");

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public async Task 停止泵_运行态兜底按清断点StopDetach_目标继续运行且可再附加()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        // 立刻进入 Work 循环（2000×10ms），提供 attach 与兜底 detach 后的持续输出。
        using var target = DebugTargetProcess.Start("2000 0");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, TestContext.Current.CancellationToken);
        var initial = SnapshotOutput(target);
        await core.ContinueAsync(TestContext.Current.CancellationToken);
        // 明确等到目标真的在跑（有新 stdout）再停泵，避免「Continue 后仍在过渡态」导致兜底分支误判。
        var runDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < runDeadline && SnapshotOutput(target).Length <= initial.Length)
            await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.True(SnapshotOutput(target).Length > initial.Length, "Continue 后目标未进入运行态（stdout 无新输出）");
        await Task.Delay(300, TestContext.Current.CancellationToken);

        var before = SnapshotOutput(target);
        // 不先 disconnect，直接停泵 → 走泵线程 finally 的释放兜底。
        await core.RequestPumpStopForTestAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        var after = before;
        while (DateTime.UtcNow < deadline)
        {
            after = SnapshotOutput(target);
            if (after.Length > before.Length) break;
            if (target.HasExited) break;
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
        Assert.False(target.HasExited, $"兜底 detach 不得打死目标。输出：{after}");
        Assert.True(after.Length > before.Length, $"兜底 detach 后目标未继续运行。输出：{after}");

        // 可再次附加 = 运行态兜底确实完成了 detach（coreclr 要求 synchronized，运行态裸 detach 会失败）。
        var engineEvents = new List<DebugEvent>();
        while (core.Events.TryRead(out var e)) engineEvents.Add(e);
        var logText = string.Join(" | ", engineEvents
            .Where(e => e.Payload is EngineLogPayload)
            .Select(e => ((EngineLogPayload)e.Payload!).Level + ":" + ((EngineLogPayload)e.Payload!).Message));
        DebugSession? session = null;
        try
        {
            session = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);
        }
        catch (Exception ex)
        {
            Assert.Fail($"兜底 detach 后再次附加失败：{ex.GetType().Name}: {ex.Message}；引擎日志：{logText}");
        }
        await session!.TerminateAsync(exitCode: 0, ct: TestContext.Current.CancellationToken);
        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    private static string SnapshotOutput(DebugTargetProcess target)
    {
        lock (target.Output) return target.Output.ToString();
    }

    private static async Task ConsumeAsync(IAsyncEnumerable<DebugEvent> src, List<DebugEvent> into)
    {
        await foreach (var e in src) { lock (into) into.Add(e); }
    }

    /// <summary>用 System.Reflection.Metadata 读 DebugTarget.dll 中指定名方法的 mdMethodDef token。</summary>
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
                if (mr.GetString(mr.GetMethodDefinition(mh).Name) == methodName)
                    return MetadataTokens.GetToken(mh);
            }
        }
        return 0;
    }
}
