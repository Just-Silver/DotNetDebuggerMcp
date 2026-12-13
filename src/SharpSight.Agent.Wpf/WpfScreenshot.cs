using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

public sealed partial class WpfAgentTarget
{
    public AgentScreenshotResult Screenshot(AgentScreenshotRequest request)
    {
        var visual = ResolveScreenshotVisual(request);
        var scale = Math.Clamp(request.Scale <= 0 ? 1 : request.Scale, 0.1, 4);
        var size = SizeOf(visual);
        if (size.Width <= 0 || size.Height <= 0)
            throw new AgentException($"目标没有可渲染尺寸（{size.Width}×{size.Height}）。窗口可能尚未布局或已隐藏。");

        var dpi = VisualTreeHelper.GetDpi(visual);
        var pixelWidth = Math.Max(1, (int)Math.Ceiling(size.Width * dpi.DpiScaleX * scale));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(size.Height * dpi.DpiScaleY * scale));
        if (pixelWidth > AgentProtocol.MaxScreenshotSidePixels
            || pixelHeight > AgentProtocol.MaxScreenshotSidePixels
            || (long)pixelWidth * pixelHeight > AgentProtocol.MaxScreenshotPixels)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"截图尺寸 {pixelWidth}×{pixelHeight} 超过像素预算（单边 {AgentProtocol.MaxScreenshotSidePixels} / 总量 {AgentProtocol.MaxScreenshotPixels}）；请降低 scale。");

        var bitmap = new RenderTargetBitmap(
            pixelWidth, pixelHeight,
            dpi.PixelsPerInchX * scale, dpi.PixelsPerInchY * scale,
            PixelFormats.Pbgra32);
        // WholeWindow 必须直接渲染调用方指定的根（Host 按实际窗口标题找到的 nodeId），
        // 不能退回 MainWindow；元素仍用 VisualBrush 重绘到 0,0，避免父级布局偏移把内容画到画布外。
        var wholeWindow = request.WholeWindow || request.NodeId is null;
        if (wholeWindow)
        {
            if (request.WholeWindow && visual is not Window && PresentationSource.FromVisual(visual)?.RootVisual != visual)
                throw new AgentOperationException(AgentOutcome.Rejected,
                    "WholeWindow=true 需要窗口根节点；元素截图请传 WholeWindow=false。");
            bitmap.Render(visual);
        }
        else
        {
            RenderElement(bitmap, visual, size);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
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
            CoordinateSpace: wholeWindow ? "window" : "element",
            OriginX: 0,
            OriginY: 0,
            WasAllBlack: IsAllBlack(bitmap));
    }

    private Visual ResolveScreenshotVisual(AgentScreenshotRequest request)
    {
        if (request.NodeId is { } nodeId)
        {
            var node = _registry.Get(nodeId);
            if (node is not Visual visual)
                throw new AgentOperationException(AgentOutcome.Unsupported, $"节点 {nodeId} 不是 Visual，无法截图。");
            if (PresentationSource.FromVisual(visual) is null)
                throw new AgentOperationException(AgentOutcome.Rejected, "节点已脱离有效应用可视根，请重新 ui_find。");
            return visual;
        }

        if (_application.MainWindow is { } main) return main;
        var root = Roots().OfType<Visual>().FirstOrDefault()
            ?? throw new AgentException("应用当前没有可截图的窗口或可视根。");
        return root;
    }

    private static Size SizeOf(Visual visual) => visual switch
    {
        FrameworkElement fe => fe.RenderSize,
        _ => VisualTreeHelper.GetDescendantBounds(visual).Size,
    };

    private static void RenderElement(RenderTargetBitmap bitmap, Visual visual, Size size)
    {
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(
                new VisualBrush(visual) { Stretch = Stretch.Fill },
                null,
                new Rect(0, 0, size.Width, size.Height));
        }
        bitmap.Render(drawing);
    }

    private static bool IsAllBlack(RenderTargetBitmap bitmap)
    {
        try
        {
            var width = bitmap.PixelWidth;
            var height = bitmap.PixelHeight;
            var stride = width * 4;
            var row = new byte[stride];
            for (var y = 0; y < height; y++)
            {
                bitmap.CopyPixels(new Int32Rect(0, y, width, 1), row, stride, 0);
                for (var i = 0; i < stride; i += 4)
                    if (row[i + 3] != 0 && (row[i] | row[i + 1] | row[i + 2]) != 0)
                        return false;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? DetectLimitation(Visual visual)
        => ContainsNativeSurface(visual)
            ? "截图包含 HwndHost/WebView 等原生子表面：这些区域未捕获，可能为空白；截图不保证外部合成完整性。"
            : null;

    private static bool ContainsNativeSurface(DependencyObject node)
    {
        if (IsNativeSurface(node)) return true;
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
            if (ContainsNativeSurface(VisualTreeHelper.GetChild(node, i))) return true;
        return false;
    }

    private static bool IsNativeSurface(DependencyObject node)
    {
        if (node is HwndHost) return true;
        // WebView2 等宿主未必在当前程序集可引用，按类型名补充识别；其原生区域同样不保证被捕获。
        for (var type = node.GetType(); type is not null && type != typeof(object); type = type.BaseType)
            if (type.Name.Contains("WebView", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
