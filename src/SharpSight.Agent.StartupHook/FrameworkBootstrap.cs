using System.Reflection;
using System.Runtime.Loader;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.StartupHook;

internal static class FrameworkBootstrap
{
    private const int FrameworkProbeLimit = 450;
    private static readonly TimeSpan FrameworkProbeDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromSeconds(45);
    private delegate Task? ObserveStartup(Action<string> updateStage, CancellationToken cancellationToken);
    private sealed record Adapter(ObserveStartup Start, Assembly Assembly);

    public static async Task RunAsync(AssemblyLoadContext coreContext, string[] declared, Assembly? applicationCore)
    {
        var attempt = AgentInitializationDiagnostics.Begin("Startup Hook");
        try
        {
            AgentInitializationDiagnostics.UpdateStage(attempt, "waiting-for-framework");
            Adapter? adapter = null;
            var waitingForApplication = false;
            var lastStage = "waiting-for-framework";
            using var queueCancellation = new CancellationTokenSource();
            void UpdateStage(string stage)
            {
                if (stage == lastStage) return;
                lastStage = stage;
                AgentInitializationDiagnostics.UpdateStage(attempt, stage);
            }
            for (var probe = 0; probe < FrameworkProbeLimit; probe++)
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                if (!waitingForApplication && assemblies.Any(IsDesktopFramework))
                {
                    UpdateStage("waiting-for-application");
                    waitingForApplication = true;
                }
                var existing = assemblies.Where(assembly => IsTargetAgentAssembly(assembly, coreContext)).ToArray();
                if (existing.Any(a => a.GetName().Name == ApplicationAgentAssemblies.CoreName && a != applicationCore))
                    throw new ApplicationAgentConflictException("late-core-conflict");
                if (adapter is null && FindApplication(assemblies) is { } framework)
                    adapter = LoadAdapter(framework, coreContext, declared, existing, applicationCore);

                if (adapter is not null && existing.Any(a => a.GetName().Name == adapter.Assembly.GetName().Name && a != adapter.Assembly))
                    throw new ApplicationAgentConflictException("late-adapter-conflict");
                if (adapter?.Start(UpdateStage, queueCancellation.Token) is { } startup)
                {
                    queueCancellation.CancelAfter(QueueLifetime);
                    await startup.ConfigureAwait(false);
                    AgentInitializationDiagnostics.Succeeded(attempt);
                    return;
                }
                await Task.Delay(FrameworkProbeDelay).ConfigureAwait(false);
            }
            if (lastStage == "waiting-for-desktop-lifetime")
                AgentInitializationDiagnostics.Unsupported(attempt, "avalonia-no-verifiable-desktop-lifetime");
            else
                AgentInitializationDiagnostics.Failed(attempt, new TimeoutException("在观察期限内未找到已就绪的桌面应用。"));
        }
        catch (ApplicationAgentConflictException ex)
        {
            AgentInitializationDiagnostics.Unsupported(attempt, ex.Reason);
            Console.Error.WriteLine($"[SharpSight] 自有 Agent 依赖未替换，自动接入跳过（{ex.Reason}）。");
        }
        catch (OperationCanceledException)
        {
            AgentInitializationDiagnostics.Canceled(attempt, "dispatcher-aborted-or-application-exit");
        }
        catch (UnsupportedFrameworkException ex)
        {
            AgentInitializationDiagnostics.Unsupported(attempt, "avalonia-version-unsupported");
            Console.Error.WriteLine($"[SharpSight] Startup Hook 未接入：{ex.Message}");
        }
        catch (Exception ex)
        {
            AgentInitializationDiagnostics.Failed(attempt, ex.GetBaseException());
            Console.Error.WriteLine($"[SharpSight] Startup Hook 未接入：{ex.GetBaseException().GetType().Name}。");
        }
    }

    private static bool IsTargetAgentAssembly(Assembly assembly, AssemblyLoadContext coreContext)
        => AssemblyLoadContext.GetLoadContext(assembly) is { } context && context != coreContext
           && context is not FrameworkLoadContext
           && ApplicationAgentAssemblies.IsAgent(assembly.GetName().Name);

    private static bool IsDesktopFramework(Assembly assembly)
        => assembly.GetName().Name is "PresentationFramework" or "Avalonia.Controls";

    private static Assembly? FindApplication(Assembly[] assemblies)
        => assemblies.FirstOrDefault(assembly => assembly.GetName().Name switch
        {
            "PresentationFramework" => ReadCurrentApplication(assembly, "System.Windows.Application"),
            "Avalonia.Controls" => ReadCurrentApplication(assembly, "Avalonia.Application"),
            _ => false,
        });

    private static bool ReadCurrentApplication(Assembly assembly, string type)
        => assembly.GetType(type)?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is not null;

    private static Adapter LoadAdapter(Assembly framework, AssemblyLoadContext coreContext,
        string[] declared, Assembly[] existing, Assembly? applicationCore)
    {
        var name = framework.GetName();
        var isWpf = name.Name == "PresentationFramework";
        var version = name.Version!;
        var folder = isWpf ? "wpf" : version switch
        {
            { Major: 11, Minor: >= 3 } or { Major: 12 } => "avalonia",
            _ => throw new UnsupportedFrameworkException($"不支持 Avalonia {version}，需要 11.3+ 或 12.x。"),
        };
        var suffix = isWpf ? "Wpf" : "Avalonia";
        var adapterName = $"SharpSight.Agent.{suffix}";
        var applicationAdapter = ApplicationAgentAssemblies.Resolve(adapterName, declared, existing);
        if (applicationAdapter is not null)
            return ReuseAdapter(applicationAdapter, framework, applicationCore, suffix);

        if (declared.Concat(existing.Select(a => a.GetName().Name)).Any(n => n != ApplicationAgentAssemblies.CoreName))
            throw new ApplicationAgentConflictException("adapter-framework-mismatch");
        var install = Path.GetDirectoryName(typeof(FrameworkBootstrap).Assembly.Location)!;
        if (applicationCore is not null && !ApplicationAgentAssemblies.IsBundledCore(applicationCore, install))
            throw new ApplicationAgentConflictException("core-only-binary-mismatch");
        var context = new FrameworkLoadContext(framework, coreContext);
        var bundled = context.LoadFromAssemblyPath(Path.Combine(install, folder, adapterName + ".dll"));
        var method = FindStartupReceipt(bundled, suffix)
            ?? throw new MissingMethodException(adapterName, "TryStartFromStartupHookAsync");
        return new Adapter(method.CreateDelegate<ObserveStartup>(), bundled);
    }

    private static Adapter ReuseAdapter(Assembly adapter, Assembly framework, Assembly? applicationCore, string suffix)
    {
        var context = AssemblyLoadContext.GetLoadContext(adapter)!;
        var coreReference = adapter.GetReferencedAssemblies().FirstOrDefault(name => name.Name == ApplicationAgentAssemblies.CoreName);
        if (applicationCore is null || coreReference is null
            || context.LoadFromAssemblyName(coreReference) != applicationCore
            || context.LoadFromAssemblyName(framework.GetName()) != framework)
            throw new ApplicationAgentConflictException("adapter-load-context-mismatch");

        var receipt = FindStartupReceipt(adapter, suffix);
        if (receipt?.ReturnType != typeof(Task)) throw new ApplicationAgentConflictException("no-compatible-receipt");
        return new Adapter(receipt.CreateDelegate<ObserveStartup>(), adapter);
    }

    private static MethodInfo? FindStartupReceipt(Assembly adapter, string suffix)
        => adapter.GetType($"SharpSight.Agent.{suffix}.{suffix}AgentExtensions")?
            .GetMethod("TryStartFromStartupHookAsync", BindingFlags.Public | BindingFlags.Static,
                [typeof(Action<string>), typeof(CancellationToken)]);

    private sealed class UnsupportedFrameworkException(string message) : NotSupportedException(message);

    private sealed class FrameworkLoadContext(Assembly framework, AssemblyLoadContext core)
        : AssemblyLoadContext("SharpSight Framework Adapter")
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == "SharpSight.Agent.Core") return core.LoadFromAssemblyName(name);
            if (name.Name == framework.GetName().Name) return framework;
            if (name.Name is "WindowsBase" or "PresentationCore" or "PresentationFramework"
                || name.Name?.StartsWith("Avalonia.", StringComparison.Ordinal) == true
                || name.Name == "Avalonia")
            {
                var context = AssemblyLoadContext.GetLoadContext(framework)!;
                return context.Assemblies.FirstOrDefault(assembly => assembly.GetName().Name == name.Name)
                       ?? context.LoadFromAssemblyName(name);
            }
            return null;
        }
    }
}
