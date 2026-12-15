using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Engine.Models;
using Xunit;

namespace DotNetDebugger.Session.Tests;

/// <summary>
/// 启动子进程的 stdio/生命周期契约：目标 stdin 必须明确 EOF（不继承宿主 MCP stdio 输入），
/// CLR 启动前目标退出要立即失败并带诊断，等待超时/取消都必须释放启动句柄。
/// </summary>
public sealed class LaunchLifecycleTests
{
    [Fact]
    public void CreateLaunchPlan_RedirectsStandardInput_SoTargetCannotReadHostProtocolInput()
    {
        var plan = DebugSessionManager.CreateLaunchPlan($"\"{TestTarget.DebugTargetExe}\" 1 0");

        // .NET 在未重定向 stdin 时把宿主 STD_INPUT 句柄交给子进程——MCP server 的 stdin 承载协议帧。
        Assert.True(plan.StartInfo.RedirectStandardInput);
    }

    [Fact]
    public async Task LaunchAndAttach_TargetExitsBeforeClrStartup_FailsFastWithExitDiagnostics()
    {
        await using var manager = new DebugSessionManager();
        var stopwatch = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            manager.LaunchAndAttachAsync("cmd /c exit 7", timeoutSeconds: 8,
                ct: TestContext.Current.CancellationToken));

