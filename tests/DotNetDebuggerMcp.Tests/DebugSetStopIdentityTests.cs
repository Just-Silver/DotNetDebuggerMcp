using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Session;
using DotNetDebugger.Session.Models;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// debug_set 跨停点写入的宿主闭环（F-01）：工具必须把写绑定到「采集时的停点」，引擎拒绝时回
/// NotExecuted（确定未执行），并且绝不再出现「原值→新值」式的假成功。
/// <para>真实会话入口：LaunchAndAttach → continue → 断点停住 → 并发 debug_continue，再在窗口里写。
/// 注入点 <see cref="DebugSetTool.BeforeWriteForTest"/> 只用于把「写已采集停点、尚未投递」这一瞬间
/// 确定性化（生产为 null）。</para>
/// </summary>
[Collection("AppServices")]
public sealed class DebugSetStopIdentityTests
{
    [Fact]
    public async Task 并发继续后写旧停点_回NotExecuted且目标值未被改动()
    {
        var exe = Path.Combine(Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!, "DebugTarget.exe");
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;
        var dll = Path.ChangeExtension(exe, ".dll");

        var active = await DebugSessionService.Manager.LaunchAndAttachAsync($"{exe} bag 8", timeoutSeconds: 20, ct: ct);
        try
        {
            await active.Session.ContinueAsync(ct);

            // WorkBag 循环体：b/n/i 自每一轮都存活（入口 IL0 局部未初始化，读不可靠）
            var token = ReadMethodToken(dll, "WorkBag");
            var line = WorkBagLoopLine(dll, token);
            await SetLoopBreakpointAsync(line, ct);
            var stop = await WaitStopAsync(active, ct);
            Assert.Equal(DebugEventKind.BreakpointHit, stop.Kind);

            // 写读到「旧停点」后暂停，期间把进程继续到下一个停点（同方法下一轮，同名 b/n/i 仍在）。
            var gateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DebugSetTool.BeforeWriteForTest = async token2 =>
            {
                gateReached.TrySetResult();
                await releaseGate.Task.WaitAsync(token2);
            };

            var setTask = DebugSetTool.DebugSet("n", "42", cancellationToken: ct);
            await gateReached.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);

            await active.Session.ContinueAsync(ct);
            var nextStop = await WaitStopAsync(active, ct, stop.StopSerial);
            Assert.True(nextStop.StopSerial > stop.StopSerial, "继续后应停在新停点（停点序号更大）");

            releaseGate.TrySetResult();
            var text = await setTask.WaitAsync(TimeSpan.FromSeconds(20), ct);

            Assert.Contains("NotExecuted", text);
            Assert.DoesNotContain("已改", text);

            // 新停点里的同名参数未被污染：n 仍是 5。
            var read = await active.Session.EvaluatePathAsync(active.Buffer.StoppedThreadId, "n", [], ct);
            Assert.Equal("5", read.Display);
        }
        finally
        {
            DebugSetTool.BeforeWriteForTest = null;
            await DebugSessionService.Manager.ForceResetAsync(CancellationToken.None);
            try { await DebugSessionService.Manager.TerminateAsync(ct: CancellationToken.None); } catch { }
        }
    }

    [Fact]
    public async Task 引擎已停止_写回NotExecuted而非OutcomeUnknown()
    {
        var exe = Path.Combine(Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!, "DebugTarget.exe");
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;
        var dll = Path.ChangeExtension(exe, ".dll");

        var active = await DebugSessionService.Manager.LaunchAndAttachAsync($"{exe} bag 8", timeoutSeconds: 20, ct: ct);
        try
        {
            await active.Session.ContinueAsync(ct);
            var token = ReadMethodToken(dll, "WorkBag");
            await SetLoopBreakpointAsync(WorkBagLoopLine(dll, token), ct);
            await WaitStopAsync(active, ct);

            // 断点停在「旧停点」，随后从窗口里释放引擎（泵停止）→ 命令确定未执行。
            var gateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DebugSetTool.BeforeWriteForTest = async token2 =>
            {
                gateReached.TrySetResult();
                await releaseGate.Task.WaitAsync(token2);
            };

            var setTask = DebugSetTool.DebugSet("n", "42", cancellationToken: ct);
            await gateReached.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            await active.Session.DisposeAsync();
            releaseGate.TrySetResult();

            var text = await setTask.WaitAsync(TimeSpan.FromSeconds(20), ct);
            Assert.Contains("NotExecuted", text);
            Assert.DoesNotContain("OutcomeUnknown", text);
        }
        finally
        {
            DebugSetTool.BeforeWriteForTest = null;
            await DebugSessionService.Manager.ForceResetAsync(CancellationToken.None);
            try { await DebugSessionService.Manager.TerminateAsync(ct: CancellationToken.None); } catch { }
        }
    }

    private static async Task SetLoopBreakpointAsync(int sourceLine, CancellationToken ct)
    {
        var active = DebugSessionService.Manager.Active ?? throw new InvalidOperationException("无活动会话");
        await active.Session.SetSourceLineBreakpointAsync("DebugTarget.cs", sourceLine, "DebugTarget.dll", ct: ct);
    }

    /// <summary>等到缓冲区出现序号大于 <paramref name="afterStopSerial"/> 的新停点（Stopped），返回该 StopContext。
    /// Continue 返回后缓冲仍保留旧停点快照，只等 Stopped 会立即读回旧停点，故必须以序号递增判定新停点。</summary>
    private static async Task<StopContext> WaitStopAsync(ActiveDebugSession active, CancellationToken ct, long afterStopSerial = 0)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (active.Buffer.CurrentState == DebugSessionState.Stopped && active.Buffer.LastStop is { } stop && stop.StopSerial > afterStopSerial)
                return stop;
            await Task.Delay(50, ct);
        }
        throw new TimeoutException($"等待序号大于 {afterStopSerial} 的断点停点超时");
    }

    /// <summary>WorkBag 循环体第一个可见语句行的源行号（b/n/i 均存活）。</summary>
    private static int WorkBagLoopLine(string dll, int token)
    {
        using var pdb = System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbStream(
            File.OpenRead(Path.ChangeExtension(dll, ".pdb")));
        var method = (System.Reflection.Metadata.MethodDefinitionHandle)
            System.Reflection.Metadata.Ecma335.MetadataTokens.Handle(token);
        var points = pdb.GetMetadataReader().GetMethodDebugInformation(method).GetSequencePoints();
        return points.Where(p => !p.IsHidden).DistinctBy(p => p.StartLine).Skip(1).First().StartLine;
    }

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
