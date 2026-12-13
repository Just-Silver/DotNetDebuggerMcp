using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace AvaloniaSample;

/// <summary>
/// R2-F08 专用：同源业务窗口 + 显式 Agent，不依赖 Startup Hook。
/// 额外提供 UI 闸门（业务线程阻塞，不涉及 Agent）和后台命名探针（供独立断点命中）。
/// </summary>
public sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            if (window.Content is StackPanel panel) AttachGate(panel);
            desktop.MainWindow = window;
        }

        new Thread(ProbeLoop) { IsBackground = true, Name = "R2F08 background probe" }.Start();
        base.OnFrameworkInitializationCompleted();
    }

    private static void AttachGate(StackPanel panel)
    {
        var button = new Button
        {
            Content = "gate",
            Height = 30,
            Width = 160,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(button, "gateButton");
        button.Click += (_, _) => Dispatcher.UIThread.Post(RunGate);
        panel.Children.Add(button);
    }

    private static void RunGate()
    {
        try
        {
            var file = Environment.GetEnvironmentVariable("QA_GATE_FILE");
            if (!string.IsNullOrWhiteSpace(file)) File.WriteAllText(file, "gate");
        }
        catch { }
        Thread.Sleep(8000);
    }

    private static void ProbeLoop()
    {
        while (true)
        {
            BackgroundProbe.Tick();
            Thread.Sleep(50);
        }
    }
}

public static class BackgroundProbe
{
    private static int _ticks;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Tick() => Interlocked.Increment(ref _ticks);
}
