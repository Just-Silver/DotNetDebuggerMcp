using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text.Json;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.StartupHook;

internal static class ApplicationAgentAssemblies
{
    internal const string CoreName = "SharpSight.Agent.Core";
    internal const string CoreMismatch = AgentDiscovery.ApplicationAgentConflictPrefix + "core-incompatible";

    internal static string[] Declared(string? bundleDependencies)
    {
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "";
        return tpa.Split(Path.PathSeparator).Select(Path.GetFileNameWithoutExtension)
            .Concat((bundleDependencies ?? "").Split(','))
            .OfType<string>().Where(IsAgent).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static bool IsAgent(string? name)
        => name is CoreName or "SharpSight.Agent.Wpf" or "SharpSight.Agent.Avalonia";

    internal static Assembly? Resolve(string name, string[] declared, IEnumerable<Assembly> loaded)
    {
        var matching = loaded.Where(a => a.GetName().Name == name).Distinct().Take(2).ToArray();
        if (matching.Length > 1) throw new ApplicationAgentConflictException("ambiguous-assembly");
        if (matching.Length == 1) return matching[0];
        if (!declared.Contains(name, StringComparer.Ordinal)) return null;

        try { return AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(name)); }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            throw new ApplicationAgentConflictException("dependency-unavailable");
        }
    }

    internal static string BundledCorePath(string hookDirectory)
        => Path.GetFullPath(Path.Combine(hookDirectory, "..", CoreName + ".dll"));

    internal static bool IsBundledCore(Assembly assembly, string hookDirectory)
    {
        try
        {
            using var stream = File.OpenRead(BundledCorePath(hookDirectory));
            using var image = new PEReader(stream);
            var metadata = image.GetMetadataReader();
            return metadata.GetGuid(metadata.GetModuleDefinition().Mvid) == assembly.ManifestModule.ModuleVersionId;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            throw new ApplicationAgentConflictException("bundled-core-unavailable");
        }
    }

    internal static bool SupportsDiagnostics(Assembly core, Assembly hook)
    {
        var required = hook.GetReferencedAssemblies().Single(a => a.Name == CoreName);
        var type = core.GetType("SharpSight.Agent.Core.AgentInitializationDiagnostics");
        var attempt = core.GetType("SharpSight.Agent.Core.AgentInitializationAttempt");
        return core.GetName().Version >= required.Version && attempt is not null
            && type?.GetMethod("Canceled", [attempt, typeof(string)]) is not null;
    }

    internal static void RecordSkipWithoutCore(string reason)
    {
        // 不能调用旧 Core 的单 PID 写入，也不能为诊断额外加载一份不兼容的 Core。
        var root = Environment.GetEnvironmentVariable(AgentDiscovery.DirectoryEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SharpSight", "Agent", "instances");
        var directory = Path.Combine(root, AgentInitializationDiagnostics.DirectoryName);
        Directory.CreateDirectory(directory);
        using var process = Process.GetCurrentProcess();
        var id = Guid.NewGuid().ToString("N");
        var file = Path.Combine(directory, process.Id + "-" + id + AgentInitializationDiagnostics.FileSuffix);
        var temporary = file + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                schema = AgentInitializationDiagnostics.Schema,
                attemptId = id,
                pid = process.Id,
                processName = process.ProcessName,
                processStartedUtc = new DateTimeOffset(process.StartTime.ToUniversalTime()),
                updatedUtc = DateTimeOffset.UtcNow,
                framework = "Startup Hook",
                state = AgentInitializationState.Unsupported,
                stage = "application-agent-dependency",
                reason,
            }));
            File.Move(temporary, file);
        }
        finally { File.Delete(temporary); }
    }
}

internal sealed class ApplicationAgentConflictException(string cause) : NotSupportedException
{
    internal string Reason => AgentDiscovery.ApplicationAgentConflictPrefix + cause;
}
