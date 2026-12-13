using Avalonia;
using Avalonia.Controls;
using FixtureInteraction;

namespace AvaloniaInteractionSample;

/// <summary>交互探针窗口（无 Agent 依赖）：NuGet 与 Startup Hook 两接入轴共用。</summary>
public static class WindowBuilder
{
    public static Window Build()
    {
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 4 };
        AvaloniaInteractionProbes.AddTo(panel);
        return new Window
        {
            Title = "Avalonia Interaction Probe",
            Width = 560,
            Height = 980,
            // 测试台面不抢前台：窗口创建不激活。
            ShowActivated = false,
            Content = new ScrollViewer { Content = panel },
        };
    }
}
