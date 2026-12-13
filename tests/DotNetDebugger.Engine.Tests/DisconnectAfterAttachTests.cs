using DotNetDebugger.Engine.Session;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// attach 后立刻断开（用户最常见的「先看一眼就撤」）：目标仍在初始冻结态，detach 不应因
/// CORDBG_E_PROCESS_NOT_SYNCHRONIZED 失败，且目标必须继续独立运行。
/// </summary>
public sealed class DisconnectAfterAttachTests
{
    [Fact]
    public async Task Attach后立即断开_成功且目标继续运行()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        using var target = DebugTargetProcess.Start("5 5");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited);

        await using var session = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);

        await session.DisconnectAsync(TestContext.Current.CancellationToken);

        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited, "断开调试后目标应继续独立运行");
    }

    [Fact]
    public async Task Attach后立即断开_目标阻塞在Sleep中()
    {
        // 复现现场：目标主线程阻塞在 Thread.Sleep（attach 时刻无托管代码执行点）
        using var target = DebugTargetProcess.Start("sleep 12");
        await Task.Delay(800, TestContext.Current.CancellationToken);

        await using var session = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);

        await session.DisconnectAsync(TestContext.Current.CancellationToken);

        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited);
    }

    /// <summary>
    /// 反复「附加后立即断开」：断开的 Stop 与 Detach 若分成两条泵命令，两命令之间泵排空到的
    /// 事件会被 Continue，把 stop counter 清零（进程恢复运行），随后 Detach 报
    /// CORDBG_E_PROCESS_NOT_SYNCHRONIZED——attach 后的初始事件流（LoadModule/CreateThread…）
    /// 恰好持续落在该窗口，重复多次以稳定复现该竞速。
    /// </summary>
    [Fact]
    public async Task 反复附加立即断开_每次都成功且目标持续运行()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        using var target = DebugTargetProcess.Start("sleep 60");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited);

        for (var i = 0; i < 20; i++)
        {
            await using var session = await DebugSession.AttachAsync(target.Id, null, TestContext.Current.CancellationToken);
            await session.DisconnectAsync(TestContext.Current.CancellationToken);
        }

        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited, "断开调试后目标应继续独立运行");
    }
}
