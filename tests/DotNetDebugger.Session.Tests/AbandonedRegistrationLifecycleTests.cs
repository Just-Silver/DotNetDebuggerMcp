using System.Diagnostics;
using Xunit;

namespace DotNetDebugger.Session.Tests;

/// <summary>
/// 放弃的 CLR 启动注册生命周期：启动等待超时后目标仍存活且从不加载 CLR 时，注册不得无人持有，
/// 目标退出或管理器释放后必须排空，且收口不得触碰目标进程。
/// </summary>
public sealed class AbandonedRegistrationLifecycleTests
{
    [Fact]
    public async Task 放弃的启动注册由管理器持有并可观察计数()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var manager = new DebugSessionManager();
        Process? launched = null;
        try
        {
            Assert.Equal(0, manager.PendingAbandonedRegistrations);
            await AbandonStartupAsync(manager, process => launched = CaptureHandle(process), ct);
            await WaitForPendingCountAsync(manager, 1, ct);
            Assert.NotNull(launched);
            Assert.False(launched!.HasExited, "弃置后目标应继续存活（ping -t 不应被收尾触碰）。");
        }
        finally
        {
            KillIfAlive(launched);
        }
    }

    [Fact]
    public async Task 目标退出后放弃的启动注册排空()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var manager = new DebugSessionManager();
        Process? launched = null;
        try
        {
            await AbandonStartupAsync(manager, process => launched = CaptureHandle(process), ct);
            await WaitForPendingCountAsync(manager, 1, ct);
            Assert.NotNull(launched);
            launched!.Kill(entireProcessTree: true);
            await launched.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
            await WaitForPendingCountAsync(manager, 0, ct);
        }
        finally
        {
            KillIfAlive(launched);
        }
    }

    [Fact]
    public async Task 存在待处理放弃注册时管理器释放限时清零且不影响目标()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = new DebugSessionManager();
        Process? launched = null;
        try
        {
            await AbandonStartupAsync(manager, process => launched = CaptureHandle(process), ct);
            await WaitForPendingCountAsync(manager, 1, ct);
            Assert.NotNull(launched);

            var stopwatch = Stopwatch.StartNew();
            await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10),
                $"释放存在待处理放弃注册时未限时完成：耗时 {stopwatch.Elapsed}。");
            await WaitForPendingCountAsync(manager, 0, ct);
            Assert.False(launched!.HasExited, "释放不得终止或冻结弃置注册的目标进程。");

            // 重复释放安全。
            await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(0, manager.PendingAbandonedRegistrations);
        }
        finally
        {
            KillIfAlive(launched);
            await manager.DisposeAsync();
        }
    }

    /// <summary>制造一份放弃注册：ping 永不加载 CLR，1 秒启动等待超时后目标继续存活。</summary>
    private static async Task AbandonStartupAsync(DebugSessionManager manager, Action<Process> onStarted, CancellationToken ct)
    {
        var pingPath = Path.Combine(
            Environment.GetEnvironmentVariable("WINDIR") ?? @"C:\Windows", "System32", "ping.exe");
        await Assert.ThrowsAsync<TimeoutException>(() =>
            manager.LaunchAndAttachAsync($"\"{pingPath}\" -t 127.0.0.1", configureStartInfo: null,
                timeoutSeconds: 1, onProcessStarted: onStarted, ct: ct));
    }

    /// <summary>管理器失败清理会释放它持有的同一 Process 对象；测试用独立句柄观察/收尾目标。</summary>
    private static Process CaptureHandle(Process process)
    {
        var handle = Process.GetProcessById(process.Id);
        // 原始句柄必须在退出前取：退出后 Process.Handle 会拒绝重开已退出进程对象。
        _ = handle.Handle;
        return handle;
    }

    private static async Task WaitForPendingCountAsync(DebugSessionManager manager, int expected, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (manager.PendingAbandonedRegistrations != expected && DateTime.UtcNow < deadline)
            await Task.Delay(50, ct);
        Assert.Equal(expected, manager.PendingAbandonedRegistrations);
    }

    private static void KillIfAlive(Process? process)
    {
        try
        {
            if (process is not null && !process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { /* 已退出/已释放：仅测试收尾 */ }
        finally { process?.Dispose(); }
    }
}
