using System.Windows;
using SharpSight.Agent.Wpf;

namespace WpfBindingSample;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        this.UseSharpSightAgent();
    }
}
