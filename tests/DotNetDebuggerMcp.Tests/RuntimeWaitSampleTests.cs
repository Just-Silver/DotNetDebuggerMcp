using System.Diagnostics;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// wait-sample 短采样真实回归（直接经 AgentClient 调用目标进程内 Agent，不经宿主参数层）：
/// 完整扫描的正匹配/零匹配与完整性证据、定位字段全等口径（不作子串放宽）、白名单属性读取、
/// 密码输入的 Text 原值返回与响应文本预算（TooLong 不回传截断值）。
/// 与其它 ui_* 用例串行。
/// </summary>
[Collection("UiTools")]
public sealed class RuntimeWaitSampleTests
{
    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task 按AutomationId唯一命中并读取白名单标量(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var node = await FindNodeAsync(instance, "nameBox");

            var sample = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest("nameBox", null, null, null, null, AgentWaitProperties.IsEnabled));

            Assert.True(sample.ScanComplete, sample.Reason);
            Assert.True(sample.RootCount >= 1);
            Assert.Equal(1, sample.MatchCount);
            Assert.Equal(node.Id, sample.NodeId);
            Assert.False(sample.Truncated);
            Assert.False(sample.VisitCapped);
            Assert.Null(sample.Reason);
            Assert.Equal(AgentWaitSampleStates.Read, sample.ValueState);
            Assert.True(sample.Value!.Value.GetBoolean());
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task 定位不存在时给出完整扫描的零匹配(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            await FindNodeAsync(instance, "nameBox");

            var sample = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest("no-such-wait-target", null, null, null, null, null));

            Assert.True(sample.ScanComplete, sample.Reason);
            Assert.Equal(0, sample.MatchCount);
            Assert.Null(sample.NodeId);
            Assert.False(sample.Truncated);
            Assert.False(sample.VisitCapped);
            Assert.Null(sample.Reason);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task 非白名单属性直接Unsupported不读取(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            await FindNodeAsync(instance, "nameBox");

            var sample = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest("nameBox", null, null, null, null, "ClassName"));

            Assert.False(sample.ScanComplete);
            Assert.Equal(AgentWaitSampleStates.Unsupported, sample.ValueState);
            Assert.Contains("白名单", sample.Reason);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task Text定位按全等匹配不作子串放宽(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            await InputAsync(instance, nameBox.Id, "wait-exact-probe", commit: false);

            var exact = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest(null, null, "wait-exact-probe", null, null, null));
            Assert.True(exact.ScanComplete, exact.Reason);
            Assert.Equal(1, exact.MatchCount);
            Assert.Equal(nameBox.Id, exact.NodeId);
            Assert.Null(exact.ValueState);
            Assert.Null(exact.Value);

            // 部分文本（子串）在全等口径下零匹配，且扫描完整。
            var partial = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest(null, null, "wait-exact", null, null, null));
            Assert.True(partial.ScanComplete, partial.Reason);
            Assert.Equal(0, partial.MatchCount);
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task 密码输入的Text返回原值(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            await FindNodeAsync(instance, "password");

            var sample = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest("password", null, null, null, null, AgentWaitProperties.Text));

            Assert.Equal(1, sample.MatchCount);
            Assert.Equal(AgentWaitSampleStates.Read, sample.ValueState);
            Assert.Equal("secret-value", sample.Value?.GetString());
        }
        finally { Kill(app); }
    }

    [Theory]
    [InlineData("wpf")]
    [InlineData("avalonia")]
    public async Task 超预算文本回TooLong且不回传截断值(string framework)
    {
        using var app = Launch(ExeOf(framework));
        try
        {
            var instance = await WaitInstanceAsync(app.Id);
            var nameBox = await FindNodeAsync(instance, "nameBox");
            await InputAsync(instance, nameBox.Id, new string('a', AgentWaitProperties.MaxTextChars + 1), commit: false);

            var sample = await WaitSampleAsync(instance,
                new AgentWaitSampleRequest("nameBox", null, null, null, null, AgentWaitProperties.Text));

            Assert.Equal(1, sample.MatchCount);
            Assert.Equal(AgentWaitSampleStates.TooLong, sample.ValueState);
            Assert.Null(sample.Value);
        }
        finally { Kill(app); }
    }

    // ===== 帮助方法 =====

    private static string ExeOf(string framework) => framework == "wpf"
        ? RuntimeAgentTests.WpfSampleExe
        : RuntimeAgentTests.AvaloniaSampleExe;

    private static Process Launch(string exe)
    {
        Assert.True(File.Exists(exe), $"{Path.GetFileName(exe)} 不存在，请先运行 generate-testdata.ps1。");
        var process = Process.Start(new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static void Kill(Process process)
    {
        if (process.HasExited) return;
        process.Kill(entireProcessTree: true);
        Assert.True(process.WaitForExit(5000), "测试目标进程未在 5 秒内退出。");
    }

    private static async Task<AgentInstance> WaitInstanceAsync(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var instance = AgentClient.Discover().FirstOrDefault(i => i.Pid == pid);
                if (instance is not null) return instance;
            }
            catch (Exception) { }
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"pid={pid} 在 60s 内未暴露运行时 Agent 发现文件。");
        throw new InvalidOperationException();
    }

    private static async Task<AgentFindResult> FindAsync(AgentInstance instance, string automationId)
    {
        var request = new AgentFindRequest(
            Title: null, Text: null, Type: null, AutomationId: automationId,
            Limit: 500, Depth: 0, ScopeNodeId: null, Tree: AgentTreeKind.Visual, AllRoots: false);
        return await AgentClient.InvokeAsync<AgentFindResult>(
            instance, AgentProtocol.MethodFind, request, 10, TestContext.Current.CancellationToken);
    }

    private static async Task<AgentNode> FindNodeAsync(AgentInstance instance, string automationId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        AgentFindResult? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await FindAsync(instance, automationId);
            var node = last.Nodes.FirstOrDefault(n =>
                string.Equals(n.AutomationId, automationId, StringComparison.OrdinalIgnoreCase));
            if (node is not null) return node;
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"未找到 AutoId={automationId}。最近 total={last?.Total}。");
        throw new InvalidOperationException();
    }

    private static Task<AgentWaitSampleResult> WaitSampleAsync(AgentInstance instance, AgentWaitSampleRequest request)
        => AgentClient.InvokeAsync<AgentWaitSampleResult>(
            instance, AgentProtocol.MethodWaitSample, request, 10, TestContext.Current.CancellationToken);

    private static Task<AgentInputResult> InputAsync(AgentInstance instance, int nodeId, string value, bool commit)
        => AgentClient.InvokeAsync<AgentInputResult>(
            instance, AgentProtocol.MethodInput, new AgentInputRequest(nodeId, value, commit), 10,
            TestContext.Current.CancellationToken);
}
