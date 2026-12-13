using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using SharpSight.Agent.Wpf;

namespace WpfBindingSample;

/// <summary>
/// R2-F08 专用：同源业务窗口 + 显式 Agent，不依赖 Startup Hook。
/// 额外提供 UI 闸门（业务线程阻塞，不涉及 Agent）和后台命名探针（供独立断点命中）。
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        this.UseSharpSightAgent();
        new Thread(ProbeLoop) { IsBackground = true, Name = "R2F08 background probe" }.Start();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var window = MainWindow ?? Windows.OfType<Window>().FirstOrDefault();
            if (window?.Content is Panel panel) AttachGate(panel);
        }));
    }

    private static void AttachGate(Panel panel)
    {
        var button = new Button
        {
            Content = "gate",
            Height = 30,
            Width = 160,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(button, "gateButton");
        button.Click += (_, _) => Application.Current.Dispatcher.BeginInvoke(new Action(RunGate));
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
        // 业务代码阻塞 UI 线程；不持有任何 Agent/协议特权，仅用于把请求压入 Dispatcher 队列。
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
