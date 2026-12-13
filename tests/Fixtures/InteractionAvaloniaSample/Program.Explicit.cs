using Avalonia;
using SharpSight.Agent.Avalonia;

namespace AvaloniaInteractionSample;

/// <summary>NuGet 轴入口：显式接入（PackageReference 消费方编译本文件）。</summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
        => BuildAvaloniaApp().UseSharpSightAgent().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UseWin32().UseSkia().WithInterFont().LogToTrace();
#if AVA12
        // Avalonia 12 起 AppBuilder.Setup 要求显式文本整形；11.x 没有该扩展也不要求。
        builder = builder.UseHarfBuzz();
#endif
        return builder;
    }
}
