using System.IO.Pipes;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using SharpSight.Agent.Core;
using SharpSight.Agent.StartupHook;

internal static class StartupHook
{
    private const string ScopeVariable = "SHARPSIGHT_STARTUP_SCOPE";
    private const string Prefix = "SharpSight.Startup.";
    private static int _scheduled;

    public static void Initialize()
    {
        try
        {
            var value = Environment.GetEnvironmentVariable(ScopeVariable);
            if (value is null || !value.StartsWith(Prefix, StringComparison.Ordinal)
                || !Guid.TryParseExact(value[Prefix.Length..], "N", out _)) return;
            if (Interlocked.Exchange(ref _scheduled, 1) != 0) return;
            _ = Task.Run(() => AuthorizeAsync(value));
        }
        catch (Exception ex) { Report(ex); }
    }

    private static async Task AuthorizeAsync(string scope)
    {
        try
        {
            if (!await WaitForGrantAsync(scope).ConfigureAwait(false)) return;

            Environment.SetEnvironmentVariable(ScopeVariable, null);
            var location = typeof(StartupHook).Assembly.Location;
            RemoveOwnHookPath(location);
            await BootstrapFrameworkAsync(location).ConfigureAwait(false);
        }
        catch (ApplicationAgentConflictException ex) { ReportConflict(ex.Reason); }
        catch (Exception ex) { Report(ex); }
    }

    private static async Task BootstrapFrameworkAsync(string location)
    {
        const string dependencyVariable = AgentDiscovery.ApplicationDependenciesEnvironmentVariable;
        var dependencies = ApplicationAgentAssemblies.Declared(Environment.GetEnvironmentVariable(dependencyVariable));
        Environment.SetEnvironmentVariable(dependencyVariable, null);

        var core = ApplicationAgentAssemblies.Resolve(ApplicationAgentAssemblies.CoreName, dependencies,
            AppDomain.CurrentDomain.GetAssemblies());
        if (core is not null && !ApplicationAgentAssemblies.SupportsDiagnostics(core, typeof(StartupHook).Assembly))
        {
            ReportConflict(ApplicationAgentAssemblies.CoreMismatch);
            return;
        }

        var context = new AgentLoadContext(Path.GetDirectoryName(location)!, core);
        var implementation = context.LoadFromAssemblyPath(location);
        var run = implementation.GetType("SharpSight.Agent.StartupHook.FrameworkBootstrap", throwOnError: true)!
            .GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Static)!;
        await ((Task)run.Invoke(null, [context, dependencies, core])!).ConfigureAwait(false);
    }

    private static void ReportConflict(string reason)
    {
        Report($"自动接入跳过（{reason}）；依赖存在不代表已显式初始化，现有程序集未替换。");
        try { ApplicationAgentAssemblies.RecordSkipWithoutCore(reason); }
        catch (Exception ex) { Report(ex); }
    }

    private static async Task<bool> WaitForGrantAsync(string scope)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await using var client = new NamedPipeClientStream(".", scope, PipeDirection.In, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
            var answer = new byte[1];
            if (await client.ReadAsync(answer, timeout.Token).ConfigureAwait(false) == 1 && answer[0] == 1) return true;
            Report("启动授权未获确认；未开始自动接入。");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Report("启动授权等待超时，未获确认；未开始自动接入。");
        }
        catch (IOException)
        {
            Report("启动授权通道中断，未获确认；未开始自动接入。");
        }
        return false;
    }

    private static void RemoveOwnHookPath(string location)
    {
        const string name = "DOTNET_STARTUP_HOOKS";
        var hooks = Environment.GetEnvironmentVariable(name);
        if (hooks is null) return;
        var others = hooks.Split(Path.PathSeparator).Where(p => !string.Equals(p, location, StringComparison.OrdinalIgnoreCase));
        var remaining = string.Join(Path.PathSeparator, others);
        Environment.SetEnvironmentVariable(name, remaining.Length == 0 ? null : remaining);
    }

    private static void Report(Exception error)
        => Report($"Startup Hook 初始化失败：{error.GetBaseException().GetType().Name}。");

    internal static void Report(string message) => StartupHookDiagnostics.Report(message);
}

internal static class StartupHookDiagnostics
{
    private static readonly object ReportGate = new();

    internal static void Report(string message)
    {
        try
        {
            var text = $"[SharpSight] {message}{Environment.NewLine}";
            // 重定向时按 UTF-8 写出 hook 自己的诊断，不改动目标应用的 Console 编码。
            if (Console.IsErrorRedirected)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var error = Console.OpenStandardError();
                lock (ReportGate)
                {
                    error.Write(bytes);
                    error.Flush();
                }
                return;
            }
            Console.Error.WriteLine($"[SharpSight] {message}");
        }
        catch (IOException ex) { Debug.WriteLine(ex); }
        catch (ObjectDisposedException ex) { Debug.WriteLine(ex); }
    }
}
