using System.ComponentModel;
using System.Globalization;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Tools.Debugger;

public static partial class UiTools
{
    /// <summary>查询目标当前视觉根中的框架命中结果，不派发输入。</summary>
    [McpServerTool]
    [Description("以 ui_find 返回的 node 为局部坐标锚点，查询 WPF/Avalonia 当前框架命中的元素及所属根。只读：不派发事件，不改变设备、捕获、焦点或前台。点位可能命中同一根中遮盖锚点的元素。")]
    public static async Task<string> UiHitTest(
        [Description("ui_find 返回的 node=<instanceId>:<nodeId>（必填；默认空）。不能用 PID、快照 index 或上次实例的引用替换。")]
        string node = "",
        [Description("锚点局部 X 坐标（默认 0）；单位由 space 指定，必须为有限数。")]
        double x = 0,
        [Description("锚点局部 Y 坐标（默认 0）；单位由 space 指定，必须为有限数。")]
        double y = 0,
        [Description("dip（默认）：锚点局部设备无关坐标；pixels：锚点原生元素图的局部设备像素。非 1 倍图先除额外缩放；不是桌面坐标。")]
        string space = "dip",
        [Description("单次调用超时秒数，默认 5，范围 1-300。")]
        int timeoutSeconds = 5,
        [Description("可选（默认空）；若提供，必须是与 node 前缀一致的完整 InstanceId，不能传 PID。")]
        string instance = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_hit_test";
        if (!TryParsePointReference(node, instance, out var instanceId, out var nodeId, out var error))
            return Fail(tool, "", error);
        var args = $"node={FormatNodeReference(instanceId, nodeId)}";
        if (!TryNormalizePoint(x, y, space, out var coordinates, out error)) return Fail(tool, args, error);
        if (!TryResolveAgent(tool, args, "", instanceId, cancellationToken, out var agent, out var failure))
            return failure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodHitTest, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持框架坐标命中测试。", AgentOutcome.Unsupported);

        try
        {
            var result = await AgentUi.InvokeAsync<AgentHitTestResult>(agent, AgentProtocol.MethodHitTest,
                new AgentHitTestRequest(nodeId, x, y, coordinates), timeoutSeconds, cancellationToken);
            return Done(tool, args, FormatHitTest(instanceId, result));
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"命中测试失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    private static string FormatHitTest(string instanceId, AgentHitTestResult result)
    {
        var root = FormatNodeReference(instanceId, result.RootNodeId);
        var point = FormattableString.Invariant($"({result.RootX:0.###},{result.RootY:0.###})");
        var hit = result.HitNodeId is { } id
            ? $"命中: {result.HitType} Name={result.HitName} "
                + $"AutoId={result.HitAutomationId} node={FormatNodeReference(instanceId, id)}"
            : "命中: 无";
        return $"机制: 框架原生 HitTest（只读，未派发事件）\n根: {root} 根坐标DIP: {point}\n{hit}\n结果: Completed";
    }

    /// <summary>Avalonia 直接向实际命中的控件派发单个滚轮路由事件。</summary>
    [McpServerTool]
    [Description("Avalonia 单次滚轮路由事件。先用 ui_hit_test 取命中节点，再将它作为 expectedHit。Agent 在同一次 UI 操作内复核实时命中，相同才派发 PointerWheelChanged，并返回实际节点。应用处理器可能有副作用。用 ui_get/ui_wait 核验滚动或其他业务效果；OutcomeUnknown 先查状态。")]
    public static async Task<string> UiWheelEvent(
        [Description("ui_find 返回的 node=<instanceId>:<nodeId>（必填；默认空）。")]
        string node = "",
        [Description("锚点局部 X 坐标（默认 0）；单位由 space 指定。")]
        double x = 0,
        [Description("锚点局部 Y 坐标（默认 0）；单位由 space 指定。")]
        double y = 0,
        [Description("原生滚轮事件的水平 Delta（默认 0；范围 -100 到 100）。")]
        double deltaX = 0,
        [Description("原生滚轮事件的垂直 Delta（默认 0；负值通常为向下滚，正值通常为向上；范围 -100 到 100）。至少一个方向须非零。")]
        double deltaY = 0,
        [Description("dip（默认）：锚点局部 DIP；pixels：锚点 1 倍原生元素图片的局部像素；不是桌面坐标。")]
        string space = "dip",
        [Description("单次调用超时秒数，默认 5，范围 1-300。")]
        int timeoutSeconds = 5,
        [Description("可选（默认空）；若提供，必须是与 node 前缀一致的完整 InstanceId，不能传 PID。")]
        string instance = "",
        [Description("ui_hit_test 返回的实际命中 node（必填；默认空），必须与坐标锚点属于同一 Agent 实例。")]
        string expectedHit = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_wheel_event";
        if (!TryParsePointReference(node, instance, out var instanceId, out var nodeId, out var error))
            return Fail(tool, "", error);
        var args = $"node={FormatNodeReference(instanceId, nodeId)}";
        if (!TryNormalizePoint(x, y, space, out var coordinates, out error)) return Fail(tool, args, error);
        if (!AgentWheelEventRequest.IsValidDelta(deltaX, deltaY))
            return Fail(tool, args, "deltaX/deltaY 必须为 [-100,100] 内的有限数，且不能同时为零。");
        if (!TryResolveAgent(tool, args, "", instanceId, cancellationToken, out var agent, out var failure))
            return failure;
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail(tool, args, paused, AgentOutcome.NotExecuted);
        if (!agent.Capabilities.Contains(AgentProtocol.MethodWheelEvent, StringComparer.Ordinal))
            return Fail(tool, args, "当前 Agent 不支持坐标滚轮路由事件；不会替换为语义滚动。", AgentOutcome.Unsupported);
        if (!TryParsePointReference(expectedHit, instanceId, out _, out var expectedId, out error))
            return Fail(tool, args, $"expectedHit：{error}");

        args += $" expectedHit={FormatNodeReference(instanceId, expectedId)}";

        try
        {
            var request = new AgentWheelEventRequest(new AgentHitTestRequest(nodeId, x, y, coordinates), expectedId, deltaX, deltaY);
            var result = await AgentUi.InvokeAsync<AgentWheelEventResult>(agent, AgentProtocol.MethodWheelEvent, request, timeoutSeconds, cancellationToken);
            var hit = result.HitNodeId is { } actualId ? FormatNodeReference(instanceId, actualId) : "（无）";
            var evidence = $"实际命中: {hit}\n根: {FormatNodeReference(instanceId, result.RootNodeId)}";
            if (result.Outcome == AgentOutcome.Dispatched)
                return Done(tool, args, $"机制: Avalonia PointerWheelChanged 路由事件\n{evidence}\n结果: Dispatched\n请另行核验业务效果。");
            var reason = result.HitNodeId is null ? "该点没有命中可交互元素" : "实际命中与 expectedHit 不符";
            return Fail(tool, args, $"{reason}，未派发。\n{evidence}", result.Outcome);
        }
        catch (OperationCanceledException) { return Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent(tool, args, ex); }
        catch (Exception ex) { return Fail(tool, args, $"滚轮事件请求失败：{ex.GetType().Name}。", AgentOutcome.Failed); }
    }

    private static string FormatNodeReference(string instanceId, int id)
        => string.Create(CultureInfo.InvariantCulture, $"{instanceId}:{id}");

    private static bool TryParsePointReference(string node, string instance, out string instanceId, out int id, out string error)
    {
        instanceId = "";
        id = 0;
        var reference = (node ?? "").AsSpan().Trim();
        var separator = reference.IndexOf(':');
        if (separator != 32 || !Guid.TryParseExact(reference[..separator], "N", out var parsed)
            || !int.TryParse(reference[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out id) || id <= 0)
        {
            error = "node 必须是 ui_find 返回的完整引用（instanceId:nodeId）。";
            return false;
        }

        instanceId = parsed.ToString("N");
        if (!string.IsNullOrWhiteSpace(instance) && !string.Equals(instance.Trim(), instanceId, StringComparison.OrdinalIgnoreCase))
        {
            error = "node 所属实例与 instance 不一致，未发送请求。";
            return false;
        }
        error = "";
        return true;
    }

    private static bool TryNormalizePoint(double x, double y, string space, out string coordinates, out string error)
    {
        coordinates = (space ?? "").Trim().ToLowerInvariant();
        error = !double.IsFinite(x) || !double.IsFinite(y) ? "x/y 必须为有限数。"
            : coordinates is not ("dip" or "pixels") ? "space 只支持 dip 或 pixels。" : "";
        return error.Length == 0;
    }
}
