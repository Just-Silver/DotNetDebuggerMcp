using DotNetDebugger.Engine.Engine;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 命令取消注册的生命周期契约（F-04）：泵出队即执行、执行完立刻释放取消注册；投递线程可能在
/// 「命令已执行 + 注册已释放」之后才拿到 registration 并赋值。旧实现的裸赋值会把这次注册永久遗留
/// （闭包持有命令直到令牌回收）；必须在赋值后复查并补释放。
/// </summary>
public sealed class CommandRegistrationLeakTests
{
    private static int NewCommand(out DebugEngineCore.PendingCommand command, out TaskCompletionSource started)
    {
        started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        command = new DebugEngineCore.PendingCommand(() => Task.CompletedTask);
        return 0;
    }

    [Fact]
    public void 命令已终结后注册才到达_仍被补释放()
    {
        NewCommand(out var command, out _);
        var before = DebugEngineCore.PendingCommandProbe.LateDisposals;

        // 泵侧顺序：出队 → 执行 → finally 释放注册（此时 registration 仍是默认值）。
        Assert.True(command.TryStart());
        command.Completion.TrySetResult();
        command.DisposeRegistration();

        // 投递线程随后才拿到 registration 并赋值（旧实现到此为止 → 永不释放）。
        using var cts = new CancellationTokenSource();
        command.SetRegistration(cts.Token.Register(() => { }));

        Assert.True(DebugEngineCore.PendingCommandProbe.LateDisposals > before,
            "命令已终结后才到达的取消注册必须被补释放，否则永久遗留");
    }

    [Fact]
    public void 泵先释放注册_投递线程后赋值_不遗漏且各自只释放一次()
    {
        NewCommand(out var command, out _);
        var disposals = DebugEngineCore.PendingCommandProbe.Disposals;
        var late = DebugEngineCore.PendingCommandProbe.LateDisposals;

        // 顺序与上例相反（泵先释放、命令终结信号稍后才置位）：disposed 标志必须独立生效。
        command.DisposeRegistration();
        using var cts = new CancellationTokenSource();
        command.SetRegistration(cts.Token.Register(() => { }));

        // 迟到的注册就地释放（不进 DisposeRegistration 的计数），因此总释放数 = 泵 1 次 + 迟到 1 次。
        Assert.Equal(disposals + 1, DebugEngineCore.PendingCommandProbe.Disposals);
        Assert.Equal(late + 1, DebugEngineCore.PendingCommandProbe.LateDisposals);
    }

    [Fact]
    public void 注册被释放后_取消回调不得再改命令状态_且重复释放只生效一次()
    {
        NewCommand(out var command, out _);
        using var cts = new CancellationTokenSource();
        command.SetRegistration(cts.Token.Register(() => command.TryCancelBeforeStart(cts.Token)));

        var disposals = DebugEngineCore.PendingCommandProbe.Disposals;
        command.DisposeRegistration();
        command.DisposeRegistration();
        Assert.Equal(disposals + 1, DebugEngineCore.PendingCommandProbe.Disposals); // 幂等：只释放一次

        cts.Cancel(); // 注册已释放：回调不再执行，命令仍可正常开始
        Assert.True(command.TryStart());
    }

    [Fact]
    public async Task 正常取消后出队_命令不执行且注册已释放()
    {
        NewCommand(out var command, out _);
        using var cts = new CancellationTokenSource();
        command.SetRegistration(cts.Token.Register(() => command.TryCancelBeforeStart(cts.Token)));

        var disposals = DebugEngineCore.PendingCommandProbe.Disposals;
        cts.Cancel();
        Assert.False(command.TryStart(), "已取消（未开始）的命令出队时必须跳过，绝不执行");
        command.DisposeRegistration();
        Assert.Equal(disposals + 1, DebugEngineCore.PendingCommandProbe.Disposals);
        await Assert.ThrowsAsync<DebugCommandCanceledException>(() => command.Completion.Task);
    }
}
