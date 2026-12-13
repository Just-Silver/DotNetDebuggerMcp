using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 写值（debug_set 底座）的类型化失败边界：
/// ① 写已在执行前被取消 → 抛未执行类型，目标值不变；
/// ② 写已执行但写后回读失败 → 抛「已写入」类型，绝不当成未写入（内存确已改写）。
/// </summary>
public sealed class WriteCommittedExceptionTests
{
    [Fact]
    public async Task 写后回读失败_抛已写入类型化异常且内存确已改写()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;

        using var target = DebugTargetProcess.Start("probe 5");
        await Task.Delay(800, ct);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, ct);
        var tid = await StopAtRunAsync(core, exe, ct);

        // 注入「写后回读失败」：写 API 已返回，回读前的故障必须包装成已写入类型。
        core.AfterWriteCommittedForTest = () => throw new InvalidOperationException("注入：写后回读失败");
        var ex = await Assert.ThrowsAsync<DebugPathWriteCommittedException>(() =>
            core.SetPathValueAsync(tid, "h", [new PathSegment.Field("N")], new DebugWriteValue.Scalar("77"), ct));

        Assert.Contains("h.N", ex.Path);
        Assert.StartsWith("5", ex.OldDisplay);
        Assert.Contains("注入", ex.InnerException?.Message);
        Assert.Contains("已执行", ex.Message);

        // 类型化的意义：即使回读报错，实际内存已经写入——重新读取必须是 77，而非旧值 5。
        core.AfterWriteCommittedForTest = null;
        var read = await core.EvaluatePathAsync(tid, "h", [new PathSegment.Field("N")], ct);
        Assert.Equal("77", read.Display);

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public async Task 排队未开始就被取消的写值_抛未执行类型且目标值不变()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;

        using var target = DebugTargetProcess.Start("probe 5");
        await Task.Delay(800, ct);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, ct);
        var tid = await StopAtRunAsync(core, exe, ct);

        // 占住泵，确保写值命令在取消时仍在队列（未开始）。
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = core.PostForTestAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        using var cts = new CancellationTokenSource();
        var write = core.SetPathValueAsync(tid, "h", [new PathSegment.Field("N")], new DebugWriteValue.Scalar("88"), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAsync<DebugCommandCanceledException>(() => write);

        release.TrySetResult();
        await blocking.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await core.PostForTestAsync(() => Task.CompletedTask, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);

        var read = await core.EvaluatePathAsync(tid, "h", [new PathSegment.Field("N")], ct);
        Assert.Equal("5", read.Display); // 取消的写值不得出队执行

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    /// <summary>attach → 在 WriteProbe.Run 入口下断点 → Continue → 等命中，返回停点线程 id。</summary>
    private static async Task<int> StopAtRunAsync(DebugEngineCore core, string exe, CancellationToken ct)
    {
        var runToken = ReadMethodToken(Path.ChangeExtension(exe, ".dll"), "Run");
        Assert.True(runToken > 0, "未找到 WriteProbe.Run token（请确认 generate-testdata.ps1 已生成 WriteProbe）");

        var events = new List<DebugEvent>();
        _ = ConsumeAsync(core.Events.ReadAllAsync(), events);
        await Task.Delay(200, ct);
        await core.SetBreakpointAsync("DebugTarget.dll", runToken, ilOffset: 0, ct: ct);
        await core.ContinueAsync(ct);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            lock (events)
            {
                var hit = events.LastOrDefault(e => e.Kind == DebugEventKind.BreakpointHit);
                if (hit?.Payload is BreakpointHitPayload p) return p.ThreadId;
            }
            await Task.Delay(100, ct);
        }
        throw new TimeoutException("等待 WriteProbe.Run 断点命中超时");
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
