using System.IO;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using AvaloniaSample;
using SharpSight.Agent.Core;

namespace ShF03.AvaloniaCoreOnly;

/// <summary>
/// SH-F03 夹具：真实 Avalonia 11.3 进程，只引用当前 SharpSight.Agent.Core，
/// 不引用任何框架 Agent、也不主动接入。主窗口存在但不 Show；只通过标记文件观察/控制。
/// </summary>
internal static class Program
{
    private static readonly object Sync = new();
    private static string _directory = "";

    [STAThread]
    private static void Main()
    {
        _directory = Environment.GetEnvironmentVariable("SHF03_QA_DIR")
            ?? throw new InvalidOperationException("缺少 SHF03_QA_DIR");
        Directory.CreateDirectory(_directory);

        var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Mark($"started pid={Environment.ProcessId} mode=core-only");
        // 让 Core 真实存在于应用默认加载上下文，而不是仅写在 deps.json 里。
        Mark($"core-loaded {Describe(typeof(AgentDiscovery).Assembly)}");

        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithLifetime(lifetime);

        _ = Task.Run(() => Watch(lifetime));
        Mark("app-ready");
        Dispatcher.UIThread.MainLoop(CancellationToken.None);
        Mark("mainloop-exited");
    }

    private static void Watch(ClassicDesktopStyleApplicationLifetime lifetime)
    {
        var snapshot = Path.Combine(_directory, "snapshot");
        var exit = Path.Combine(_directory, "exit");
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(snapshot))
                {
                    WriteSnapshot();
                    File.Delete(snapshot);
                }
                if (File.Exists(exit))
                {
                    Mark("graceful-exit");
                    Dispatcher.UIThread.InvokeAsync(() => lifetime.Shutdown()).GetAwaiter().GetResult();
                    return;
                }
            }
            catch (Exception ex) { Mark($"watch-failed {ex.GetType().Name}"); }
            Thread.Sleep(50);
        }
    }

    private static void WriteSnapshot()
    {
        var lines = AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => assembly.GetName().Name?.StartsWith("SharpSight.", StringComparison.Ordinal) == true)
            .Select(Describe)
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();
        var path = Path.Combine(_directory, "loaded.txt");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllLines(temp, lines);
        File.Move(temp, path, overwrite: true);
    }

    private static string Describe(System.Reflection.Assembly assembly)
    {
        var name = assembly.GetName();
        var context = AssemblyLoadContext.GetLoadContext(assembly)?.Name ?? "";
        var location = "";
        try { location = assembly.Location; }
        catch (Exception) { }
        return $"{name.Name}|{name.Version}|{context}|{location}";
    }

    private static void Mark(string text)
    {
        lock (Sync)
        {
            try { File.AppendAllText(Path.Combine(_directory, "fixture.log"),
                $"{DateTimeOffset.UtcNow:O} {text}{Environment.NewLine}"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
