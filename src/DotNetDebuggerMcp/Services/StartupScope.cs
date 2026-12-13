using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DotNetDebuggerMcp.Services;

internal sealed class StartupScope : IDisposable
{
    internal const string ScopeVariable = "SHARPSIGHT_STARTUP_SCOPE";
    internal const string HooksVariable = "DOTNET_STARTUP_HOOKS";
    private readonly string _name = "SharpSight.Startup." + Guid.NewGuid().ToString("N");
    private readonly NamedPipeServerStream _pipe;
    private FileStream? _hookFile;
    private bool _bound;

    internal StartupScope()
    {
        _pipe = new NamedPipeServerStream(_name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    internal void Configure(ProcessStartInfo startInfo, string hookPath)
    {
        if (!Path.IsPathFullyQualified(hookPath) || hookPath.Contains(Path.PathSeparator))
            throw new ArgumentException("Startup Hook 路径必须为不含路径列表分隔符的绝对路径。", nameof(hookPath));
        _hookFile = File.Open(hookPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        startInfo.Environment[ScopeVariable] = _name;
        startInfo.Environment.TryGetValue(HooksVariable, out var existing);
        if (string.IsNullOrEmpty(existing))
            startInfo.Environment[HooksVariable] = hookPath;
        else if (!existing.Split(Path.PathSeparator).Contains(hookPath, StringComparer.OrdinalIgnoreCase))
            startInfo.Environment[HooksVariable] = existing + Path.PathSeparator + hookPath;
    }

    internal void Bind(Process process)
    {
        var target = Process.GetProcessById(process.Id);
        try
        {
            _ = target.SafeHandle;
            if (target.StartTime != process.StartTime || target.HasExited)
                throw new InvalidOperationException("目标在 Startup Hook 授权前已退出或进程代次已变化。");
            _bound = true;
            _ = AuthorizeAsync(target);
        }
        finally
        {
            if (!_bound) target.Dispose();
        }
    }

    private async Task AuthorizeAsync(Process target)
    {
        using (target)
        using (_pipe)
        using (_hookFile)
        using (var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
        {
            try
            {
                var exit = target.WaitForExitAsync(lifetime.Token);
                while (!exit.IsCompleted)
                {
                    var connected = _pipe.WaitForConnectionAsync(lifetime.Token);
                    if (await Task.WhenAny(exit, connected).ConfigureAwait(false) == exit)
                    {
                        lifetime.Cancel();
                        await connected.ConfigureAwait(false);
                        return;
                    }

                    await connected.ConfigureAwait(false);
                    if (GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out var pid)
                        && pid == target.Id && !target.HasExited)
                    {
                        await _pipe.WriteAsync(new byte[] { 1 }, lifetime.Token).ConfigureAwait(false);
                        return;
                    }
                    _pipe.Disconnect();
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Trace.TraceWarning("SharpSight Startup Hook 启动授权未完成：{0}", ex.GetType().Name);
            }
            finally { lifetime.Cancel(); }
        }
    }

    public void Dispose()
    {
        if (!_bound)
        {
            _pipe.Dispose();
            _hookFile?.Dispose();
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
