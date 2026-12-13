using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

public sealed partial class AvaloniaAgentTarget
{
    public AgentScreenshotResult Screenshot(AgentScreenshotRequest request)
    {
        var visual = ResolveScreenshotVisual(request);
        var scale = Math.Clamp(request.Scale <= 0 ? 1 : request.Scale, 0.1, 4);
        var size = visual.Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0)
            throw new AgentException($"目标没有可渲染尺寸（{size.Width}×{size.Height}）。窗口可能尚未布局或已隐藏。");

        // 与框架渲染缩放对齐：DIP 尺寸 × RenderScaling × 调用方 scale，避免 125%/150% DPI 下输出被缩小。
        var renderScaling = TopLevel.GetTopLevel(visual)?.RenderScaling ?? 1.0;
        var pixelWidth = Math.Max(1, (int)Math.Ceiling(size.Width * renderScaling * scale));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(size.Height * renderScaling * scale));
        if (pixelWidth > AgentProtocol.MaxScreenshotSidePixels
            || pixelHeight > AgentProtocol.MaxScreenshotSidePixels
            || (long)pixelWidth * pixelHeight > AgentProtocol.MaxScreenshotPixels)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"截图尺寸 {pixelWidth}×{pixelHeight} 超过像素预算（单边 {AgentProtocol.MaxScreenshotSidePixels} / 总量 {AgentProtocol.MaxScreenshotPixels}）；请降低 scale。");
        var dpi = new Vector(96 * renderScaling * scale, 96 * renderScaling * scale);

        using var bitmap = new RenderTargetBitmap(new PixelSize(pixelWidth, pixelHeight), dpi);
        // WholeWindow 必须直接渲染调用方指定的根（Host 按实际窗口标题找到的 nodeId），不能退回 MainWindow。
        if (request.WholeWindow && visual is not TopLevel && TopLevel.GetTopLevel(visual) != visual)
            throw new AgentOperationException(AgentOutcome.Rejected,
                "WholeWindow=true 需要 TopLevel 根节点；元素截图请传 WholeWindow=false。");
        bitmap.Render(visual);

        using var stream = new MemoryStream();
        bitmap.Save(stream);
        var bytes = stream.ToArray();

        var maxBytes = request.MaxBytes <= 0 ? 2 * 1024 * 1024 : request.MaxBytes;
        if (bytes.Length > maxBytes)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"截图 {bytes.Length} 字节，超过 maxBytes {maxBytes}；可降低 scale 或改用落盘模式。");

        return new AgentScreenshotResult(
            PngBase64: Convert.ToBase64String(bytes),
            PixelWidth: pixelWidth,
            PixelHeight: pixelHeight,
            Scale: scale,
            Limitation: DetectLimitation(visual),
            Outcome: AgentOutcome.Completed,
            CoordinateSpace: request.WholeWindow || request.NodeId is null ? "window" : "element",
            OriginX: 0,
            OriginY: 0,
            WasAllBlack: null);
    }

    private Visual ResolveScreenshotVisual(AgentScreenshotRequest request)
    {
        if (request.NodeId is { } nodeId)
        {
            var node = _registry.Get(nodeId);
            if (TopLevel.GetTopLevel(node) is null)
                throw new AgentOperationException(AgentOutcome.Rejected, "节点已脱离有效 TopLevel，请重新 ui_find。");
            return node;
        }

        if (_application.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is { } main)
            return main;

        return Roots().FirstOrDefault()
               ?? throw new AgentException("应用当前没有可截图的窗口或可视根。");
    }

    private static string? DetectLimitation(Visual visual)
        => IsNativeSurface(visual) || visual.GetVisualDescendants().Any(IsNativeSurface)
            ? "截图包含 NativeControlHost/WebView 等原生子表面：这些区域未捕获，可能为空白；截图不保证外部合成完整性。"
            : null;

    private static bool IsNativeSurface(Visual visual)
    {
        // 目标自身也可能是 NativeControlHost（视觉树后代遍历不含自身），必须单独判断。
        if (visual is NativeControlHost) return true;
        for (var type = visual.GetType(); type is not null && type != typeof(object); type = type.BaseType)
            if (type.Name.Contains("WebView", StringComparison.OrdinalIgnoreCase)
                || type.Name.Contains("NativeControlHost", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
