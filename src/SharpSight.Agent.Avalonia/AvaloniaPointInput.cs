using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

public sealed partial class AvaloniaAgentTarget
{
    /// <summary>
    /// 在锚点所属 TopLevel 上做只读框架输入命中。锚点只提供坐标系，不强制命中自身；
    /// 结果取 <see cref="InputExtensions.InputHitTest(IInputElement, Point, bool)"/> 的真实视觉源，
    /// 不派发事件、不改焦点、不建立输入设备。
    /// </summary>
    public AgentHitTestResult HitTest(AgentHitTestRequest request)
    {
        var (root, point, hit) = ResolvePoint(request);
        var hitVisual = hit as Visual;

        return new AgentHitTestResult(
            RootNodeId: _registry.IdOf(root),
            RootX: point.X,
            RootY: point.Y,
            HitNodeId: hit is null ? null : _registry.IdOf(hit),
            HitType: hit is null ? null : hitVisual is null ? hit.GetType().Name : UiaTypeName(hitVisual),
            HitName: hitVisual is null ? null : NameOf(hitVisual as StyledElement),
            HitAutomationId: hitVisual is null ? null : AutomationIdOf(hitVisual as StyledElement));
    }

    /// <summary>
    /// 把锚点局部坐标解析为 TopLevel 坐标并做一次只读输入命中。禁用元素挡在上层：返回的 Hit 为 null，
    /// 保留 Root/Point 供调用方使用，不提升到其它节点也不穿透下层。这里不做布局。
    /// </summary>
    private (TopLevel Root, Point Point, IInputElement? Hit) ResolvePoint(AgentHitTestRequest request)
    {
        var space = (request.Space ?? "").Trim().ToLowerInvariant();
        if (space is not ("dip" or "pixels"))
            throw new AgentOperationException(AgentOutcome.Rejected, "space 只支持 dip 或 pixels。");
        if (!double.IsFinite(request.X) || !double.IsFinite(request.Y))
            throw new AgentOperationException(AgentOutcome.Rejected, "x/y 必须为有限数。");

        var anchor = _registry.Get(request.NodeId);
        if (!Dispatcher.UIThread.CheckAccess())
            throw new AgentOperationException(AgentOutcome.Rejected, "命中测试只能在 UI 线程执行。");

        // Popup 内容有自己的 TopLevel（PopupRoot），不会落到同名主窗口。
        var root = TopLevel.GetTopLevel(anchor);
        if (root is null)
            throw new AgentOperationException(AgentOutcome.Unsupported,
                "锚点没有可用的 TopLevel（窗口可能已关闭、控件已移除或根不支持输入命中）。");
        if (!IsVisible(anchor))
            throw new AgentOperationException(AgentOutcome.Rejected, "锚点不可见（IsEffectivelyVisible=false）。");
        if (!IsEnabled(anchor))
            throw new AgentOperationException(AgentOutcome.Rejected, "锚点已禁用（IsEffectivelyEnabled=false），请改用启用状态的锚点。");
        if (!root.IsVisible)
            throw new AgentOperationException(AgentOutcome.Rejected, "锚点所属 TopLevel 不可见或已关闭，无法命中。");

        var local = ToLocalDip(root, space, request.X, request.Y);
        var rootPoint = anchor.TranslatePoint(local, root)
            ?? throw new AgentOperationException(AgentOutcome.Rejected, "锚点与 TopLevel 不在同一视觉根中，无法换算坐标。");
        if (!double.IsFinite(rootPoint.X) || !double.IsFinite(rootPoint.Y))
            throw new AgentOperationException(AgentOutcome.Rejected, "坐标变换后不是有限数，无法命中。");

        // enabledElementsOnly=false 保留真实最上层视觉源；若该视觉本身禁用则返回无命中，
        // 不向上提升到其他节点，也不穿透到被它遮挡的下层控件。
        var hit = root.InputHitTest(rootPoint, enabledElementsOnly: false);
        if (hit is InputElement { IsEffectivelyEnabled: false }) hit = null;
        return (root, rootPoint, hit);
    }

    /// <summary>DIP 直接使用；pixels 按锚点自身截图缩放（RenderScaling）换算。</summary>
    private static Point ToLocalDip(TopLevel root, string space, double x, double y)
    {
        if (space == "dip") return new Point(x, y);

        var scaling = root.RenderScaling;
        if (!(scaling > 0) || !double.IsFinite(scaling))
            throw new AgentOperationException(AgentOutcome.Rejected, "TopLevel 渲染缩放无效，无法把像素坐标换算为 DIP。");
        return new Point(x / scaling, y / scaling);
    }
}
