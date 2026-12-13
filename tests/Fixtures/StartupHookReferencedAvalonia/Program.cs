using System.IO;
using System.IO.Pipes;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using AvaloniaSample;
using SharpSight.Agent.Avalonia;
using SharpSight.Agent.Core;

namespace ShF03.AvaloniaReferenced;

/// <summary>
/// SH-F03 夹具：真实 Avalonia 11.3 进程，引用当前 SharpSight.Agent.Avalonia 但不替应用做隐式接入。
/// 桌面生命周期主窗口存在（未 Show）作为 11.3 的公开可证时点；只通过标记文件观察/控制。
/// </summary>
internal static class Program
{
    private static readonly object Sync = new();
    private static string _directory = "";
    private static NamedPipeServerStream? _occupiedPipe;

    [STAThread]
    private static void Main()
    {
        _directory = Environment.GetEnvironmentVariable("SHF03_QA_DIR")
            ?? throw new InvalidOperationException("缺少 SHF03_QA_DIR");
        Directory.CreateDirectory(_directory);
        var mode = (Environment.GetEnvironmentVariable("SHF03_MODE") ?? "passive").Trim().ToLowerInvariant();

        var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var builder = AppBuilder.Configure<App>().UsePlatformDetect();

        // 已安装但未初始化：只解析框架 Agent 类型，确保它的程序集在应用加载上下文中真实存在。
        Mark($"started pid={Environment.ProcessId} mode={mode}");
        Mark($"adapter-loaded {Describe(typeof(AvaloniaAgentExtensions).Assembly)}");

        if (mode == "explicit-fail")
        {
            _occupiedPipe = OccupyDefaultPipe();
            Mark("default-pipe-occupied");
        }
        if (mode is "explicit" or "explicit-fail")
        {
            builder = builder.UseSharpSightAgent();
            Mark("explicit-init-requested");
        }

        builder.SetupWithLifetime(lifetime);

        _ = Task.Run(() => Watch(lifetime));
        Mark("app-ready");
        Dispatcher.UIThread.MainLoop(CancellationToken.None);
        Mark("mainloop-exited");
        _occupiedPipe?.Dispose();
    }

    private static NamedPipeServerStream OccupyDefaultPipe()
    {
        // 真实的同名管道冲突：AgentServer 创建首个监听实例时会失败，而不是走发现文件或权限分支。
        return new NamedPipeServerStream(
            AgentProtocol.PipePrefix + Environment.ProcessId,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private static void Watch(ClassicDesktopStyleApplicationLifetime lifetime)
    {
        var snapshot = Path.Combine(_directory, "snapshot");
        var exit = Path.Combine(_directory, "exit");
        var releasePipe = Path.Combine(_directory, "release-pipe");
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
                if (File.Exists(releasePipe))
                {
                    _occupiedPipe?.Dispose();
                    _occupiedPipe = null;
                    File.Delete(releasePipe);
                    Mark("default-pipe-released");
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
