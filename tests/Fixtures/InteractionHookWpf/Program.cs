using System.Windows;

namespace WpfInteractionSample;

/// <summary>Startup Hook 轴入口：不引用 Agent、不显式接入，由 DOTNET_STARTUP_HOOKS 注入。</summary>
internal static class Program
{
    [STAThread]
    public static void Main() => new Application().Run(WindowBuilder.Build());
}
