using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace DotNetDebugger.Session.Tests;

/// <summary>
/// 表达式求值门面（ExpressionEvaluator.EvaluateAsync）走单次投泵：
/// 双操作数/多段路径在同一停点快照内解析，结果与 debug_frame 同源；字面量表达式不占泵命令。
/// 锚点用 probe 模式 WriteProbe.Run 入口（h/seed 参数自入口即存活）。
/// </summary>
public sealed class ExpressionEvaluateOnPumpTests
{
    [Fact]
    public async Task EvaluateAsync_双操作数路径_同一停点内一致解析()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");
        var ct = TestContext.Current.CancellationToken;

        using var target = TestTarget.StartDebugTarget("probe 5");
        await Task.Delay(800, ct);
        Assert.False(target.HasExited);

        await using var session = await DebugSession.AttachAsync(target.Id, null, ct);
        var events = new List<DebugEvent>();
        _ = ConsumeAsync(session.Events, events);
        await Task.Delay(200, ct);

        var runToken = ReadMethodToken(Path.ChangeExtension(TestTarget.DebugTargetExe, ".dll"), "Run");
        Assert.True(runToken > 0);
        await session.SetBreakpointAsync("DebugTarget.dll", runToken, ilOffset: 0, ct: ct);
        await session.ContinueAsync(ct);
        var tid = await WaitForHitAsync(events);

        // 两个操作数都是路径：一次投泵同时解析，比较结果与逐次 debug_frame 读取一致
        var eq = await ExpressionEvaluator.EvaluateAsync(session, tid, "h.N == h.P.Y", ct);
        Assert.Equal(DebugEvalKind.Scalar, eq.Kind);
        Assert.False((bool)eq.ScalarValue!); // 5 != 2

        var lt = await ExpressionEvaluator.EvaluateAsync(session, tid, "h.P.X < h.N", ct);
        Assert.Equal(true, lt.ScalarValue);

        // 路径 + 字面量：同一条泵命令内解析
        var withLiteral = await ExpressionEvaluator.EvaluateAsync(session, tid, "seed == 0", ct);
        Assert.Equal(true, withLiteral.ScalarValue);

        // 单路径多段（struct 字段链）照旧可读
        var y = await ExpressionEvaluator.EvaluateAsync(session, tid, "h.P.Y", ct);
        Assert.Equal("2", y.Display);
        Assert.Equal("System.Int32", y.TypeName);

        // 错误诊断仍为中文可读（路径段错误由引擎给出）
        var bad = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ExpressionEvaluator.EvaluateAsync(session, tid, "h.Nope", ct));
        Assert.Contains("无此字段", bad.Message);

        // 字面量表达式根本不碰会话：传 null 会话也成立（不白占泵命令）
        var literal = await ExpressionEvaluator.EvaluateAsync(session: null!, threadId: 0, "1 < 2", ct);
        Assert.Equal(true, literal.ScalarValue);

        await session.ContinueAsync(ct);
        await session.DisconnectAsync(ct);
    }

    private static async Task<int> WaitForHitAsync(List<DebugEvent> events)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            lock (events)
            {
                var hit = events.LastOrDefault(e => e.Kind == DebugEventKind.BreakpointHit);
                if (hit?.Payload is BreakpointHitPayload p) return p.ThreadId;
            }
            await Task.Delay(100, TestContext.Current.CancellationToken);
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
