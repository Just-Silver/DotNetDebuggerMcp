using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;

namespace WheelSample;

/// <summary>
/// 普通自定义 Canvas 业务模型：滚轮只改变自身 Zoom 状态，并记录实际收到的路由事件源，
/// 用于验证 Agent 是在真实 InputHitTest 命中的元素上派发事件，而不是直接对锚点派发。
/// </summary>
public sealed class WheelZoomCanvas : Canvas
{
    private const double ZoomStep = 1.5;

    public double Zoom { get; private set; } = 1.0;

    public int PointerDownCount { get; private set; }

    public string LastSource { get; private set; } = "（无）";

    public string LastEvent { get; private set; } = "（无）";

    public event EventHandler? Changed;

    public WheelZoomCanvas()
    {
        Background = Brushes.LightSkyBlue;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        Zoom = Math.Clamp(Zoom * Math.Pow(ZoomStep, e.Delta.Y), 0.01, 1000);
        LastSource = AutomationIdOf(e.Source) ?? e.Source?.GetType().Name ?? "（无）";
        LastEvent = e.RoutedEvent?.Name ?? "（无）";
        Changed?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
        base.OnPointerWheelChanged(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        PointerDownCount++;
        Changed?.Invoke(this, EventArgs.Empty);
        base.OnPointerPressed(e);
    }

    private static string? AutomationIdOf(object? source)
        => source is StyledElement element ? AutomationProperties.GetAutomationId(element) : null;
}

public sealed class MainWindow : Window
{
    public MainWindow()
    {
        Title = "Avalonia 滚轮事件探针";
        Width = 520;
        Height = 720;
        // 测试台面不应被带到前台；滚轮事件完全在进程内路由，不依赖窗口激活。
        ShowActivated = false;

        var focusBox = new TextBox { Height = 28 };
        AutomationProperties.SetAutomationId(focusBox, "wheelFocusBox");
        var focusValue = new TextBlock { Text = "焦点:（无）" };
        AutomationProperties.SetAutomationId(focusValue, "wheelFocusValue");
        focusBox.GotFocus += (_, _) => focusValue.Text = "焦点:wheelFocusBox";
        focusBox.LostFocus += (_, _) => focusValue.Text = "焦点:（无）";
        Opened += (_, _) => focusBox.Focus(NavigationMethod.Unspecified);

        var zoomCanvas = new WheelZoomCanvas { Height = 90 };
        AutomationProperties.SetAutomationId(zoomCanvas, "wheelZoom");
        var zoomHit = new Border
        {
            Width = 160,
            Height = 60,
            Background = Brushes.Orange,
        };
        AutomationProperties.SetAutomationId(zoomHit, "wheelZoomHit");
        Canvas.SetLeft(zoomHit, 20);
        Canvas.SetTop(zoomHit, 10);
        zoomCanvas.Children.Add(zoomHit);

        // 锚点自身不处理滚轮：只有命中其内部 zoomHit（再冒泡到 WheelZoomCanvas）才会改变 Zoom。
        var zoomAnchor = new Border { Height = 90, Child = zoomCanvas };
        AutomationProperties.SetAutomationId(zoomAnchor, "wheelZoomAnchor");

        var zoomValue = new TextBlock { Text = "Zoom:1" };
        AutomationProperties.SetAutomationId(zoomValue, "wheelZoomValue");
        var zoomSource = new TextBlock { Text = "Source:（无）" };
        AutomationProperties.SetAutomationId(zoomSource, "wheelZoomSource");
        var zoomEvent = new TextBlock { Text = "Event:（无）" };
        AutomationProperties.SetAutomationId(zoomEvent, "wheelZoomEvent");
        var pointerCount = new TextBlock { Text = "PointerDown:0" };
        AutomationProperties.SetAutomationId(pointerCount, "wheelPointerCount");
        zoomCanvas.Changed += (_, _) =>
        {
            zoomValue.Text = $"Zoom:{zoomCanvas.Zoom:0.###}";
            zoomSource.Text = $"Source:{zoomCanvas.LastSource}";
            zoomEvent.Text = $"Event:{zoomCanvas.LastEvent}";
            pointerCount.Text = $"PointerDown:{zoomCanvas.PointerDownCount}";
        };

        var scrollContent = new Border { Height = 900, Background = Brushes.LightGreen };
        AutomationProperties.SetAutomationId(scrollContent, "wheelScrollContent");
        var scroll = new ScrollViewer
        {
            Height = 120,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = scrollContent,
        };
        AutomationProperties.SetAutomationId(scroll, "wheelScroll");
        var scrollValue = new TextBlock { Text = "OffsetY:0" };
        AutomationProperties.SetAutomationId(scrollValue, "wheelScrollValue");
        scroll.ScrollChanged += (_, _) => scrollValue.Text = $"OffsetY:{scroll.Offset.Y:0.###}";

        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 6,
            Children =
            {
                new TextBlock
                {
                    Text = "滚轮路由探针：仅 PointerWheelChanged；Zoom 与 ScrollViewer.Offset 是业务状态。",
                    TextWrapping = TextWrapping.Wrap,
                },
                focusBox, focusValue,
                zoomAnchor, zoomValue, zoomSource, zoomEvent, pointerCount,
                scroll, scrollValue,
            },
        };
    }
}
