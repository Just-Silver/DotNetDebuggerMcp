using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 工具面契约来自**真实独立进程**的 <c>tools/list</c>（不是反射快照）：工具名、参数名与 schema 形态是
/// agent 的外部契约，注册遗漏/改名/描述缺失必须在这里被拦住。旧实现按反射扫描程序集，无法发现
/// 「工具类型被过滤/注册失败」这类真实回归。
/// </summary>
public sealed class ToolSurfaceContractTests
{
    private static readonly TimeSpan ServerStartupTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task 最新协议修订_经server_discover协商()
    {
        // SDK 2.4.1 起默认协商 2026-07-28（server/discover）；旧 SDK 只能 initialize 到 2025-11-25。
        await using var client = await ConnectAsync();
        Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);
    }

    [Fact]
    public async Task 全部工具类型_都在真实tools_list内()
    {
        // 所有 [McpServerToolType] 类型都必须经 SDK 原生注册出现在 tools/list；
        // 旧实现按能力族过滤时，未启用族会整体消失（本断言在裁剪存在时失败）。
        await using var client = await ConnectAsync();
        var listed = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken))
            .Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        var expected = ExpectedToolNames();
        Assert.NotEmpty(expected);
        var missing = expected.Where(name => !listed.Contains(name)).ToList();
        var unexpected = listed.Where(name => !expected.Contains(name)).ToList();

        Assert.True(missing.Count == 0, "以下工具未出现在真实 tools/list：\n" + string.Join("\n", missing));
        Assert.True(unexpected.Count == 0, "以下工具已注册但源码没有对应的 [McpServerTool]：\n" + string.Join("\n", unexpected));
    }

    [Fact]
    public async Task 每个工具_都有描述且入参schema是对象()
    {
        await using var client = await ConnectAsync();
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var offenders = new List<string>();
        foreach (var tool in tools)
        {
            if (string.IsNullOrWhiteSpace(tool.Description))
                offenders.Add($"{tool.Name}: 缺少描述（agent 无法判断何时使用）");

            var schema = tool.ProtocolTool.InputSchema;
            if (schema.ValueKind != JsonValueKind.Object
                || !schema.TryGetProperty("type", out var type)
                || type.GetString() != "object")
            {
                offenders.Add($"{tool.Name}: inputSchema 顶层不是 object");
                continue;
            }

            if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            {
                offenders.Add($"{tool.Name}: inputSchema 缺少 properties");
                continue;
            }

            foreach (var parameter in properties.EnumerateObject())
                if (!parameter.Value.TryGetProperty("description", out var description)
                    || string.IsNullOrWhiteSpace(description.GetString()))
                    offenders.Add($"{tool.Name}: {parameter.Name} 缺少参数说明");

            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
                && properties.ValueKind == JsonValueKind.Object)
            {
                foreach (var requiredName in required.EnumerateArray().Select(x => x.GetString()))
                {
                    if (requiredName is not null && !properties.TryGetProperty(requiredName, out _))
                        offenders.Add($"{tool.Name}: required 里的 {requiredName} 不在 properties 中");
                }
            }
        }

        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    [Fact]
    public async Task 工具面快照未被未审核地改动()
    {
        await using var client = await ConnectAsync();
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var actual = Snapshot(tools);

        var snapshotPath = Path.Combine(
            TestDataPaths.RepositoryRoot, "tests", "DotNetDebuggerMcp.Tests", "Snapshots", "tool-surface.txt");

        var updateRequested = Environment.GetEnvironmentVariable("UPDATE_TOOL_SURFACE_SNAPSHOT") == "1";
        if (updateRequested || !File.Exists(snapshotPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
            await File.WriteAllTextAsync(snapshotPath, actual, TestContext.Current.CancellationToken);
            if (!updateRequested)
                Assert.Fail($"工具面快照基线已生成：{snapshotPath}——请复核内容后重新运行。");
            return;
        }

        var expected = await File.ReadAllTextAsync(snapshotPath, TestContext.Current.CancellationToken);
        Assert.Equal(expected.ReplaceLineEndings("\n"), actual);
    }

    /// <summary>保留调用方可见的说明、参数类型、必填性、默认值与结构化返回约定。</summary>
    private static string Snapshot(IEnumerable<McpClientTool> tools)
        => JsonSerializer.Serialize(tools.OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new { t.Name, t.Description, t.ProtocolTool.InputSchema, t.ProtocolTool.OutputSchema }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                NewLine = "\n",
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }) + "\n";

    /// <summary>按 SDK 规则（方法名去 Async + SnakeCaseLower，或显式 Name）计算源码侧应出现的工具名。</summary>
    private static HashSet<string> ExpectedToolNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in typeof(DotNetDebuggerMcpCmd).Assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            foreach (var method in type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            {
                var attribute = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attribute is null) continue;

                var name = attribute.Name ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(
                    method.Name.EndsWith("Async", StringComparison.Ordinal) && method.Name.Length > "Async".Length
                        ? method.Name[..^"Async".Length]
                        : method.Name);
                names.Add(name);
            }
        }
        return names;
    }

    private static async Task<McpClient> ConnectAsync()
    {
        var (command, arguments) = StdioTestHost.ServerHost();
        var transport = new StdioClientTransport(new()
        {
            Name = "DotNetDebuggerMcp 工具面契约测试",
            Command = command,
            Arguments = [.. arguments],
        });
        return await McpClient.CreateAsync(transport).WaitAsync(
            ServerStartupTimeout, TestContext.Current.CancellationToken);
    }
}

/// <summary>
/// 程序集内工具方法的反射视图：仅供仍按「方法源码」断言的既有测试使用；
/// 工具面的权威契约以 <see cref="ToolSurfaceContractTests"/> 的真实 <c>tools/list</c> 为准。
/// </summary>
internal static class ToolSurface
{
    internal sealed record Param(string Name, bool HasDefault);

    internal sealed record Tool(string Name, IReadOnlyList<Param> Parameters);

    internal static IReadOnlyList<Tool> Tools()
    {
        var tools = new List<Tool>();
        foreach (var type in typeof(DotNetDebuggerMcpCmd).Assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                var toolAttribute = method.GetCustomAttribute<McpServerToolAttribute>();
                if (toolAttribute is null) continue;

                var name = toolAttribute.Name ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(method.Name);
                var parameters = method.GetParameters()
                    .Where(p => p.ParameterType != typeof(CancellationToken))
                    .Select(p => new Param(p.Name!, p.HasDefaultValue))
                    .ToList();
                tools.Add(new Tool(name, parameters));
            }
        }
        return tools.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }
}
