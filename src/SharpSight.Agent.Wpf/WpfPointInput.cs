using System.Windows;
using System.Windows.Media;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

public sealed partial class WpfAgentTarget
{
    /// <summary>
    /// 在锚点所属视觉根上做只读框架输入命中。锚点只提供坐标系，不强制命中自身；
    /// 结果按 <see cref="UIElement.InputHitTest(Point)"/> 的真实语义返回（禁用处为框架的启用祖先，
    /// 不把禁用控件冒充为命中），不派发事件、不改焦点、不建立输入设备。
    /// </summary>
    public AgentHitTestResult HitTest(AgentHitTestRequest request)
    {
        var space = (request.Space ?? "").Trim().ToLowerInvariant();
        if (space is not ("dip" or "pixels"))
            throw new AgentOperationException(AgentOutcome.Rejected, "space 只支持 dip 或 pixels。");
        if (!double.IsFinite(request.X) || !double.IsFinite(request.Y))
            throw new AgentOperationException(AgentOutcome.Rejected, "x/y 必须为有限数。");

        var anchor = _registry.Get(request.NodeId);
        if (anchor is not Visual visual)
            throw new AgentOperationException(AgentOutcome.Unsupported,
                $"节点 {request.NodeId} 不是 Visual，不能作为命中坐标锚点。");
        // 旧窗口/跨 Dispatcher 的节点不能在本目标实例的 UI 线程上读取或命中。
        if (visual.Dispatcher != _dispatcher)
            throw new AgentOperationException(AgentOutcome.Rejected, "锚点属于其他 Dispatcher，不能跨线程或跨根命中。");

        // Popup 内容有独立 PresentationSource，root 即该 Popup 的根，不会落到同名主窗口。
        // 输入命中必须由 UIElement 提供（VisualTreeHelper.HitTest 会把 IsHitTestVisible=false 的装饰也算命中）。
        var root = PresentationSource.FromVisual(visual)?.RootVisual as UIElement;
        if (root is null)
            throw new AgentOperationException(AgentOutcome.Unsupported,
                "锚点没有可用的 UIElement 视觉根（窗口可能已关闭、控件已移除或根不支持输入命中）。");
        if (visual is UIElement { IsVisible: false })
            throw new AgentOperationException(AgentOutcome.Rejected, "锚点不可见（IsVisible=false）。");
        if (visual is UIElement { IsEnabled: false })
            throw new AgentOperationException(AgentOutcome.Rejected, "锚点已禁用（IsEnabled=false），请改用启用状态的锚点。");

        var local = ToLocalDip(visual, space, request.X, request.Y);
        var rootPoint = ToRootPoint(visual, root, local);
        if (!double.IsFinite(rootPoint.X) || !double.IsFinite(rootPoint.Y))
            throw new AgentOperationException(AgentOutcome.Rejected, "坐标变换后不是有限数，无法命中。");

        var hit = root.InputHitTest(rootPoint) as DependencyObject;

        return new AgentHitTestResult(
            RootNodeId: _registry.IdOf(root),
            RootX: rootPoint.X,
            RootY: rootPoint.Y,
            HitNodeId: hit is null ? null : _registry.IdOf(hit),
            HitType: hit is null ? null : UiaTypeName(hit),
            HitName: hit is null ? null : NameOf(hit),
            HitAutomationId: hit is null ? null : AutomationIdOf(hit));
    }

    /// <summary>DIP 直接使用；pixels 按锚点自身截图 DPI（非桌面 DPI）换算。</summary>
    private static Point ToLocalDip(Visual anchor, string space, double x, double y)
    {
        if (space == "dip") return new Point(x, y);

        var dpi = VisualTreeHelper.GetDpi(anchor);
        if (!(dpi.DpiScaleX > 0) || !(dpi.DpiScaleY > 0))
            throw new AgentOperationException(AgentOutcome.Rejected, "锚点 DPI 缩放无效，无法把像素坐标换算为 DIP。");
        return new Point(x / dpi.DpiScaleX, y / dpi.DpiScaleY);
    }

    /// <summary>框架正向局部→根变换；不在同一棵已连接的视觉树时拒绝，而非换根。</summary>
    private static Point ToRootPoint(Visual anchor, Visual root, Point local)
    {
        if (ReferenceEquals(anchor, root)) return local;
        try
        {
            return anchor.TransformToAncestor(root).Transform(local);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new AgentOperationException(AgentOutcome.Rejected, "锚点与视觉根不在同一棵已连接的视觉树中，无法换算坐标。");
        }
    }
}
