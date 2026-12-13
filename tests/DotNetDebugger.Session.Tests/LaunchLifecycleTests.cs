using System.Diagnostics;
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

    /// <summary>已 Dispose 的 Process 无法再等待/终止（未释放的启动句柄仍可继续操作）。</summary>
    private static void AssertProcessHandleReleased(Process process)
        => Assert.ThrowsAny<Exception>(() => process.WaitForExit(0));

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
