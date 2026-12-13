using DotNetDebugger.Engine.Engine;
using Xunit;

namespace DotNetDebugger.Session.Tests;

/// <summary>
/// 终止会话的生命周期契约（真实 DebugTarget）：
/// 取消且命令未执行时不得误杀目标、不得丢弃原会话；并发入口只能有一次真正结束会话。
/// </summary>
public sealed class TerminateLifecycleTests
{
    [Fact]
    public async Task Terminate_取消未执行_不杀目标且保留原会话可继续操作()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 60",
            ct: TestContext.Current.CancellationToken);
        try
        {
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();

            // 引擎在命令开始执行前取消：命令未执行、无副作用。
            OperationCanceledException? canceledError = null;
            try { await manager.TerminateAsync(ct: canceled.Token); }
            catch (OperationCanceledException ex) { canceledError = ex; }

            // 取消未执行 ≠ 终止失败：目标绝不能被兜底强杀，活动会话书签也必须保留；
            // 并以 DebugCommandCanceledException 如实上报「未执行」。
            Assert.True(active.IsLaunchedProcessAlive());
            Assert.Same(active, manager.Active);
            Assert.IsType<DebugCommandCanceledException>(canceledError);

            // 原会话仍可操作：放行后还能用新令牌真正终止。
            await active.Session.ContinueAsync(TestContext.Current.CancellationToken);
            Assert.True(await manager.TerminateAsync(ct: TestContext.Current.CancellationToken));
            Assert.Null(manager.Active);
            Assert.True(await WaitUntilExitedAsync(active.ProcessId, 5000));
        }
        finally
        {
            // 断言中途失败也收口目标（存在活动会话时才会真正终止）。
            try { await manager.TerminateAsync(ct: TestContext.Current.CancellationToken); } catch { }
        }
    }

    [Fact]
    public async Task Terminate_并发第二入口_只结束一次且不抛异常()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 60",
            ct: TestContext.Current.CancellationToken);
        try
        {
            // 两个入口并发终止同一会话：生命周期互斥保证一个真正结束，另一个看到已无会话后返回 false。
            var results = await Task.WhenAll(
                manager.TerminateAsync(ct: TestContext.Current.CancellationToken),
                manager.TerminateAsync(ct: TestContext.Current.CancellationToken));

            Assert.Equal(1, results.Count(terminated => terminated));
            Assert.Null(manager.Active);
            Assert.True(await WaitUntilExitedAsync(active.ProcessId, 5000));
        }
        finally
        {
            try { await manager.TerminateAsync(ct: TestContext.Current.CancellationToken); } catch { }
        }
    }

    private static async Task<bool> WaitUntilExitedAsync(int processId, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(processId);
                if (process.HasExited) return true;
            }
            catch (ArgumentException)
            {
                return true; // 已无该 pid
            }
            await Task.Delay(50);
        }
        return false;
    }
}
