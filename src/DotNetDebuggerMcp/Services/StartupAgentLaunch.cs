using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using DotNetDebugger.Session;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Services;

internal enum StartupAgentPreflightStatus
{
    Supported,
    Unsupported,
    Unknown,
}

/// <summary>Startup Hook 注入预检结论：只有 <see cref="StartupAgentPreflightStatus.Supported"/> 才允许写入环境/绑定授权管道。</summary>
internal sealed record StartupAgentPreflight(
    StartupAgentPreflightStatus Status,
    string Message,
    string? HookPath = null,
    string ApplicationDependencies = "")
{
    internal bool CanInject => Status == StartupAgentPreflightStatus.Supported;

    internal static StartupAgentPreflight Unsupported(string message) => new(StartupAgentPreflightStatus.Unsupported, message);

    internal static StartupAgentPreflight Unknown(string message) => new(StartupAgentPreflightStatus.Unknown, message);
}

internal sealed record UiLaunchOutcome(
    int ProcessId,
    string WorkingDirectory,
    string ExecutablePath,
    string InjectionText);

/// <summary>
/// Startup Hook 自动注入的宿主侧入口：预检 Hook 程序集/目标 .NET 8+/禁用开关，复用 Session 的
/// <see cref="LaunchTargetPlan"/> 做普通启动，并给出「注入失败仍正常启动」的诊断。
/// <para>不等待 Agent Ready、不附加 CLR 调试器、不自动 continue。</para>
/// </summary>
internal static class StartupAgentLaunch
{
    internal const string HookDirectoryName = "agents";
    internal const string HookFileName = "SharpSight.Agent.StartupHook.dll";

    /// <summary>
    /// 官方 CoreLib <c>StartupHookProvider.IsSupported</c> 的 feature switch 名（证据：
    /// dotnet/runtime <c>System.Private.CoreLib/System/StartupHookProvider.cs</c>，
    /// <c>AppContext.TryGetSwitch("System.StartupHookProvider.IsSupported", ...)</c>）。
    /// </summary>
    internal const string StartupHookSwitch = "System.StartupHookProvider.IsSupported";

    /// <summary>
    /// 单文件 bundle 内嵌 runtimeconfig 的只读解析入口（由 <c>SingleFileRuntimeConfig.TryRead</c> 接入）。
    /// 为 null 表示尚未接入：无 sidecar 的单文件目标只能明确诊断，不假定支持。
    /// 返回整个 runtimeconfig.json 字节内容；无法读取/不是 bundle 返回 null。
    /// </summary>
    internal static Func<string, byte[]?>? EmbeddedRuntimeConfigReader { get; set; } = SingleFileRuntimeConfig.TryRead;

    private static readonly ConcurrentDictionary<int, Process> RunningApplications = new();

    /// <summary>宿主发布目录下的统一 Hook 路径。</summary>
    internal static string ResolveHookPath()
        => Path.Combine(AppContext.BaseDirectory, HookDirectoryName, HookFileName);

