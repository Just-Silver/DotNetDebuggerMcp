using System.Buffers;
using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Tools.Debugger;

public static partial class UiTools
{
    private const string VisualNodeDescription = "ui_find 返回的完整 node（instanceId:nodeId，必填）。";
    private const string VisualTimeoutDescription = "单次调用超时秒数，默认 5，范围 1-300。";

    /// <summary>读取指定节点的现有布局。</summary>
    [McpServerTool(ReadOnly = true, OpenWorld = false)]
    [Description("读取当前 WPF/Avalonia 控件布局。尺寸、布局槽、父级 Grid 和约束按实际观测结果提供，缺省字段表示不可观察或不适用。坐标单位 DIP，布局槽以父级为基准。不强制布局。使用 ui_find 返回的 node。")]
    public static Task<string> UiLayout(
        [Description(VisualNodeDescription)] string node = "",
        [Description(VisualTimeoutDescription)] int timeoutSeconds = 5,
        CancellationToken cancellationToken = default)
        => ReadVisualDiagnosticAsync("ui_layout", AgentProtocol.MethodVisualLayout, node, timeoutSeconds,
            id => new AgentVisualLayoutRequest(id), cancellationToken);

    /// <summary>读取单个框架属性的当前来源证据。</summary>
    [McpServerTool(ReadOnly = true, OpenWorld = false)]
    [Description("读取 WPF 依赖属性或 Avalonia StyledProperty 的来源、优先级及可安全读取的有效值。缺省优先级表示未知，Default 表示观测到框架默认值。不会执行应用 Getter 或主动求值资源。绑定源另用 ui_binding_inspect 查看。")]
    public static Task<string> UiPropertySource(
        [Description(VisualNodeDescription)] string node = "",
        [Description("单个框架属性名（必填，最长 256 字符）。")] string property = "",
        [Description(VisualTimeoutDescription)] int timeoutSeconds = 5,
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_property_source";
        var name = (property ?? "").Trim();
        if (name.Length is 0 or > AgentProtocol.MaxDiagnosticPropertyChars)
            return Task.FromResult(Fail(tool, "", "请提供最长 256 字符的框架属性名。"));
        return ReadVisualDiagnosticAsync(tool, AgentProtocol.MethodVisualProperty, node, timeoutSeconds,
            id => new AgentVisualPropertyRequest(id, name), cancellationToken);
    }

    /// <summary>读取节点的样式、模板或主题证据。</summary>
    [McpServerTool(ReadOnly = true, OpenWorld = false)]
    [Description("读取 WPF/Avalonia 控件的样式声明、当前模板与已生成节点，或实际可观测的主题状态。样式和模板用 scan.isComplete 及 scan.gaps 说明扫描缺口。不会应用模板或切换主题。")]
    public static Task<string> UiAppearance(
        [Description(VisualNodeDescription)] string node = "",
        [Description("查询领域（必填）：style、template 或 theme。")] string kind = "",
        [Description("可选精确筛选（最长 256 字符）：style 按 Setter 属性名；Avalonia template 按已生成节点名称。")]
        string filter = "",
        [Description(VisualTimeoutDescription)] int timeoutSeconds = 5,
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_appearance";
        var domain = (kind ?? "").Trim().ToLowerInvariant() switch
        {
            "style" => AgentAppearanceKind.Style,
            "template" => AgentAppearanceKind.Template,
            "theme" => AgentAppearanceKind.Theme,
            _ => AgentAppearanceKind.Unknown,
        };
        if (domain is AgentAppearanceKind.Unknown)
            return Task.FromResult(Fail(tool, "", "kind 必须为 style、template 或 theme。"));
        if (filter?.Length > AgentProtocol.MaxDiagnosticPropertyChars
            || domain is AgentAppearanceKind.Theme && !string.IsNullOrEmpty(filter))
            return Task.FromResult(Fail(tool, "", "filter 只用于 style 或 template，最长 256 字符。"));
        return ReadVisualDiagnosticAsync(tool, AgentProtocol.MethodVisualAppearance, node, timeoutSeconds,
            id => new AgentVisualAppearanceRequest(id, domain, string.IsNullOrEmpty(filter) ? null : filter), cancellationToken);
    }

    /// <summary>查询目标上下文中指定 Key 的资源声明。</summary>
    [McpServerTool(ReadOnly = true, OpenWorld = false)]
    [Description("被动查找 WPF/Avalonia 目标上下文中一个字符串资源 Key 的声明。用 scan.isComplete 和 scan.gaps 区分完整无匹配和部分扫描。只报告声明作用域与字典关系，未求值或定位胜出项。Key 不回显。")]
    public static Task<string> UiResourceDeclarations(
        [Description(VisualNodeDescription)] string node = "",
        [Description("资源字典中的精确字符串 Key（必填，区分大小写，最长 256 字符）。")] string key = "",
        [Description(VisualTimeoutDescription)] int timeoutSeconds = 5,
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_resource_declarations";
        if (key is not { Length: > 0 and <= AgentProtocol.MaxDiagnosticPropertyChars })
            return Task.FromResult(Fail(tool, "", "请提供最长 256 字符的字符串资源 Key。"));
        return ReadVisualDiagnosticAsync(tool, AgentProtocol.MethodVisualResource, node, timeoutSeconds,
            id => new AgentVisualResourceRequest(id, key), cancellationToken);
    }

    private static async Task<string> ReadVisualDiagnosticAsync<TRequest>(string tool, string method,
        string node, int timeoutSeconds, Func<int, TRequest> request, CancellationToken cancellationToken)
    {
        if (timeoutSeconds is < 1 or > 300)
            return Fail(tool, "", "timeoutSeconds 必须为 1 到 300 秒。");
        if (!TryParsePointReference(node, "", out var instanceId, out var nodeId, out var error))
            return Fail(tool, "", error);
        var reference = FormatNodeReference(instanceId, nodeId);
        var args = $"node={reference} timeout={timeoutSeconds}";
        if (!TryResolveAgent(tool, args, "", instanceId, cancellationToken, out var agent, out var failure))
            return failure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(method, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 未启用此 UI 深度诊断能力。", AgentOutcome.Unsupported);
        try
        {
            var result = await AgentUi.InvokeAsync<JsonElement>(agent, method, request(nodeId)!, timeoutSeconds, cancellationToken);
            var json = FormatVisualSnapshot(result);
            var summary = Done(tool, args, $"节点: {reference}\n结果: Completed", "实时 UI 诊断读取完成");
            return $"{summary}\n{json}";
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"UI 深度诊断读取失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    private static string FormatVisualSnapshot(JsonElement result)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) });
        var property = result.TryGetProperty("property", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString() : null;
        WriteVisualValue(writer, result, property);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteVisualValue(Utf8JsonWriter writer, JsonElement value, string? label)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString();
                writer.WriteStringValue(text);
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteVisualValue(writer, item, label);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var member in value.EnumerateObject())
                {
                    writer.WritePropertyName(member.Name);
                    WriteVisualValue(writer, member.Value,
                        member.Name is "effective" or "value" && label is not null ? label : member.Name);
                }
                writer.WriteEndObject();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
