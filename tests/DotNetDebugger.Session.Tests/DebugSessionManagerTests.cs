using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace DotNetDebugger.Session.Tests;

/// <summary>
/// DebugSessionManager 生命周期测试：Launch 真实 DebugTarget（delay 提供 attach/观察窗口）→
/// 状态经 SessionEventBuffer 推进；Close 干净释放。
/// </summary>
public sealed class DebugSessionManagerTests
{
    [Fact]
    public async Task 宿主退出时引擎已断开也要撤销活动会话并释放启动句柄()
    {
        var manager = new DebugSessionManager();
        System.Diagnostics.Process? launchHandle = null;
        var active = await manager.LaunchAndAttachAsync($"\"{TestTarget.DebugTargetExe}\" sleep 30",
            null, process => launchHandle = process, ct: TestContext.Current.CancellationToken);
        using var target = System.Diagnostics.Process.GetProcessById(active.ProcessId);
        try
        {
            await active.Session.DisposeAsync();
            await manager.DisposeAsync();
            Assert.Null(manager.Active);
            Assert.NotNull(launchHandle);
            Assert.Throws<InvalidOperationException>(() => launchHandle.WaitForExit(0));
            Assert.False(target.HasExited);
        }
        finally
        {
            if (!target.HasExited) target.Kill();
            await active.DisposeAsync();
        }
    }

    [Fact]
    public async Task Launch_DebugTarget_StateAdvancesThroughRunning()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        // delay 4s：launch 后有足够窗口观察 Running
        var active = await manager.LaunchAsync($"{TestTarget.DebugTargetExe} 3 4", timeoutSeconds: 15, TestContext.Current.CancellationToken);

        Assert.True(active.Session.ProcessId > 0);
        // 启动后立即打开 Handle：后续 WaitForExitAsync/ExitCode 复用这一已打开的句柄。
        using var target = System.Diagnostics.Process.GetProcessById(active.Session.ProcessId);
        _ = target.Handle;
        var exited = false;

        Assert.NotNull(manager.Active);
        Assert.Same(active, manager.Active);

        Assert.NotNull(manager.GetInfo());

        try
        {
            // Close 只是断开调试：目标须能脱离启动门控独立运行到自然退出（"3 4" = delay 4s 后跑完 Work 退出）。
            // 若引导把继续事件信号发在枚举句柄关闭之后，目标会永远停在 CLR 启动门、Close 后仍不退出。
            await manager.CloseAsync(TestContext.Current.CancellationToken);
            Assert.Null(manager.Active);

            await target.WaitForExitAsync(TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            exited = true;
            Assert.Equal(0, target.ExitCode);
        }
        finally
        {
            // 仅失败路径（未自然退出）回收权威 pid 的目标进程，不留无主进程；清理失败不得掩盖断言。
            if (!exited)
            {
                try { target.Kill(); } catch { /* 已退出/清理失败不掩盖断言 */ }
            }
        }
    }

