using Avalonia;

namespace AvaloniaInteractionSample;

/// <summary>Startup Hook 轴入口：不引用 Agent、不显式接入，由 DOTNET_STARTUP_HOOKS 注入。</summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
        => AppBuilder.Configure<App>().UseWin32().UseSkia().WithInterFont().LogToTrace()
#if AVA12
            .UseHarfBuzz()
#endif
            .StartWithClassicDesktopLifetime(args);
}
