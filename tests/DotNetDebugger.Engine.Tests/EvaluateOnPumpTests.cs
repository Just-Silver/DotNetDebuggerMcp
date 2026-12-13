using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 单次投泵求值入口（EvaluateOnPumpAsync）：一次泵命令内完成全部路径解析（同一停点快照），
/// 与逐次 EvaluatePathAsync 结果一致；排队未开始时取消不执行（抛未执行类型、不留副作用）。
/// 锚点用 probe 模式 WriteProbe.Run 入口（h/arr/seed 参数自入口即存活）。
/// </summary>
public sealed class EvaluateOnPumpTests
{
    [Fact]
    public async Task 一次投泵读多段路径_同一停点且与逐次读取一致()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;

        using var target = DebugTargetProcess.Start("probe 5");
        await Task.Delay(800, ct);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, ct);
        var tid = await StopAtRunAsync(core, exe, ct);

        // 一条泵命令内连续解析三条路径（逐次投泵版本会被排在其间的命令改变停点帧）
        string? xDisplay = null, arr0Display = null;
        var n = await core.EvaluateOnPumpAsync(resolve =>
        {
            xDisplay = resolve(tid, "h", [new PathSegment.Field("P"), new PathSegment.Field("X")]).Display;
            arr0Display = resolve(tid, "arr", [new PathSegment.Index(0)]).Display;
            return resolve(tid, "h", [new PathSegment.Field("N")]);
        }, ct);

        Assert.Equal("5", n.Display);
        Assert.Equal("1", xDisplay);  // h.P.X（struct 字段链）
        Assert.Equal("3", arr0Display); // arr[0]

        // 与逐次读取同源：同一次停点下各单路径结果一致
        var nAlone = await core.EvaluatePathAsync(tid, "h", [new PathSegment.Field("N")], ct);
        var xAlone = await core.EvaluatePathAsync(tid, "h", [new PathSegment.Field("P"), new PathSegment.Field("X")], ct);
        Assert.Equal(n.Display, nAlone.Display);
        Assert.Equal(xDisplay, xAlone.Display);

        // 错误语义不变：未知根仍在泵内给出中文诊断（附可用变量）
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            core.EvaluateOnPumpAsync(resolve => resolve(tid, "noSuchVar", []), ct));
        Assert.Contains("栈顶帧无变量", ex.Message);

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public async Task 排队未开始时取消_抛未执行类型且回调不运行()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;

        using var target = DebugTargetProcess.Start("probe 5");
        await Task.Delay(800, ct);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, ct);
        var tid = await StopAtRunAsync(core, exe, ct);

        // 占住泵，保证求值命令被取消时仍在队列（未开始）
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = core.PostForTestAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var executed = false;
        using var cts = new CancellationTokenSource();
        var read = core.EvaluateOnPumpAsync(resolve =>
        {
            executed = true;
            return resolve(tid, "h", [new PathSegment.Field("N")]);
        }, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAsync<DebugCommandCanceledException>(() => read);

        release.TrySetResult();
        await blocking.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await core.PostForTestAsync(() => Task.CompletedTask, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.False(executed); // 未开始即取消：命令不得出队执行
        var n = await core.EvaluatePathAsync(tid, "h", [new PathSegment.Field("N")], ct);
        Assert.Equal("5", n.Display); // 停点与目标状态不受影响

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
