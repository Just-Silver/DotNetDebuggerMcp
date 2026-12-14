using System.Diagnostics;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 释放必须有已确认的 detach 或目标退出证据。
/// 泵被占住、停态未 detach、重复释放、泵线程内重入释放都不得谎报成功或悬挂。
/// 就绪信号全部来自真实输出/事件，不用固定时延猜测。
/// </summary>
public sealed class ComLifecycleTests
{
    private static void AssertFixture()
        => Assert.True(File.Exists(TestPaths.DebugTargetExe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

    /// <summary>等目标输出出现标志行（真实就绪）；目标退出或超时即失败。</summary>
    private static async Task WaitForOutputAsync(DebugTargetProcess target, string marker, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            string text;
            lock (target.Output) text = target.Output.ToString();
            if (text.Contains(marker, StringComparison.Ordinal)) return;
            Assert.False(target.HasExited, $"等待就绪输出 '{marker}' 前目标已退出。输出：{text}");
            await Task.Delay(50, ct);
        }
        string dump;
        lock (target.Output) dump = target.Output.ToString();
        Assert.Fail($"等待就绪输出 '{marker}' 超时。输出：{dump}");
    }

    /// <summary>等目标输出长度增长（Continue 后真运行）；退出/超时失败。</summary>
    private static async Task WaitForOutputGrowthAsync(DebugTargetProcess target, int beforeLength, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            int len;
            lock (target.Output) len = target.Output.Length;
            if (len > beforeLength) return;
            Assert.False(target.HasExited, "等待运行输出增长前目标已退出");
            await Task.Delay(50, ct);
        }
        Assert.Fail("等待运行输出增长超时（Continue 后未真正运行）");
    }

    private static async Task WaitForExitAsync(DebugTargetProcess target, CancellationToken ct)
    {
        await target.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
    }

    private static async Task KillQuietlyAsync(DebugTargetProcess target)
    {
        try { if (!target.HasExited) target.Process.Kill(entireProcessTree: true); } catch { }
        try { await target.Process.WaitForExitAsync(); } catch { }
    }

