namespace DotNetDebuggerMcp.Client;

internal static class VisualDiagnosticCases
{
    internal static IReadOnlyList<ToolCallCase> RejectedRequests() =>
    [
        new("ui_layout", "拒绝未绑定到实例的节点", new Dictionary<string, object?> { ["node"] = "1" },
            "结果: Rejected", ExpectSuccess: false),
        new("ui_property_source", "拒绝缺少属性名", new Dictionary<string, object?>(),
            "框架属性名", ExpectSuccess: false),
        new("ui_appearance", "拒绝未知外观领域", new Dictionary<string, object?> { ["kind"] = "layout" },
            "kind 必须为 style、template 或 theme", ExpectSuccess: false),
        new("ui_resource_declarations", "拒绝缺少资源 Key", new Dictionary<string, object?>(),
            "字符串资源 Key", ExpectSuccess: false),
    ];
}
