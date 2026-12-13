using System.Reflection;
using System.Runtime.Loader;

namespace SharpSight.Agent.StartupHook;

internal sealed class AgentLoadContext(string directory, Assembly? applicationCore) : AssemblyLoadContext("SharpSight Startup Hook")
{
    protected override Assembly? Load(AssemblyName name)
        => name.Name == ApplicationAgentAssemblies.CoreName
            ? applicationCore ?? LoadFromAssemblyPath(ApplicationAgentAssemblies.BundledCorePath(directory))
            : null;
}