    [Fact]
    public async Task 并发释放_第二个调用方等待同一次收口_不提前返回()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        using var target = DebugTargetProcess.Start("sleep 30");
        await WaitForOutputAsync(target, "[DebugTarget] start", ct);
        var core = new DebugEngineCore();
        DebugSession? reattached = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await core.AttachAsync(target.Id, ct);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocking = core.PostForTestAsync(async () =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }, ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            var first = core.DisposeAsync().AsTask();
            // 第二个调用方：收口未完成前不得完成（用挂起闸门而非固定时延判定「未完成」）。
            var second = core.DisposeAsync().AsTask();
            Assert.False(second.IsCompleted, "并发释放的第二个调用方在收口完成前提前返回（把未释放当成功）");
            release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(30), ct);
            await second.WaitAsync(TimeSpan.FromSeconds(30), ct);
            await blocking.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(target.HasExited, "并发释放不得打死目标");
            reattached = await DebugSession.AttachAsync(target.Id, null, ct);
        }
        finally
        {
            release.TrySetResult();
            if (reattached is not null) { try { await reattached.DisposeAsync(); } catch { } }
            try { await core.DisposeAsync(); } catch { /* 已在上方断言/释放 */ }
            await KillQuietlyAsync(target);
        }
    }

    [Fact]
    public async Task 泵被占住释放超时_未确认detach不得报成功()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        using var target = DebugTargetProcess.Start("sleep 60");
        await WaitForOutputAsync(target, "[DebugTarget] start", ct);
        var core = new DebugEngineCore();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DebugSession? reattached = null;
        try
        {
            await core.AttachAsync(target.Id, ct);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocking = core.PostForTestAsync(async () =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }, ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            await Assert.ThrowsAsync<DebugDisposeException>(() =>
                core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct));
            Assert.False(target.HasExited, "未确认释放不得杀死目标");
            await Assert.ThrowsAsync<DebugDisposeException>(() =>
                core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct));

            release.TrySetResult();
            await blocking.WaitAsync(TimeSpan.FromSeconds(10), ct);
            reattached = await DebugSession.AttachAsync(target.Id, null, ct)
                .WaitAsync(TimeSpan.FromSeconds(20), ct);
            await reattached.TerminateAsync(exitCode: 0, ct: ct);
            await WaitForExitAsync(target, ct);
        }
        finally
        {
            release.TrySetResult();
            if (reattached is not null) { try { await reattached.DisposeAsync(); } catch { } }
            try { await core.DisposeAsync(); } catch { }
            await KillQuietlyAsync(target);
        }
    }

    [Fact]
    public async Task 泵线程内两次重入释放_不死锁且外部释放最终确认()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        using var target = DebugTargetProcess.Start("sleep 30");
        await WaitForOutputAsync(target, "[DebugTarget] start", ct);
        var core = new DebugEngineCore();
        DebugSession? again = null;
        try
        {
            await core.AttachAsync(target.Id, ct);
            // 第一次泵内重入 + 第二次泵内重入（已有进行中的收口）：两者都不得等自己线程收口。
            var reentrant = core.PostForTestAsync(async () =>
            {
                await core.DisposeAsync().ConfigureAwait(false);
                await core.DisposeAsync().ConfigureAwait(false);
            }, ct);
            await reentrant.WaitAsync(TimeSpan.FromSeconds(10), ct);

            await core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.False(target.HasExited, "重入释放不得打死目标");
            again = await DebugSession.AttachAsync(target.Id, null, ct);
        }
        finally
        {
            if (again is not null) { try { await again.DisposeAsync(); } catch { } }
            try { await core.DisposeAsync(); } catch { }
            await KillQuietlyAsync(target);
        }
    }

    [Fact]
    public async Task 泵线程内重入遇已有外部释放_泵内不等待外部收口()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        using var target = DebugTargetProcess.Start("sleep 30");
        await WaitForOutputAsync(target, "[DebugTarget] start", ct);
        var core = new DebugEngineCore();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await core.AttachAsync(target.Id, ct);
            // 确定性顺序：泵上命令先占住泵；外部释放先启动；再放行泵上命令在泵内重入释放。
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var onPump = core.PostForTestAsync(async () =>
            {
                entered.TrySetResult();
                // 同步阻塞在泵线程上等闸门（_icorDebug 命令在泵上同步执行的等价形态；
                // await 后续体切回线程池就不再是泵线程重入，语义不同）。
                release.Task.GetAwaiter().GetResult();
                await core.DisposeAsync().ConfigureAwait(false);
            }, ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var external = core.DisposeAsync().AsTask();
            release.TrySetResult();
            // 泵内重入须在时限内返回（旧实现第二次等 completion.Task 必死锁到超时）。
            await onPump.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await external.WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.False(target.HasExited, "外部释放进行时泵内重入不得打死目标");
        }
        finally
        {
            release.TrySetResult();
            try { await core.DisposeAsync(); } catch { }
            await KillQuietlyAsync(target);
        }
    }

    [Fact]
    public async Task 启动失败_释放不掩盖原始错误且无目标时可确认收口()
    {
        var ct = TestContext.Current.CancellationToken;
        // 自创无窗口原生进程（非 .NET、持有 stdin 管道）：cmd 等待 stdin 输入而存活，
        // dbgshim 枚举不到 CLR，启动应在附加前失败。严禁碰触用户进程（不启停 notepad 等）。
        var psi = new ProcessStartInfo("cmd.exe", "/d /q")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var native = Process.Start(psi)!;
        try
        {
            Assert.False(native.HasExited, "自创 cmd 应存活（等 stdin）");
            // dbgshim 对原生进程的失败形态不保证单一类型（无 CLR 的 InvalidOperation / ERROR_PARTIAL_COPY
            // 的 DebugException）；契约是「原始错误透出、非释放错误」，故断言非 DebugDisposeException。
            var sessionError = await Assert.ThrowsAnyAsync<Exception>(() =>
                DebugSession.AttachAsync(native.Id, null, ct));
            Assert.IsNotType<DebugDisposeException>(sessionError);

            var core = new DebugEngineCore();
            await Assert.ThrowsAnyAsync<Exception>(() => core.AttachAsync(native.Id, ct));
            await core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), ct);
            await core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        finally
        {
            try { native.StandardInput.Close(); } catch { }
            try { if (!native.HasExited) native.Kill(entireProcessTree: true); } catch { }
            try { await native.WaitForExitAsync(ct); } catch { }
        }
    }

    [Fact]
    public async Task Terminate运行态_目标退出且停点序号失效()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        using var target = DebugTargetProcess.Start("3000 0");
        await WaitForOutputAsync(target, "[DebugTarget] work", ct);
        var core = new DebugEngineCore();
        try
        {
            await core.AttachAsync(target.Id, ct);
            int beforeLen;
            lock (target.Output) beforeLen = target.Output.Length;
            await core.ContinueAsync(ct);
            await WaitForOutputGrowthAsync(target, beforeLen, ct);
            var before = core.StopSerial;
            await core.TerminateAsync(exitCode: 0, ct: ct);
            Assert.True(core.StopSerial > before, "Terminate 后停点序号必须失效");
            await core.DisposeAsync();
            await WaitForExitAsync(target, ct);
            var exited = false;
            await foreach (var e in core.Events.ReadAllAsync(ct))
                exited |= e.Payload is SessionStateChangedPayload { State: DebugSessionState.Exited };
            Assert.True(exited, "终止后立即释放必须保留真实退出通知");
        }
        finally
        {
            try { await core.DisposeAsync(); } catch { }
            await KillQuietlyAsync(target);
        }
    }

    [Fact]
    public async Task Terminate已退出目标_重复终止幂等不抛()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        using var target = DebugTargetProcess.Start("sleep 30");
        await WaitForOutputAsync(target, "[DebugTarget] start", ct);
        var core = new DebugEngineCore();
        try
        {
            await core.AttachAsync(target.Id, ct);
            await core.TerminateAsync(exitCode: 0, ct: ct);
            await WaitForExitAsync(target, ct);
            await core.TerminateAsync(exitCode: 0, ct: ct);
        }
        finally
        {
            try { await core.DisposeAsync(); } catch { }
            await KillQuietlyAsync(target);
        }
    }

    [Fact]
    public async Task 正常退出目标_释放确认且事件不误报termination_requested为已终止()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        // 目标经启动窗口后自然跑完 Work 正常退出（不经 Terminate）：释放应确认收口，
        // 且会话事件不得把「从未请求终止」误报成 terminated。
        using var target = DebugTargetProcess.Start("3 3");
        await WaitForOutputAsync(target, "[DebugTarget] start", ct);
        var core = new DebugEngineCore();
        try
        {
            await core.AttachAsync(target.Id, ct);
            await core.ContinueAsync(ct);
            await WaitForExitAsync(target, ct);
            await core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct);
            await core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct);
            var states = new List<SessionStateChangedPayload>();
            await foreach (var e in core.Events.ReadAllAsync(ct))
                if (e.Payload is SessionStateChangedPayload state) states.Add(state);
            Assert.NotEmpty(states);
            Assert.DoesNotContain(states, state => state.Reason?.StartsWith("terminat", StringComparison.Ordinal) == true);
        }
        finally
        {
            try { await core.DisposeAsync(); } catch { }
            await KillQuietlyAsync(target);
        }
    }

    [Fact]
    public async Task 目标已退出后释放_重复释放成功()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        using var target = DebugTargetProcess.Start("sleep 30");
        await WaitForOutputAsync(target, "[DebugTarget] start", ct);
        var core = new DebugEngineCore();
        try
        {
            await core.AttachAsync(target.Id, ct);
            target.Process.Kill(entireProcessTree: true);
            await target.Process.WaitForExitAsync(ct);
            await core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct);
            await core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        finally
        {
            try { await core.DisposeAsync(); } catch { }
            await KillQuietlyAsync(target);
        }
    }

    [Fact]
    public async Task 启动点冻结直接释放_不经Disconnect_目标存活且可再附加()
    {
        AssertFixture();
        var ct = TestContext.Current.CancellationToken;
        using var target = DebugTargetProcess.Start("sleep 60");
        await WaitForOutputAsync(target, "[DebugTarget] start", ct);
        var core = new DebugEngineCore();
        DebugSession? again = null;
        try
        {
            await core.AttachAsync(target.Id, ct);
            // 保持附加初始冻结状态，检验宿主退出时没有显式断开命令的路径。
            await core.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct);
            Assert.False(target.HasExited, "直接释放不得打死仍在启动点冻结的目标");
            again = await DebugSession.AttachAsync(target.Id, null, ct);
        }
        finally
        {
            if (again is not null) { try { await again.DisposeAsync(); } catch { } }
            try { await core.DisposeAsync(); } catch { }
            await KillQuietlyAsync(target);
        }
    }

}
