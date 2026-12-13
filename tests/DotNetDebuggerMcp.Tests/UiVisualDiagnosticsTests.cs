using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

[Collection("UiTools")]
public sealed class UiVisualDiagnosticsTests
{
    [Fact]
    public async Task 真实Wpf布局使用当前节点并报告测量与排列()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = RuntimeAgentTests.WpfSampleExe;
        Assert.True(File.Exists(path), $"找不到当前生成的 WPF 夹具 {path}");
        var discovery = Path.Combine(Path.GetTempPath(), "phase03-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(path)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["SHARPSIGHT_AGENT_DIR"] = discovery;
        using var process = Process.Start(start)!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            AgentInstance? instance = null;
            for (var attempt = 0; attempt < 100 && instance is null && !process.HasExited; attempt++)
            {
                instance = AgentClient.Discover(discovery).SingleOrDefault(a => a.Pid == process.Id);
                if (instance is null) await Task.Delay(100, ct);
            }
            Assert.NotNull(instance);
            AgentNode? node = null;
            for (var attempt = 0; attempt < 50 && node is null; attempt++)
            {
                var find = await AgentClient.InvokeAsync<AgentFindResult>(instance, AgentProtocol.MethodFind,
                    new AgentFindRequest(null, null, null, "nameBox", 10, 0, null, AllRoots: true), 5, ct);
                node = find.Nodes.SingleOrDefault();
                if (node is null) await Task.Delay(100, ct);
            }
            Assert.NotNull(node);
            var data = await AgentClient.InvokeAsync<JsonElement>(instance, "visual-layout", new { nodeId = node.Id }, 5, ct);
            Assert.True(data.GetProperty("measureValid").GetBoolean());
            Assert.True(data.GetProperty("arrangeValid").GetBoolean());
            Assert.True(data.GetProperty("actualSize").GetProperty("width").GetDouble() > 0);
            Assert.True(data.GetProperty("parent").GetProperty("nodeId").GetInt32() > 0);

            var malformed = await Assert.ThrowsAsync<AgentCallException>(() =>
                AgentClient.InvokeAsync<JsonElement>(instance, "visual-layout", new { nodeId = "invalid" }, 5, ct));
            Assert.Equal(AgentOutcome.Rejected, malformed.Outcome);
            Assert.DoesNotContain("invalid", malformed.Message);

            var emptyRequest = await Assert.ThrowsAsync<AgentCallException>(() =>
                AgentClient.InvokeAsync<JsonElement>(instance, "visual-layout", null, 5, ct));
            Assert.Equal(AgentOutcome.Rejected, emptyRequest.Outcome);

            await VerifyStdioAsync(discovery, $"{instance.InstanceId}:{node.Id}", process.Id, ct);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            if (Directory.Exists(discovery)) Directory.Delete(discovery, recursive: true);
        }
    }

    private static async Task VerifyStdioAsync(string discovery, string node, int processId, CancellationToken ct)
    {
        var transport = new StdioClientTransport(new()
        {
            Name = "UI diagnostics stdio",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "DotNetDebuggerMcp.dll")],
            EnvironmentVariables = new Dictionary<string, string?> { ["SHARPSIGHT_AGENT_DIR"] = discovery },
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        var advertised = (await client.ListToolsAsync(cancellationToken: ct)).ToDictionary(tool => tool.Name);
        var queries = new (string Name, string? Argument, string? Value, string Expected)[]
        {
            ("ui_layout", null, null, "actualSize"),
            ("ui_property_source", "property", "Visibility", "priority"),
            ("ui_appearance", "kind", "theme", "theme"),
            ("ui_resource_declarations", "key", "fixture-missing-resource", "declarations"),
        };
        foreach (var (name, argument, value, expectedField) in queries)
        {
            Assert.True(advertised.TryGetValue(name, out var tool), $"工具目录缺少 {name}");
            Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint, $"{name} 缺少只读标注");
            Assert.Contains(name, client.ServerInstructions);
            var args = new Dictionary<string, object?> { ["node"] = node, ["timeoutSeconds"] = 5 };
            if (argument is not null) args.Add(argument, value);
            var result = await client.CallToolAsync(name, args, cancellationToken: ct);
            var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
            Assert.False(result.IsError == true, text);
            Assert.Contains("结果: Completed", text);
            using var json = JsonDocument.Parse(text[(text.IndexOf('{'))..]);
            Assert.True(json.RootElement.TryGetProperty(expectedField, out _), text);
            if (argument == "key") Assert.DoesNotContain(value!, text);
        }

        var foreign = await CallTextAsync(client, "ui_layout", new() { ["node"] = Guid.NewGuid().ToString("N") + ":1" }, ct);
        Assert.Contains("结果: NotExecuted", foreign);

        var attached = await CallTextAsync(client, "debug_attach", new() { ["processId"] = processId }, ct);
        Assert.Contains("已附加调试会话", attached);
        try
        {
            var paused = await CallTextAsync(client, "ui_layout", new() { ["node"] = node }, ct);
            Assert.Contains("已被 CLR 调试器暂停", paused);
            Assert.Contains("结果: NotExecuted", paused);
        }
        finally
        {
            await CallTextAsync(client, "debug_session", new() { ["action"] = "disconnect" }, ct);
        }
    }

    private static async Task<string> CallTextAsync(McpClient client, string name, Dictionary<string, object?> arguments,
        CancellationToken ct)
        => Assert.Single((await client.CallToolAsync(name, arguments, cancellationToken: ct)).Content.OfType<TextContentBlock>()).Text;
}
