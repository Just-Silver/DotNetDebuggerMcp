using System.Collections.Concurrent;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 官方 SDK 的原生合同：以独立进程合同宿主（Fixtures/SdkContractHost）真实经 stdio 验证
/// 必填/可选（含「必填但可空」）、原生类型、数组/复杂对象、显式 null、结构化输出
/// schema/structuredContent、IsError 业务错误边界，以及取消令牌传播。
/// 产品工具按自身契约演进，本组用例只锁定 SDK 能力；2025 initialize 与 2026 server/discover 两条握手都要覆到。
/// </summary>
public sealed class SdkContractTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);

    private const string InitializeProtocol = "2025-11-25";
    private const string DiscoverProtocol = "2026-07-28";

    /// <summary>必填集合 = 无默认值参数；「必填但可空」与「可选」互不替代。</summary>
    private static readonly string[] RequiredParameters =
        ["count", "flag", "ratio", "label", "tags", "payload", "requiredNote"];

    [Fact]
    public async Task 原生类型与必填可选_schema完整()
    {
        await using var client = await ConnectAsync();
        var tool = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken))
            .Single(t => t.Name == "contract_echo");
        var schema = tool.ProtocolTool.InputSchema;

        var properties = schema.GetProperty("properties");
        var required = schema.GetProperty("required").EnumerateArray()
            .Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            RequiredParameters.OrderBy(x => x, StringComparer.Ordinal),
            required.OrderBy(x => x, StringComparer.Ordinal));
        Assert.DoesNotContain("note", required);
        Assert.DoesNotContain("optionalCount", required);

        // 原生类型映射由 SDK 生成，不做自定义转换。
        AssertTypes(properties.GetProperty("count"), "integer");
        AssertTypes(properties.GetProperty("flag"), "boolean");
        AssertTypes(properties.GetProperty("ratio"), "number");
        AssertTypes(properties.GetProperty("label"), "string");

        var tags = properties.GetProperty("tags");
        AssertTypes(tags, "array");
        AssertTypes(tags.GetProperty("items"), "string");

        // 复杂对象：可能是内联 object，也可能经 $ref 指向 $defs。
        var payload = Resolve(schema, properties.GetProperty("payload"));
        AssertTypes(payload, "object");
        var payloadProperties = payload.GetProperty("properties");
        AssertTypes(payloadProperties.GetProperty("name"), "string");
        AssertTypes(payloadProperties.GetProperty("count"), "integer");

        // 必填与可空相互独立：requiredNote 在 required 里，同时 type 允许 null。
        AssertTypes(properties.GetProperty("requiredNote"), "string", "null");
        AssertTypes(properties.GetProperty("note"), "string", "null");
        AssertTypes(properties.GetProperty("optionalCount"), "integer", "null");

        // 结构化输出 schema 覆盖全部返回字段；可空字段同样声明为 required（2.4.1 的 null 序列化契约）。
        var output = tool.ProtocolTool.OutputSchema;
        Assert.NotNull(output);
        AssertTypes(output!.Value, "object");
        var outputRequired = output.Value.GetProperty("required").EnumerateArray()
            .Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("requiredNote", outputRequired);
        Assert.Contains("note", outputRequired);
        AssertTypes(output.Value.GetProperty("properties").GetProperty("requiredNote"), "string", "null");
        AssertTypes(output.Value.GetProperty("properties").GetProperty("note"), "string", "null");
    }

    [Fact]
    public async Task 显式null是合法值_结构化输出按schema写出()
    {
        await using var client = await ConnectAsync();
        var arguments = EchoArguments(requiredNote: null, note: null);
        arguments["sequence"] = 4294967297L;
        arguments["amount"] = 1234.125m;
        arguments["mode"] = "Exact";
        arguments["label"] = "  hello  ";
        var result = await client.CallToolAsync(
            "contract_echo", arguments, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEqual(true, result.IsError);
        var structured = result.StructuredContent;
        Assert.NotNull(structured);

        var body = structured!.Value;
        Assert.Equal(3, body.GetProperty("count").GetInt32());
        Assert.True(body.GetProperty("flag").GetBoolean());
        Assert.Equal(1.5, body.GetProperty("ratio").GetDouble());
        Assert.Equal("  hello  ", body.GetProperty("label").GetString());
        Assert.Equal(4294967297L, body.GetProperty("sequence").GetInt64());
        Assert.Equal(1234.125m, body.GetProperty("amount").GetDecimal());
        Assert.Equal("Exact", body.GetProperty("mode").GetString());
        Assert.Equal(new[] { "a", "b" }, body.GetProperty("tags").EnumerateArray().Select(x => x.GetString()).ToArray());

        var payload = body.GetProperty("payload");
        Assert.Equal("p", payload.GetProperty("name").GetString());
        Assert.Equal(2, payload.GetProperty("count").GetInt32());

        // 2.4.1：schema 标记 required 的可空字段显式写 null，而不是省略（否则客户端按 schema 校验会拒绝）。
        Assert.Contains("requiredNote", body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("requiredNote").ValueKind);
        Assert.Contains("note", body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("optionalCount").ValueKind);
    }

    [Fact]
    public async Task 必填但可空_缺失不得被当作null放行()
    {
        await using var client = await ConnectAsync();

        var arguments = EchoArguments(requiredNote: "placeholder", note: null);
        arguments.Remove("requiredNote");

        // 2.4.1 原生行为：缺参在参数绑定阶段失败，以 IsError=true 的工具结果返回（不是静默按 null 绑定成功）。
        // 显式 null 的合法路径由「显式null是合法值」单独覆盖——二者必须可区分。
        var missing = await client.CallToolAsync(
            "contract_echo", arguments, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(missing.IsError);
        var text = string.Join("\n", missing.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.Contains("error", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task 业务错误_以IsError表达且仍是工具结果()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync(
            "contract_fail",
            new Dictionary<string, object?> { ["message"] = "boom" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.Contains("boom", text);
    }

    [Fact]
    public async Task 取消令牌_客户端取消后工具观察到取消()
    {
        var stderr = new ConcurrentQueue<string>();
        await using var client = await ConnectAsync(onStderr: stderr.Enqueue);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CallToolAsync(
            "contract_cancel",
            new Dictionary<string, object?>(),
            cancellationToken: cancellation.Token).AsTask());

        // 取消通知必须到达工具并触发 CancellationToken；合同工具以 stderr 标记实际观察到取消。
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!Observed(stderr) && DateTime.UtcNow < deadline)
            await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.True(Observed(stderr), "合同工具未观察到取消：\n" + string.Join("\n", stderr));

        static bool Observed(ConcurrentQueue<string> lines)
            => lines.Any(line => line.Contains("contract_cancel:observed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(InitializeProtocol)]
    [InlineData(null)] // null = 首选 2026-07-28，经 server/discover 协商
    public async Task 两条协议握手_schema与结果合同一致(string? protocolVersion)
    {
        await using var client = await ConnectAsync(protocolVersion);
        Assert.Equal(protocolVersion ?? DiscoverProtocol, client.NegotiatedProtocolVersion);

        var tool = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken))
            .Single(t => t.Name == "contract_echo");
        var properties = tool.ProtocolTool.InputSchema.GetProperty("properties");
        var required = tool.ProtocolTool.InputSchema.GetProperty("required").EnumerateArray()
            .Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("requiredNote", required);
        AssertTypes(properties.GetProperty("requiredNote"), "string", "null");

        var result = await client.CallToolAsync(
            "contract_echo",
            EchoArguments(requiredNote: null, note: null),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(true, result.IsError);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent!.Value.GetProperty("requiredNote").ValueKind);

        var failure = await client.CallToolAsync(
            "contract_fail",
            new Dictionary<string, object?> { ["message"] = "boom" },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(failure.IsError);
    }

    private static Dictionary<string, object?> EchoArguments(string? requiredNote, string? note) => new()
    {
        ["count"] = 3,
        ["flag"] = true,
        ["ratio"] = 1.5,
        ["label"] = "hello",
        ["tags"] = new[] { "a", "b" },
        ["payload"] = new Dictionary<string, object?> { ["name"] = "p", ["count"] = 2 },
        ["requiredNote"] = requiredNote,
        ["note"] = note,
        ["optionalCount"] = null,
    };

    private static async Task<McpClient> ConnectAsync(string? protocolVersion = InitializeProtocol, Action<string>? onStderr = null)
    {
        var transport = new StdioClientTransport(new()
        {
            Name = "DotNetDebuggerMcp SDK 合同测试",
            Command = "dotnet",
            Arguments = [StdioTestHost.ContractHostDll()],
            StandardErrorLines = onStderr,
        });
        // 旧版协议走 initialize 握手，新版协议（null）走 server/discover；两条路径都要验证。
        return await McpClient.CreateAsync(
                transport,
                new McpClientOptions { ProtocolVersion = protocolVersion })
            .WaitAsync(StartupTimeout, TestContext.Current.CancellationToken);
    }

    /// <summary>JSON Schema 允许 type 为字符串或字符串数组；比较时按集合语义（顺序无关）。</summary>
    private static void AssertTypes(JsonElement schema, params string[] expected)
    {
        Assert.True(schema.TryGetProperty("type", out var type), $"schema 缺少 type：{schema}");
        var actual = type.ValueKind == JsonValueKind.String
            ? [type.GetString()!]
            : type.EnumerateArray().Select(x => x.GetString()!).ToArray();

        Assert.Equal(
            expected.OrderBy(x => x, StringComparer.Ordinal),
            actual.OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>解析根 schema 内的本地 $ref（如 #/$defs/ContractPayload）。</summary>
    private static JsonElement Resolve(JsonElement root, JsonElement schema)
    {
        if (!schema.TryGetProperty("$ref", out var reference)) return schema;
        var pointer = reference.GetString()!;
        Assert.StartsWith("#/$defs/", pointer);
        return root.GetProperty("$defs").GetProperty(pointer["#/$defs/".Length..]);
    }
}