    /// <summary>
    /// 预检 Startup Hook 注入可行性。任何无法确认的格式都返回 <see cref="StartupAgentPreflightStatus.Unknown"/>
    /// （调用方不得假定支持）；明确不支持的格式返回 Unsupported 中文诊断。
    /// <para>禁用开关只认官方 feature switch（runtimeconfig.dev.json 优先于 runtimeconfig.json）；
    /// 不把未证实的 <c>System.Runtime.StartupHookSupport</c> 或 <c>DOTNET_*</c> 变量当作禁用证据。</para>
    /// </summary>
    internal static StartupAgentPreflight Preflight(string hookPath, string? targetPath)
    {
        var hookError = ValidateHookPath(hookPath);
        if (hookError is not null) return StartupAgentPreflight.Unsupported(hookError);
        hookError = InspectHookAssembly(hookPath);
        if (hookError is not null) return StartupAgentPreflight.Unsupported(hookError);

        var runtime = InspectRuntimeConfig(targetPath);
        if (runtime.Error is not null) return new StartupAgentPreflight(runtime.Status, runtime.Error);
        if (runtime.HookSupportDisabled)
            return StartupAgentPreflight.Unsupported(
                $"目标 runtimeconfig 将 {StartupHookSwitch} 设为 false（{runtime.ConfigPath}）；Startup Hook 被禁用。");

        string[] dependencies = [];
        if (runtime.IsBundle && targetPath is not null)
        {
            var deps = SingleFileRuntimeConfig.TryReadDependencies(targetPath);
            if (deps is null)
                return StartupAgentPreflight.Unknown("无法核对单文件包的内嵌依赖，不自动加载第二套 Agent。");
            var applicationDependencies = ReadApplicationAgentNames(deps);
            if (applicationDependencies is null)
                return StartupAgentPreflight.Unknown("单文件包的依赖清单无效，不自动加载 Agent。");
            dependencies = applicationDependencies;
        }

        var message = dependencies.Length == 0 ? ""
            : "；单文件清单含 SharpSight Agent 依赖，不代表已初始化；仅尝试复用兼容程序集，不替换现有依赖";
        return new StartupAgentPreflight(
            StartupAgentPreflightStatus.Supported,
            $"预检通过（目标运行时 {runtime.VersionText}{message}）",
            hookPath,
            string.Join(',', dependencies));
    }

    private static string[]? ReadApplicationAgentNames(byte[] deps)
    {
        try
        {
            using var manifest = JsonDocument.Parse(deps);
            if (manifest.RootElement.ValueKind != JsonValueKind.Object
                || !manifest.RootElement.TryGetProperty("libraries", out var libraries)
                || libraries.ValueKind != JsonValueKind.Object) return null;
            return libraries.EnumerateObject().Select(library => library.Name.Split('/')[0])
                .Where(name => name is "SharpSight.Agent.Wpf" or "SharpSight.Agent.Avalonia" or "SharpSight.Agent.Core")
                .Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (JsonException) { return null; }
    }

    /// <summary>普通启动（不附加 CLR 调试器）：同一 <see cref="LaunchTargetPlan"/> 配置 + Startup Hook 注入诊断。</summary>
    internal static UiLaunchOutcome LaunchApplication(
        string commandLine, string workingDirectory, string environment, string hookPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var plan = DebugSessionManager.CreateLaunchPlan(commandLine, workingDirectory, environment);
        using var injection = StartupAgentInjection.Prepare(
            plan, string.IsNullOrWhiteSpace(hookPath) ? ResolveHookPath() : hookPath);
        injection.Configure(plan.StartInfo);

        var process = Process.Start(plan.StartInfo)
            ?? throw new InvalidOperationException($"无法启动目标进程：{plan.ExecutablePath}");
        try
        {
            // 与调试启动同语义：目标 stdin 明确 EOF，不继承/读取宿主 stdio；stdout/stderr 由 TrackApplication 独立排空。
            plan.CloseStandardInput(process);
            injection.Bind(process);
            TrackApplication(process);
        }
        catch
        {
            RunningApplications.TryRemove(process.Id, out _);
            process.Dispose();
            throw;
        }
        return new UiLaunchOutcome(process.Id, plan.EffectiveWorkingDirectory, plan.ExecutablePath,
            injection.Describe("应用已正常启动，但不会自动接入 Agent。"));
    }

    private static string? ValidateHookPath(string hookPath)
    {
        if (string.IsNullOrWhiteSpace(hookPath))
            return "Startup Hook 路径为空。";
        if (!Path.IsPathFullyQualified(hookPath))
            return $"Startup Hook 路径必须是绝对路径：{hookPath}。";
        if (hookPath.Contains(Path.PathSeparator))
            return $"Startup Hook 路径包含路径列表分隔符（{Path.PathSeparator}），无法写入 DOTNET_STARTUP_HOOKS：{hookPath}。";
        if (!File.Exists(hookPath))
            return $"Startup Hook 程序集不存在：{hookPath}（应随宿主发布到 {HookDirectoryName} 目录）。";
        return null;
    }

    private static string? InspectHookAssembly(string hookPath)
    {
        try
        {
            using var stream = File.OpenRead(hookPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                return $"Startup Hook 程序集不是有效的 .NET 程序集：{hookPath}。";

            var metadata = pe.GetMetadataReader();
            foreach (var handle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(handle);
                // CoreLib 用 assembly.GetType("StartupHook")，只认全局命名空间中的精确类型名。
                if (metadata.GetString(type.Name) != "StartupHook"
                    || metadata.GetString(type.Namespace).Length != 0) continue;
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = metadata.GetMethodDefinition(methodHandle);
                    if (metadata.GetString(method.Name) != "Initialize") continue;
                    if ((method.Attributes & MethodAttributes.Static) != 0
                        && HasNoParametersAndReturnsVoid(metadata, method))
                        return null;
                }
                return $"Startup Hook 类型缺少 static void Initialize() 入口：{hookPath}。";
            }
            return $"Startup Hook 程序集缺少类型 StartupHook：{hookPath}。";
        }
        catch (BadImageFormatException)
        {
            return $"Startup Hook 程序集不是有效的 .NET 程序集：{hookPath}。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"无法读取 Startup Hook 程序集：{hookPath}（{ex.Message}）。";
        }
    }

    private static bool HasNoParametersAndReturnsVoid(MetadataReader metadata, MethodDefinition method)
    {
        var reader = metadata.GetBlobReader(method.Signature);
        var header = reader.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method || header.IsGeneric) return false;
        if (reader.ReadCompressedInteger() != 0) return false;
        return reader.ReadByte() == (byte)SignatureTypeCode.Void;
    }

