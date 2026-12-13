using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// debug_set 的停点身份契约（F-01）：写命令必须绑定到「采集时的停点」。
/// 两个 debug 变更调用并发（SDK 允许并发派发）时，泵按 FIFO 先跑 continue、再把新停点折叠为 Stopped，
/// 随后执行写命令——若不校验停点身份，写会落到**新停点**的同名变量（WorkBag 与 WorkScores 都有参数 n），
/// 返回看似合理的「原值→新值」，静默污染目标内存且事后无法撤回。
/// </summary>
public sealed class WriteStopIdentityTests
{
    [Fact]
    public async Task 停点序号_随继续与再停变化()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;
        var dll = Path.ChangeExtension(exe, ".dll");

        using var target = DebugTargetProcess.Start("bag 5");
        await Task.Delay(800, ct);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, ct);

        var events = new List<DebugEvent>();
        _ = ConsumeAsync(core.Events.ReadAllAsync(ct), events);
        await Task.Delay(200, ct);

        Assert.Equal(0, core.StopSerial); // 尚无停点
        await core.SetBreakpointAsync("DebugTarget.dll", ReadMethodToken(dll, "WorkBag"), ilOffset: 0, ct: ct);
        await core.SetBreakpointAsync("DebugTarget.dll", ReadMethodToken(dll, "WorkScores"), ilOffset: 0, ct: ct);

        await core.ContinueAsync(ct);
        await WaitForHitAsync(events, 0);
        var first = core.StopSerial;
        Assert.True(first > 0, "首个断点停点后停点序号应为正数");

        // 继续后旧序号必须立即失效（进程已离开该停点）
        await core.ContinueAsync(ct);
        Assert.True(core.StopSerial > first, "continue 后停点序号应变化");

        await WaitForHitAsync(events, 1);
        Assert.True(core.StopSerial > first, "重停后停点序号应继续增大");

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public async Task 排队先执行continue再执行写_旧停点写被拒且新停点同名变量未污染()
    {
        var exe = TestPaths.DebugTargetExe;
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;
        var dll = Path.ChangeExtension(exe, ".dll");

        using var target = DebugTargetProcess.Start("bag 5");
        await Task.Delay(800, ct);
        var core = new DebugEngineCore();
        await core.AttachAsync(target.Id, ct);

        var events = new List<DebugEvent>();
        _ = ConsumeAsync(core.Events.ReadAllAsync(ct), events);
        await Task.Delay(200, ct);

        // WorkBag 与 WorkScores 都有同名参数 n——两个停点帧里的同名目标。
        await core.SetBreakpointAsync("DebugTarget.dll", ReadMethodToken(dll, "WorkBag"), ilOffset: 0, ct: ct);
        await core.SetBreakpointAsync("DebugTarget.dll", ReadMethodToken(dll, "WorkScores"), ilOffset: 0, ct: ct);
        await core.ContinueAsync(ct);
        var bagTid = await WaitForHitAsync(events, 0);
        var collectedSerial = core.StopSerial;
        Assert.True(collectedSerial > 0);

        // 精确构造审查描述的场景：写命令与 continue 同时排队，且 continue 先入泵。
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = core.PostForTestAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var continueTask = core.ContinueAsync(ct);
        var writeTask = core.SetPathValueAsync(bagTid, "n", [], new DebugWriteValue.Scalar("42"), ct, collectedSerial);
        release.TrySetResult();
        await blocking.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await continueTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var rejected = await Assert.ThrowsAsync<DebugPathWriteNotExecutedException>(() =>
            writeTask.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Contains("未执行", rejected.Message);
        Assert.Equal(collectedSerial, rejected.ExpectedStopSerial);
        Assert.NotEqual(rejected.ExpectedStopSerial, rejected.CurrentStopSerial);

        // 进程此时停在 WorkScores（同名参数 n=5）：旧写若未被拦截就会改成 42。
        var scoresTid = await WaitForHitAsync(events, 1);        var untouched = await core.EvaluatePathAsync(scoresTid, "n", [], ct);
        Assert.Equal("5", untouched.Display);

        // 用当前停点序号写同一目标才允许——拒绝只针对旧停点，不是写能力失效。
        var ok = await core.SetPathValueAsync(scoresTid, "n", [], new DebugWriteValue.Scalar("42"), ct, core.StopSerial);
        Assert.Equal("42", ok.NewDisplay);

        await core.DisposeAsync();
        try { target.Process.Kill(entireProcessTree: true); } catch { }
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