        stopwatch.Stop();
        Assert.Contains("过早退出", ex.Message);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"目标已退出却仍等到截止：耗时 {stopwatch.Elapsed}。");
        Assert.Null(manager.Active);
    }

    [Fact]
    public async Task LaunchAndAttach_Timeout_ReleasesLaunchedProcessHandle()
    {
        await using var manager = new DebugSessionManager();
        Process? launched = null;
        try
        {
            var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
                manager.LaunchAndAttachAsync("cmd /c ping -n 4 127.0.0.1", configureStartInfo: null,
                    timeoutSeconds: 1,
                    onProcessStarted: process => launched = process,
                    ct: TestContext.Current.CancellationToken));
            Assert.Contains("超时", ex.Message);
            Assert.NotNull(launched);
            AssertProcessHandleReleased(launched);
        }
        finally
        {
            KillIfAlive(launched);
        }
    }

    [Fact]
    public async Task LaunchAndAttach_Cancellation_ReleasesLaunchedProcessHandle()
    {
        await using var manager = new DebugSessionManager();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        Process? launched = null;
        try
        {
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                manager.LaunchAndAttachAsync("cmd /c ping -n 20 127.0.0.1", configureStartInfo: null,
                    timeoutSeconds: 30,
                    onProcessStarted: process => launched = process,
                    ct: cts.Token));
            Assert.True(cts.IsCancellationRequested);
            Assert.NotNull(launched);
            AssertProcessHandleReleased(launched);
        }
        finally
        {
            KillIfAlive(launched);
        }
    }

    [Fact]
    public async Task LaunchAndAttach_StdinTarget_SeesEofAndExits()
    {
        await using var manager = new DebugSessionManager();
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} stdin",
            ct: TestContext.Current.CancellationToken);
        try
        {
            await active.Session.ContinueAsync(TestContext.Current.CancellationToken);

            ProcessOutputLine[] tail = [];
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && active.ExitCode is null && active.Buffer.CurrentState != DebugSessionState.Exited)
            {
                tail = [.. active.Output!.Tail(50)];
                if (tail.Any(l => l.Text.Contains("[DebugTarget] stdin="))) break;
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            tail = [.. active.Output!.Tail(50)];
            Assert.Contains(tail, l => l.Text.Contains("[DebugTarget] stdin=[]"));
        }
        finally
        {
            await manager.TerminateAsync(0, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task LaunchAndAttach_PreCanceled_DoesNotStartTargetProcess()
    {
        await using var manager = new DebugSessionManager();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var started = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.LaunchAndAttachAsync("cmd /c exit 0", configureStartInfo: null,
                onProcessStarted: _ => started = true, ct: cts.Token));

        Assert.False(started);
        Assert.Null(manager.Active);
    }

    [Fact]
    public async Task LaunchAndAttach_ExposesLaunchPlanApplicationNameForSessionEvidence()
    {
        await using var manager = new DebugSessionManager();
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 0",
            ct: TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal("DebugTarget", active.ApplicationName);
        }
        finally
        {
            await manager.CloseAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>无参数短目标（delay=0）：启动返回时目标必须仍冻结在 Main 前（无输出、未退出），
    /// 随后设置的 Work 断点必须命中——证明附加完成于运行时放行之前、且模块绑定生效。</summary>
    [Fact]
    public async Task LaunchAndAttach_NoArgsShortTarget_FrozenAtReturn_ThenFirstWorkBreakpointHits()
    {
        var token = ReadMethodToken(Path.ChangeExtension(TestTarget.DebugTargetExe, ".dll"), "Work");
        Assert.NotEqual(0, token);
        for (var i = 0; i < 8; i++)
        {
            await using var manager = new DebugSessionManager();
            var active = await manager.LaunchAndAttachAsync(TestTarget.DebugTargetExe,
                timeoutSeconds: 20, ct: TestContext.Current.CancellationToken);
            try
            {
                using (var probe = Process.GetProcessById(active.ProcessId))
                    Assert.False(probe.HasExited, $"第 {i + 1} 轮：启动返回时目标已退出，首次执行窗口丢失。");
                Assert.DoesNotContain(active.Output!.Tail(50), l => l.Text.Contains("[DebugTarget] start"));
                var ct = TestContext.Current.CancellationToken;
                // 第一轮让消费者停在断点登记事件，确保继续已生效而缓冲仍显示入口停点。
                using var resume = new ManualResetEventSlim();
                var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (i == 0) active.Buffer.BreakpointsChanged += items =>
                {
                    if (items.Count == 0 || !blocked.TrySetResult()) return;
                    resume.Wait(TimeSpan.FromSeconds(15), ct);
                };
                var breakpoint = await active.Session.SetBreakpointAsync("DebugTarget.dll", token, 0, ct: ct);
                Task<Models.StopContext?> pending;
                try
                {
                    if (i == 0) await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                    await active.Session.ContinueAsync(ct);
                    pending = active.Buffer.WaitForStopAsync(TimeSpan.FromSeconds(15), ct);
                }
                finally { resume.Set(); }
                var stop = await pending;
                Assert.NotNull(stop);
                Assert.Equal(breakpoint.Id, stop!.BreakpointId);
                var modules = await active.Session.GetModulesAsync(TestContext.Current.CancellationToken);
                Assert.Contains(modules, m => string.Equals(m.Name, "DebugTarget.dll", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                await manager.TerminateAsync(0, TestContext.Current.CancellationToken);
            }
        }
    }

    private static int ReadMethodToken(string dllPath, string methodName)
    {
        using var fs = File.OpenRead(dllPath);
        using var pe = new System.Reflection.PortableExecutable.PEReader(fs);
        var mr = pe.GetMetadataReader();
        foreach (var th in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(th);
            foreach (var mh in td.GetMethods())
            {
                if (mr.GetString(mr.GetMethodDefinition(mh).Name) == methodName)
                    return System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(mh);
            }
        }
        return 0;
    }

    /// <summary>启动/入口窗口内取消：失败只释放本次引擎会话，不发布半成品会话，后续 launch 仍可成功。
    /// 取消不得杀死或冻结已启动的目标：无参数短目标被放行后必须自行跑完 Main 并自然退出。</summary>
    [Fact]
    public async Task LaunchAndAttach_CancelDuringStartup_LeavesNoSession_ThenNextLaunchSucceeds()
    {
        await using var manager = new DebugSessionManager();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Process? launched = null;
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                manager.LaunchAndAttachAsync(TestTarget.DebugTargetExe, null, process =>
                {
                    // 独立句柄：管理器失败清理会释放它持有的同一 Process 对象，测试不能用它等退出。
                    // 原始句柄必须在退出前取：退出后 Process.Handle 会拒绝重开已退出进程对象。
                    launched = Process.GetProcessById(process.Id);
                    _ = launched.Handle;
                    cts.Cancel();
                }, ct: cts.Token));
            Assert.Null(manager.Active);
            Assert.NotNull(launched);
            var exited = await WaitForNaturalExitAsync(launched!, TestContext.Current.CancellationToken);
            Assert.True(exited,
                $"取消后无参数短目标未自然退出（pid={launched.Id}）：它被留在 CLR 启动门或挂起状态，而不是被放行运行。");
            Assert.Equal(0, launched.ExitCode);
        }
        finally
        {
            KillIfAlive(launched);
        }

        long? publishedStop = null;
        manager.ActiveSessionChanged += session => publishedStop = session?.InitialEntryStopSerial;
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 0",
            ct: TestContext.Current.CancellationToken);
        Assert.Same(manager.Active, active);
        Assert.NotEqual(0, active.InitialEntryStopSerial);
        Assert.Equal(active.InitialEntryStopSerial, publishedStop);
        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LaunchAndAttach_CancelPendingLaunch_TargetExitsNaturally()
    {
        await using var manager = new DebugSessionManager();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Process? launched = null;
        try
        {
            var pending = manager.LaunchAndAttachAsync(TestTarget.DebugTargetExe, null, process =>
            {
                launched = Process.GetProcessById(process.Id);
                _ = launched.Handle;
            }, ct: cts.Token);
            // 启动调用在恢复主线程后才首次异步让出。此时取消不依赖机器启动耗时。
            Assert.False(pending.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Null(manager.Active);
            Assert.NotNull(launched);
            var exited = await WaitForNaturalExitAsync(launched!, TestContext.Current.CancellationToken);
            Assert.True(exited,
                $"恢复后取消无参数短目标未自然退出（pid={launched.Id}）：启动门唤醒在注销时被错过。");
            Assert.Equal(0, launched.ExitCode);
        }
        finally
        {
            KillIfAlive(launched);
        }
    }

    [Fact]
    public async Task 会话变更观察者抛错时已建立的调试仍可使用且其他观察者收到通知()
    {
        await using var manager = new DebugSessionManager();
        ActiveDebugSession? observed = null;
        manager.ActiveSessionChanged += _ => throw new InvalidOperationException("observer failed");
        manager.ActiveSessionChanged += session => observed = session;
        var active = await manager.LaunchAndAttachAsync(TestTarget.DebugTargetExe, ct: TestContext.Current.CancellationToken);
        Assert.Same(active, observed);
        Assert.NotEmpty(await active.Session.GetModulesAsync(TestContext.Current.CancellationToken));
        await manager.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Null(observed);
        Assert.Null(manager.Active);
    }

    /// <summary>顺序替换：第二次 launch 激活后成为唯一活动会话且可继续执行，第一次会话被后台断开释放（不影响新会话）。</summary>
    [Fact]
    public async Task LaunchAndAttach_SecondLaunchReplacesFirst_NewSessionStaysActive()
    {
        await using var manager = new DebugSessionManager();
        var first = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} sleep 10",
            ct: TestContext.Current.CancellationToken);
        var firstPid = first.ProcessId;
        try
        {
            var second = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 0",
                ct: TestContext.Current.CancellationToken);
            Assert.Same(second, manager.Active);
            await second.Session.ContinueAsync(TestContext.Current.CancellationToken);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && second.ExitCode is null
                   && second.Buffer.CurrentState != DebugSessionState.Exited)
                await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.True(second.ExitCode == 0 || second.Buffer.CurrentState == DebugSessionState.Exited);
            Assert.Same(second, manager.Active);
            await manager.CloseAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            try
            {
                using var probe = Process.GetProcessById(firstPid);
                if (!probe.HasExited) probe.Kill();
            }
            catch { }
        }
    }

    /// <summary>已 Dispose 的 Process 无法再等待/终止（未释放的启动句柄仍可继续操作）。</summary>
    private static void AssertProcessHandleReleased(Process process)
        => Assert.ThrowsAny<Exception>(() => process.WaitForExit(0));

    /// <summary>异步等待探针进程自然退出：超时只返回 false（不杀进程，收尾由 KillIfAlive 释放探针）。</summary>
    private static async Task<bool> WaitForNaturalExitAsync(Process process, CancellationToken ct)
    {
        try
        {
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    private static void KillIfAlive(Process? process)
    {
        try
        {
            if (process is not null && !process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { /* 已释放/已退出：仅测试收尾 */ }
        finally { process?.Dispose(); }
    }
}
