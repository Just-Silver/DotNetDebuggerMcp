using System.Diagnostics;
using SharpSight.Agent.Core;
using SharedTestSupport;
using Xunit;

namespace SharpSight.Agent.Wpf.Tests;

/// <summary>
/// wait-sample 短采样真实回归（net8.0-windows 与 net10.0-windows 夹具，断言只经公开 IPC DTO）：
/// 完整扫描的正匹配/零匹配与完整性证据、白名单属性读取、跟踪节点的附着判定，
/// 以及采样不回读绑定源业务 Getter。夹具与 WpfRuntimeObjectTests 相同（SHARPSIGHT_BINDING_FIXTURES）。
/// </summary>
public sealed class WpfWaitSampleTests
{
    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 按AutomationId唯一命中并读取白名单标量(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");

        var sample = await fixture.WaitSample(new(
            "probeButton", null, null, null, null, AgentWaitProperties.IsEnabled));

        Assert.True(sample.ScanComplete, sample.Reason);
        Assert.True(sample.RootCount >= 1);
        Assert.Equal(1, sample.MatchCount);
        Assert.Equal(probe.Id, sample.NodeId);
        Assert.False(sample.Truncated);
        Assert.False(sample.VisitCapped);
        Assert.Null(sample.Reason);
        Assert.Equal(AgentWaitSampleStates.Read, sample.ValueState);
        Assert.True(sample.Value!.Value.GetBoolean());
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 定位不存在时给出完整扫描的零匹配(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        await fixture.FindNode("probeButton");

        var sample = await fixture.WaitSample(new("no-such-wait-target", null, null, null, null, null));

        Assert.True(sample.ScanComplete, sample.Reason);
        Assert.Equal(0, sample.MatchCount);
        Assert.Null(sample.NodeId);
        Assert.False(sample.Truncated);
        Assert.False(sample.VisitCapped);
        Assert.Null(sample.Reason);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 非白名单属性直接Unsupported不读取(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        await fixture.FindNode("probeButton");

        var sample = await fixture.WaitSample(new(
            "probeButton", null, null, null, null, "ClassName"));

        Assert.False(sample.ScanComplete);
        Assert.Equal(AgentWaitSampleStates.Unsupported, sample.ValueState);
        Assert.Contains("白名单", sample.Reason);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 跟踪节点在树内按节点身份直查并读值(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");

        var sample = await fixture.WaitSample(new(
            null, null, null, null, probe.Id, AgentWaitProperties.IsEnabled));

        Assert.True(sample.ScanComplete);
        Assert.Equal(0, sample.RootCount);
        Assert.Equal(1, sample.MatchCount);
        Assert.Equal(probe.Id, sample.NodeId);
        Assert.Equal(AgentWaitSampleStates.Read, sample.ValueState);
        Assert.True(sample.Value!.Value.GetBoolean());
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 跟踪节点脱树后按失效处理不冒用其它节点(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var probe = await fixture.FindNode("probeButton");
        await fixture.Action("detachProbeButton", "raise-click");

        var sample = await fixture.WaitSample(new(
            null, null, null, null, probe.Id, AgentWaitProperties.IsEnabled));

        // 对象被闭包强引用、弱引用仍存活，必须凭 PresentationSource 附着判定为失效。
        Assert.Equal(0, sample.MatchCount);
        Assert.Contains("已失效", sample.Reason);
        Assert.True(sample.ScanComplete);
        Assert.Null(sample.NodeId);
        Assert.Null(sample.Value);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task Text标量读取不回读绑定源业务Getter(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        await fixture.FindNode("passwordBox");
        var readsBefore = await fixture.Value("passwordReads");

        var sample = await fixture.WaitSample(new(
            "passwordBox", null, null, null, null, AgentWaitProperties.Text));

        // 只读控件自身 Text：敏感业务 Getter 的读取计数不变。
        Assert.Equal(AgentWaitSampleStates.Read, sample.ValueState);
        Assert.Equal(readsBefore, await fixture.Value("passwordReads"));
    }

    private sealed class Fixture(Process process, AgentInstance instance) : IDisposable
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public AgentInstance Instance { get; } = instance;

        public static async Task<Fixture> StartAsync(string framework)
        {
            // 与 build-binding-diagnostic-fixtures.ps1 的 -ArtifactsPath 布局一致；启动前经来源收据拒绝缺证/陈旧产物。
            var exe = BindingFixtureProvenance.RequireVerifiedExe(
                $"wpf/{framework}",
                $"wpf/{framework}/bin/WpfBindingDiagnosticSample/release_{framework}/WpfBindingDiagnosticSample.exe");
            var process = Process.Start(new ProcessStartInfo(exe)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("FIXTURE-OUT: " + e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("FIXTURE-ERR: " + e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                for (var i = 0; i < 100 && !process.HasExited; i++)
                {
                    var instance = AgentClient.Discover().SingleOrDefault(item => item.Pid == process.Id);
                    if (instance is not null)
                    {
                        Assert.Equal("WPF", instance.Framework);
                        return new Fixture(process, instance);
                    }
                    await Task.Delay(100, Token);
                }
                throw new InvalidOperationException($"WPF {framework} 夹具未发布 Agent 实例。");
            }
            catch
            {
                DisposeProcess(process);
                throw;
            }
        }

        public Task<T> Invoke<T>(string method, object request, int timeoutSeconds = 8)
            => AgentClient.InvokeAsync<T>(Instance, method, request, timeoutSeconds, Token);

        public Task<AgentWaitSampleResult> WaitSample(AgentWaitSampleRequest request)
            => Invoke<AgentWaitSampleResult>(AgentProtocol.MethodWaitSample, request);

        public async Task<AgentNode> FindNode(string id, bool allRoots = false)
        {
            var request = new AgentFindRequest(null, null, null, id, 200, 30, null, AgentTreeKind.Visual, allRoots);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var result = await Invoke<AgentFindResult>(AgentProtocol.MethodFind, request);
                var match = result.Nodes.SingleOrDefault(node => node.AutomationId == id);
                if (match is not null) return match;
                await Task.Delay(100, Token);
            }
            throw new InvalidOperationException($"WPF 夹具未找到 {id}。");
        }

        public async Task<AgentActionResult> Action(string id, string verb, bool allRoots = false)
            => await Invoke<AgentActionResult>(AgentProtocol.MethodAction,
                new AgentActionRequest((await FindNode(id, allRoots)).Id, verb, null, 0, null, null));

        public async Task<string> Value(string id)
            => (await Invoke<AgentGetResult>(AgentProtocol.MethodGet,
                new AgentGetRequest((await FindNode(id)).Id, "value"))).Value;

        public void Dispose() => DisposeProcess(process);

        private static void DisposeProcess(Process process)
        {
            using (process)
            {
                try
                {
                    if (process.HasExited) return;
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
        }
    }
}