    [Fact]
    public async Task Attach_ThenContinue_ProcessRunsToExit_BufferTracksExited()
    {
        using var target = TestTarget.StartDebugTarget("2 3");
        await Task.Delay(800, TestContext.Current.CancellationToken); // 等 CLR 加载

        await using var manager = new DebugSessionManager();
        var active = await manager.AttachAsync(target.Id, TestContext.Current.CancellationToken);

        // 显式 continue 让进程运行（P2 引擎 attach 后进程停在初始同步点）
        await active.Session.ContinueAsync(TestContext.Current.CancellationToken);

        // 等 buffer 状态到 Exited（进程 delay 3s 后 Work 跑完退出；兜底 15s）
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && active.Buffer.CurrentState != DebugSessionState.Exited)
            await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(DebugSessionState.Exited, active.Buffer.CurrentState);
        target.WaitForExit(5000);
    }

    [Fact]
    public async Task LaunchAndAttach_CapturesTargetOutput_TailContainsStartupLine()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 3 4", ct: TestContext.Current.CancellationToken);

        // P9：launch 返回时进程冻结在 Main 前——放行后目标才会打印 start 行
        await active.Session.ContinueAsync(TestContext.Current.CancellationToken);

        // DebugTarget 启动即打印 "[DebugTarget] start, ..."——轮询等输出到达（DataReceived 异步回调）
        ProcessOutputLine[] tail = [];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            tail = [.. active.Output!.Tail(50)];
            if (tail.Any(l => l.Text.Contains("[DebugTarget] start"))) break;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Contains(tail, l => l.Text.Contains("[DebugTarget] start"));
        // launch 会话才有 Output；attach 会话为 null 由构造默认保证
        Assert.NotNull(active.Output);

        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LaunchAndAttach_WorkingDirectoryAndEnvironment_AppliedToTarget()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        // 传一个不存在的工作目录应报错
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 0", workingDirectory: "Z:\\no\\such\\dir",
                ct: TestContext.Current.CancellationToken));

        // 用临时目录作工作目录 + 附加环境变量，目标 start 后打印 cwd/env（见 generate-testdata.ps1）
        var wd = Path.Combine(Path.GetTempPath(), "ddm-r1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wd);
        try
        {
            var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 0",
                workingDirectory: wd, environment: "R1_TEST_ENV=r1-value;OTHER=x",
                ct: TestContext.Current.CancellationToken);
            // ProcessId 暴露（R2：launch 会话有目标 pid）
            Assert.True(active.ProcessId > 0);

            await active.Session.ContinueAsync(TestContext.Current.CancellationToken);

            ProcessOutputLine[] tail = [];
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                tail = [.. active.Output!.Tail(50)];
                if (tail.Any(l => l.Text.Contains("[DebugTarget] cwd="))) break;
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            var text = string.Join('\n', tail.Select(l => l.Text));
            Assert.Contains($"[DebugTarget] cwd={wd}", text);
            Assert.Contains("[DebugTarget] env R1_TEST_ENV=r1-value", text);

            await manager.CloseAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Directory.Delete(wd, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LaunchAndAttach_EmptyWorkingDirectory_DefaultsToExeDirectory()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        // workingDirectory 省略 → 空：实际生效工作目录应默认 = exe 所在目录（D，对齐手动启动 exe）
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 0",
            ct: TestContext.Current.CancellationToken);
        Assert.True(active.ProcessId > 0);
        var exeDir = Path.GetDirectoryName(TestTarget.DebugTargetExe);
        Assert.NotNull(exeDir);
        Assert.Equal(exeDir, active.WorkingDirectory);

        // 目标自报 cwd 应与 exe 目录一致（generate-testdata.ps1 打印 [DebugTarget] cwd=）；放行后轮询等输出到达
        await active.Session.ContinueAsync(TestContext.Current.CancellationToken);
        ProcessOutputLine[] tail = [];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            tail = [.. active.Output!.Tail(100, filter: "")];
            if (tail.Any(l => l.Text.Contains("[DebugTarget] cwd="))) break;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Contains($"[DebugTarget] cwd={exeDir}", string.Join('\n', tail.Select(l => l.Text)));

        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ExceptionFilter_NonMatch_SkipsConsumableViaBuffer()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        // throw 模式 + 3s delay（attach 窗口）；抛 System.DivideByZeroException
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 throw 3", ct: TestContext.Current.CancellationToken);

        // 设不匹配的过滤器 → 异常被跳过（引擎 FIRST_CHANCE 计一次）
        await active.Session.SetExceptionBreakpointAsync("System.IO.FileNotFoundException", TestContext.Current.CancellationToken);
        await active.Session.ContinueAsync(TestContext.Current.CancellationToken);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && active.Buffer.CurrentState != DebugSessionState.Exited)
            await Task.Delay(100, TestContext.Current.CancellationToken);

        var (count, lastType) = active.Buffer.ConsumeSkippedExceptions();
        Assert.Equal(1, count);
        Assert.Equal("System.DivideByZeroException", lastType);
        // 消费式清零
        Assert.Equal(0, active.Buffer.ConsumeSkippedExceptions().Count);

        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TraceMode_TracesConsumableViaBuffer()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        // Work(5)：Compute 被调 5 次；trace 断点全程不停
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 5 4", ct: TestContext.Current.CancellationToken);
        var computeToken = ReadMethodToken(Path.ChangeExtension(TestTarget.DebugTargetExe, ".dll"), "Compute");
        Assert.True(computeToken > 0);

        await active.Session.SetBreakpointAsync("DebugTarget.dll", computeToken, 0, mode: DebugBreakpointMode.Trace, ct: TestContext.Current.CancellationToken);
        await active.Session.ContinueAsync(TestContext.Current.CancellationToken);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && active.Buffer.CurrentState != DebugSessionState.Exited)
            await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(DebugSessionState.Exited, active.Buffer.CurrentState);
        var traces = active.Buffer.ConsumeTraces(out var dropped);
        Assert.Equal(5, traces.Count);
        Assert.Equal(0, dropped);
        Assert.All(traces, t => Assert.Contains(t.Variables, v => v.Scope == "arguments"));
        // 消费式清零
        Assert.Equal(0, active.Buffer.PendingTraceCount);
        Assert.Empty(active.Buffer.ConsumeTraces(out _));

        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ForceReset_后可再次attach()
    {
        using var target = TestTarget.StartDebugTarget("1 6");
        await Task.Delay(800, TestContext.Current.CancellationToken);

        await using var manager = new DebugSessionManager();
        var first = await manager.AttachAsync(target.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(manager.Active);

        var reset = await manager.ForceResetAsync(TestContext.Current.CancellationToken);
        Assert.True(reset);
        Assert.Null(manager.Active);

        // reset 后目标未被残留附加 → 可再次 attach
        var again = await manager.AttachAsync(target.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(manager.Active);
        Assert.Equal(target.Id, again.ProcessId);
        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Attach_已有会话_中文拒绝且不触引擎()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        var first = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 8", ct: TestContext.Current.CancellationToken);
        Assert.NotNull(manager.Active);

        // 再次 attach（无论目标是否同一）→ 前置拒绝，不触引擎、不换掉现有会话
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.AttachAsync(first.ProcessId, TestContext.Current.CancellationToken));
        Assert.Contains("已有活动调试会话", ex.Message);
        Assert.Contains("debug_session(action=disconnect)", ex.Message);
        Assert.Same(first, manager.Active); // 原会话保留

        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Attach_失败_不泄漏引擎可再次attach()
    {
        // 先对不存在的 pid attach（必失败）——CreateAsync 失败路径须释放 core，否则残留
        await using var manager = new DebugSessionManager();
        await Assert.ThrowsAnyAsync<Exception>(
            () => manager.AttachAsync(999_999_99, TestContext.Current.CancellationToken));
        Assert.Null(manager.Active);

        // 失败后仍能正常 attach 真实目标（无残留附加/可重试）
        using var target = TestTarget.StartDebugTarget("1 6");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        var active = await manager.AttachAsync(target.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(manager.Active);
        Assert.Equal(target.Id, active.ProcessId);
        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LaunchAndAttach_ExitCodeCapturedOnExited()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 0", ct: TestContext.Current.CancellationToken);
        Assert.False(active.IsAttach);
        await active.Session.ContinueAsync(TestContext.Current.CancellationToken); // launch 返回时冻结在 Main 前——不放行进程永不退出，ExitCode 恒 null
        // 等进程退出（输出缓冲有 [进程已退出 exitCode=N] 标记）；active.ExitCode 由 process.Exited 捕获
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && active.ExitCode is null) await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.NotNull(active.ExitCode);
    }

    [Fact]
    public async Task Attach_MarksIsAttachAndNoExitCode()
    {
        using var target = TestTarget.StartDebugTarget("2 4");
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.False(target.HasExited);

        await using var manager = new DebugSessionManager();
        var active = await manager.AttachAsync(target.Id, TestContext.Current.CancellationToken);
        Assert.True(active.IsAttach);        // attach 标记
        Assert.Null(active.ExitCode);        // attach 无 Process 对象拿退出码
        await manager.CloseAsync(TestContext.Current.CancellationToken); // 断开（目标继续独立运行）
    }

    /// <summary>用 System.Reflection.Metadata 读 dll 中指定名方法的 mdMethodDef token。</summary>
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
}