    private static RuntimeInspection InspectRuntimeConfig(string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return RuntimeInspection.Unknown(
                "无法确认目标 .NET 运行时版本：命令未指向可识别的 apphost 或 dotnet <dll>；不假定支持 Startup Hook。");

        var runtimePath = Path.ChangeExtension(targetPath, ".runtimeconfig.json");
        var devPath = Path.ChangeExtension(targetPath, ".runtimeconfig.dev.json");
        var hasRuntime = File.Exists(runtimePath);
        var hasDev = File.Exists(devPath);
        var runtimeSource = runtimePath;
        var isBundle = false;
        var runtime = hasRuntime ? ReadRuntimeOptions(runtimePath) : null;
        var dev = hasDev ? ReadRuntimeOptions(devPath) : null;

        // 单文件发布没有外置 runtimeconfig；仅对 EXE apphost 尝试从 bundle 读取，失败则明确诊断、不假定支持。
        if (runtime is null
            && targetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && EmbeddedRuntimeConfigReader is { } reader)
        {
            var bytes = reader(targetPath);
            if (bytes is { Length: > 0 })
            {
                runtimeSource = targetPath + "（bundle 内嵌 runtimeconfig）";
                runtime = ReadRuntimeOptions(runtimeSource, bytes);
                isBundle = true;
            }
        }

        if (runtime is null && dev is null)
        {
            if (!targetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return RuntimeInspection.Unknown(
                    $"无法确认目标运行时配置：未找到 {runtimePath}（非 EXE apphost 或路径不在应用目录；单文件发布/自包含时没有外置 runtimeconfig）；不假定支持 {StartupHookSwitch}。");
            return RuntimeInspection.Unknown(EmbeddedRuntimeConfigReader is null
                ? $"无法确认目标运行时配置：未找到 {runtimePath}（单文件发布/自包含/路径不在应用目录时没有外置 runtimeconfig；尚未接入 bundle 内嵌 runtimeconfig 读取）；不假定支持 {StartupHookSwitch}。"
                : $"无法确认目标运行时配置：未找到 {runtimePath}，且未能从 EXE bundle 读取内嵌 runtimeconfig（可能不是单文件、或 bundle 格式不支持）；不假定支持 {StartupHookSwitch}。");
        }

        var version = runtime?.Version ?? dev?.Version;
        if (version?.Major is null)
            return RuntimeInspection.Unknown(
                $"运行时配置未给出可识别的 .NET 版本：{runtimeSource}；不假定支持 Startup Hook。");
        if (version.Value.Major < 8)
            return RuntimeInspection.Unsupported(
                $"目标运行时 {version.Value.VersionText} 低于最低支持版本 .NET 8；不注入。", runtimeSource);

        // dev runtimeconfig 的 configProperties 优先于 runtimeconfig.json（宿主同款读取顺序）。
        var supported = dev?.StartupHookSupported ?? runtime?.StartupHookSupported;
        if (supported == false)
        {
            var source = dev?.StartupHookSupported == false ? devPath : runtimeSource;
            return new RuntimeInspection(
                StartupAgentPreflightStatus.Unsupported, null, version.Value.VersionText, true, source);
        }

        return new RuntimeInspection(
            StartupAgentPreflightStatus.Supported, null, version.Value.VersionText, false, runtimeSource, isBundle);
    }

    private static RuntimeOptionsInspection? ReadRuntimeOptions(string path)
    {
        try
        {
            return ReadRuntimeOptions(path, File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static RuntimeOptionsInspection? ReadRuntimeOptions(string path, byte[] content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("runtimeOptions", out var options)
                || options.ValueKind != JsonValueKind.Object)
                return null;
            return new RuntimeOptionsInspection(
                ReadRuntimeVersion(options),
                ReadStartupHookSwitch(options));
        }
        catch (JsonException) { return null; }
    }

    private static bool? ReadStartupHookSwitch(JsonElement options)
    {
        if (!options.TryGetProperty("configProperties", out var properties)
            || properties.ValueKind != JsonValueKind.Object
            || !properties.TryGetProperty(StartupHookSwitch, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    private static (int? Major, string? VersionText) ReadRuntimeVersion(JsonElement options)
    {
        if (options.TryGetProperty("tfm", out var tfm) && tfm.ValueKind == JsonValueKind.String)
        {
            var text = tfm.GetString();
            var major = MajorFromTfm(text);
            if (major is not null) return (major, $".NET {major}");
        }

        if (options.TryGetProperty("framework", out var framework)
            && framework.ValueKind == JsonValueKind.Object
            && framework.TryGetProperty("version", out var version)
            && version.ValueKind == JsonValueKind.String)
            return VersionFromText(version.GetString());

        foreach (var arrayName in new[] { "frameworks", "includedFrameworks" })
        {
            if (!options.TryGetProperty(arrayName, out var frameworks) || frameworks.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var item in frameworks.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("version", out var itemVersion)
                    && itemVersion.ValueKind == JsonValueKind.String)
                {
                    var result = VersionFromText(itemVersion.GetString());
                    if (result.Major is not null) return result;
                }
            }
        }
        return (null, null);
    }

    private static (int? Major, string? VersionText) VersionFromText(string? text)
    {
        var major = MajorFromVersion(text);
        return major is null ? (null, null) : (major, $".NET {major}");
    }

    private static int? MajorFromTfm(string? tfm)
    {
        if (string.IsNullOrWhiteSpace(tfm)) return null;
        var text = tfm.Trim();
        if (text.StartsWith("net", StringComparison.OrdinalIgnoreCase)) text = text[3..];
        var length = 0;
        while (length < text.Length && char.IsDigit(text[length])) length++;
        return length > 0 && int.TryParse(text[..length], out var major) ? major : null;
    }

    private static int? MajorFromVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var head = version.Trim().Split('.')[0];
        return int.TryParse(head, out var major) ? major : null;
    }

    private static void TrackApplication(Process process)
    {
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.EnableRaisingEvents = true;
        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (InvalidOperationException) { /* 进程已退出/未重定向：诊断不扩大 */ }

        RunningApplications[process.Id] = process;
        process.Exited += (_, _) =>
        {
            if (RunningApplications.TryRemove(process.Id, out var tracked)) tracked.Dispose();
        };
        if (process.HasExited && RunningApplications.TryRemove(process.Id, out var exited)) exited.Dispose();
    }

    private sealed record RuntimeOptionsInspection(
        (int? Major, string? VersionText) Version,
        bool? StartupHookSupported);

    private sealed record RuntimeInspection(
        StartupAgentPreflightStatus Status,
        string? Error,
        string? VersionText,
        bool HookSupportDisabled,
        string ConfigPath,
        bool IsBundle = false)
    {
        internal static RuntimeInspection Unknown(string error)
            => new(StartupAgentPreflightStatus.Unknown, error, null, false, "");

        internal static RuntimeInspection Unsupported(string error, string configPath)
            => new(StartupAgentPreflightStatus.Unsupported, error, null, false, configPath);
    }
}

/// <summary>一次注入尝试：预检 + StartupScope 授权；任何失败只记录诊断，不阻止普通启动/纯 CLR 调试。</summary>
internal sealed class StartupAgentInjection : IDisposable
{
    private readonly StartupScope? _scope;
    private string? _error;

    private StartupAgentInjection(StartupAgentPreflight preflight, StartupScope? scope)
    {
        Preflight = preflight;
        _scope = scope;
    }

    internal StartupAgentPreflight Preflight { get; }

    internal string? Error => _error;

    internal static StartupAgentInjection PrepareForCommandLine(
        string commandLine, string workingDirectory, string environment, string hookPath)
    {
        try
        {
            var plan = DebugSessionManager.CreateLaunchPlan(commandLine, workingDirectory, environment);
            return Prepare(plan, hookPath);
        }
        catch (Exception ex)
        {
            return new StartupAgentInjection(
                StartupAgentPreflight.Unknown($"无法预检启动目标：{ex.Message}"), null);
        }
    }

    internal static StartupAgentInjection Prepare(LaunchTargetPlan plan, string hookPath)
    {
        try
        {
            var preflight = StartupAgentLaunch.Preflight(hookPath, plan.TargetAssemblyPath);
            if (!preflight.CanInject) return new StartupAgentInjection(preflight, null);
            return new StartupAgentInjection(preflight, new StartupScope());
        }
        catch (Exception ex)
        {
            return new StartupAgentInjection(
                StartupAgentPreflight.Unknown($"无法准备 Startup Hook：{ex.Message}"), null);
        }
    }

    internal void Configure(ProcessStartInfo startInfo)
    {
        if (_scope is null || _error is not null) return;
        try
        {
            _scope.Configure(startInfo, Preflight.HookPath!);
            var name = AgentDiscovery.ApplicationDependenciesEnvironmentVariable;
            if (Preflight.ApplicationDependencies.Length > 0) startInfo.Environment[name] = Preflight.ApplicationDependencies;
            else startInfo.Environment.Remove(name);
        }
        catch (Exception ex)
        {
            _error = $"写入 Startup Hook 环境失败：{ex.Message}";
        }
    }

    internal void Bind(Process process)
    {
        if (_scope is null || _error is not null) return;
        try
        {
            _scope.Bind(process);
        }
        catch (Exception ex)
        {
            _error = $"绑定目标进程失败：{ex.Message}";
        }
    }

    internal string Describe(string fallback)
    {
        const string guidance = " 已通过 NuGet 显式接入的应用可直接用 ui_instances 发现，无需再次注入。"
            + "可改源码的 .NET 8+ WPF/Avalonia 应用也可引用对应 Agent 包，在启动时调用 UseSharpSightAgent()。";
        if (_error is not null)
            return $"Agent 注入：已请求但失败——{_error}。{fallback}{guidance}";
        if (Preflight.CanInject)
            return $"Agent 注入：已配置 Startup Hook（{Preflight.Message}）。不等待 Agent Ready，启动后用 ui_instances 确认。";
        return $"Agent 注入：未启用——{Preflight.Message} {fallback}{guidance}";
    }

    public void Dispose() => _scope?.Dispose();
}
