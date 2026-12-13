using System.Windows;
using SharpSight.Agent.Wpf;

namespace WpfInteractionSample;

/// <summary>NuGet 轴入口：显式接入（PackageReference 消费方编译本文件）。</summary>
internal static class Program
{
    [STAThread]
    public static void Main()
    {
        var application = new Application();
        application.UseSharpSightAgent();
        application.Run(WindowBuilder.Build());
    }
}
