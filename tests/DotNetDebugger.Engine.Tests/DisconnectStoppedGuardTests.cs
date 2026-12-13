using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 断开窗口被截停的安全性（F-02）：coreclr 停态裸 detach 会 fail-fast 打死目标（0xC0000409），
/// 与释放兜底的「停态不裸 detach」判定必须一致。
/// <para>触发场景：设了 first-chance 异常断点，<c>DisconnectAsync</c> 的 Continue 之后、Detach 之前，
/// 目标在窗口内抛出匹配异常 → 泵先把进程停到 Stopped，再执行 detach 命令。旧实现按 <c>TryIsRunning</c>
/// 决定是否 Stop，已在停态时直接 <c>TryDetach</c>，会打死目标。</para>
/// </summary>
public sealed class DisconnectStoppedGuardTests
{
    [Fact]
    public async Task 停态下泵内detach_拒绝裸detach_目标存活且仍停在原停点()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;
        var dll = Path.ChangeExtension(exe, ".dll");

        using var target = DebugTargetProcess.Start("2000 8"); // delay 8s 提供 attach 窗口；之后 Work 2000×10ms 长期运行
        await Task.Delay(800, ct);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, ct);

        var events = new List<DebugEvent>();
        _ = ConsumeAsync(core.Events.ReadAllAsync(ct), events);
        await Task.Delay(200, ct);
        await core.SetBreakpointAsync("DebugTarget.dll", ReadMethodToken(dll, "Work"), ilOffset: 0, ct: ct);
        await core.ContinueAsync(ct);
        var tid = await WaitForHitAsync(events, 0);

        // 进程停在断点：泵内 detach 必须拒绝裸 detach（会 fail-fast 打死目标），并如实报告未断开。
        DebugEngineCore.DetachAttemptResult? result = null;
        await core.PostForTestAsync(() =>
        {
            result = core.DetachFromPump();
            return Task.CompletedTask;
        }, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(DebugEngineCore.DetachAttemptResult.StillStopped, result);

        // 目标未被 fail-fast 打死，且仍停在原停点（可继续读变量）——证明「跳过」而非「执行」。
        await Task.Delay(500, ct);
        Assert.False(target.HasExited, "停态裸 detach 不得打死目标");
        var vars = await core.GetVariablesAsync(tid, ct);
        Assert.True(vars.ContainsKey("locals"), "拒绝 detach 后应仍在原停点");

        // 拒绝后会话仍可用：走完整断开序（清过滤/断点 → Continue → detach）能真正断开。
        await core.DisconnectAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        await Task.Delay(300, ct);
        Assert.False(target.HasExited, "完整断开序不应打死目标");
        var second = await DebugSession.AttachAsync(target.Id, null, ct);
        await second.TerminateAsync(exitCode: 0, ct: ct);

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public async Task 断开窗口内被异常断点截停_恢复后重试_目标存活且断开成功()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;

        // 目标循环抛 first-chance 异常并 catch 住：进程长期存活，可验证「断开后仍在运行」。
        using var target = DebugTargetProcess.Start("throwloop 400");
        await Task.Delay(800, ct);

        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, ct);
        var events = new List<DebugEvent>();
        _ = ConsumeAsync(core.Events.ReadAllAsync(ct), events);
        await Task.Delay(200, ct);

        await core.SetExceptionFilterAsync(new ExceptionBreakpointFilter("DivideByZeroException"), ct);
        await core.ContinueAsync(ct);
        await WaitForExceptionHitAsync(events, ct);

        // 第一次 detach 前把进程重新停住（等价于窗口内异常断点再次截停）：
        // 旧实现会直接在停态 detach（无「跳过」日志）；新实现拒绝该次 detach，并重新走完整断开序。
        core.ForceStopBeforeDetachForTest = 1;
        await core.DisconnectAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        await Task.Delay(500, ct);
        Assert.False(target.HasExited, "断开不应打死目标（停态裸 detach 会 fail-fast）");

        // 判别点：必须确实拒绝了停态 detach（旧实现无此日志），随后重试成功断开。
        string logs;
        lock (events)
            logs = string.Join(" | ", events
                .Where(e => e.Payload is EngineLogPayload)
                .Select(e => ((EngineLogPayload)e.Payload!).Level + ":" + ((EngineLogPayload)e.Payload!).Message));
        Assert.Contains("detach 跳过", logs);

        // 已真正断开：可再次附加（残留附加会让 attach 失败）。
        var second = await DebugSession.AttachAsync(target.Id, null, ct);
        await second.TerminateAsync(exitCode: 0, ct: ct);

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    private static string SnapshotOutput(DebugTargetProcess target)
    {
        lock (target.Output) return target.Output.ToString();
    }

    private static async Task<bool> WaitForOutputGrowthAsync(DebugTargetProcess target, string before, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (SnapshotOutput(target).Length > before.Length) return true;
            if (target.HasExited) return false;
            await Task.Delay(100, ct);
        }
        return false;
    }

    private static async Task<int> WaitForHitAsync(List<DebugEvent> events, int expectedCount)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            lock (events)
            {
                var hits = events.Where(e => e.Kind == DebugEventKind.BreakpointHit).ToList();
                if (hits.Count > expectedCount)
                    return Assert.IsType<BreakpointHitPayload>(hits[expectedCount].Payload).ThreadId;
            }
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException($"等待第 {expectedCount + 1} 次断点命中超时");
    }

    private static async Task WaitForExceptionHitAsync(List<DebugEvent> events, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            lock (events)
            {
                if (events.Any(e => e.Kind == DebugEventKind.ExceptionHit)) return;
            }
            await Task.Delay(100, ct);
        }
        string dump;
        lock (events) dump = string.Join(" | ", events.Select(e => e.Kind + ":" + e.Payload?.GetType().Name));
        throw new TimeoutException("等待异常停点超时；事件：" + dump);
    }

    private static async Task ConsumeAsync(IAsyncEnumerable<DebugEvent> src, List<DebugEvent> into)
    {
        await foreach (var e in src) { lock (into) into.Add(e); }
    }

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
