using System.Diagnostics;
using System.Security.Cryptography;

namespace SharpSight.Agent.Core;

/// <summary>
/// 发现文件：<c>%LOCALAPPDATA%\SharpSight\Agent\instances\&lt;pid&gt;-&lt;instanceId&gt;.json</c>
///（可用 SHARPSIGHT_AGENT_DIR 覆盖）。每个实例只写/删自己的文件，旧实例的刷新或退出
/// 不会覆盖同 PID 的新实例。目录按 <c>*.json</c> 通用扫描，记录归属由内容（schema + 进程代次）判定，
/// 文件名不参与身份判断。
/// 文件同时承载管道名与一次性 token，目录依赖当前用户 ACL 作为第一层保护，管道本身再加 CurrentUserOnly。
/// </summary>
public static class AgentDiscovery
{
    public const string DirectoryEnvironmentVariable = "SHARPSIGHT_AGENT_DIR";
    public const string ApplicationDependenciesEnvironmentVariable = "SHARPSIGHT_APPLICATION_AGENT_DEPS";
    public const string ApplicationAgentConflictPrefix = "application-agent-";

    /// <summary>
    /// 没有 ready 文件、也没有初始化证据时的唯一结论：只能确认「当前没找到可用 Agent」，
    /// 不能断定目标进程未注入或未尝试注入。宿主据此与 Initializing/InitializationFailed 区分。
    /// </summary>
    public const string UnknownInjection = "未发现可用 Agent，无法确认是否已注入";

    public static string ResolveDirectory(string? directoryOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(directoryOverride)) return directoryOverride;
        var env = Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SharpSight", "Agent", "instances");
    }

    public static string NewToken()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string NewInstanceId() => Guid.NewGuid().ToString("N");

    public static AgentInstance CreateInstance(
        string instanceId,
        string pipeName,
        string token,
        AgentCapabilities capabilities,
        string? mainWindowTitle)
    {
        using var process = Process.GetCurrentProcess();
        return new AgentInstance
        {
            Schema = AgentProtocol.InstanceSchema,
            InstanceId = instanceId,
            Pid = Environment.ProcessId,
            ProcessName = process.ProcessName,
            ProcessStartedUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero),
            PipeName = pipeName,
            Token = token,
            Framework = capabilities.Framework,
            FrameworkVersion = capabilities.FrameworkVersion,
            AgentVersion = capabilities.AgentVersion,
            MainWindowTitle = mainWindowTitle,
            Capabilities = capabilities.Features,
            ProtocolVersion = AgentProtocol.Version,
        };
    }

    /// <summary>本实例独占的发现文件路径；同 PID 的多个实例不会互相覆盖。</summary>
    internal static string GetRecordPath(AgentInstance instance, string? directoryOverride = null)
        => Path.Combine(
            ResolveDirectory(directoryOverride),
            instance.Pid.ToString() + "-" + SafeFileNamePart(instance.InstanceId) + ".json");

    public static void Write(AgentInstance instance, string? directoryOverride = null)
    {
        var directory = ResolveDirectory(directoryOverride);
        Directory.CreateDirectory(directory);
        WriteAtomic(instance, Path.Combine(directory, SafeRecordFileName(instance)));
    }

    public static async Task WriteAsync(
        AgentInstance instance,
        string? directoryOverride = null,
        CancellationToken cancellationToken = default)
    {
        var directory = ResolveDirectory(directoryOverride);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, SafeRecordFileName(instance));
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, AgentJson.Serialize(instance), cancellationToken)
                .ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        finally
        {
            if (temp is not null) TryDelete(temp);
        }
    }

    private static void WriteAtomic(AgentInstance instance, string path)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, AgentJson.Serialize(instance));
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        finally
        {
            if (temp is not null) TryDelete(temp);
        }
    }

    private static string SafeRecordFileName(AgentInstance instance)
        => instance.Pid + "-" + SafeFileNamePart(instance.InstanceId) + ".json";

    private static string SafeFileNamePart(string instanceId)
    {
        var chars = instanceId.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsLetterOrDigit(chars[i]) && chars[i] is not '-' and not '_')
                chars[i] = '_';
        }
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    /// <summary>
    /// 只删除本版本能核对的记录：同 PID + token（可选）且声明本版本 schema。
    /// token 用来避免旧 Agent 删掉同 PID 新 Agent 的文件。
    /// </summary>
    public static void Delete(int pid, string? token, string? directoryOverride = null)
    {
        try
        {
            var directory = ResolveDirectory(directoryOverride);
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                var current = TryReadOwnRecord(file);
                if (current is null || current.Pid != pid) continue;
                if (token is not null && !string.Equals(current.Token, token, StringComparison.Ordinal)) continue;
                TryDelete(file);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>只删除本实例自己的记录；旧实例的 Dispose 不会影响同 PID 的新实例。</summary>
    public static void Delete(AgentInstance instance, string? directoryOverride = null)
    {
        try
        {
            var path = GetRecordPath(instance, directoryOverride);
            if (!File.Exists(path)) return;
            var current = TryReadOwnRecord(path);
            if (current is null
                || current.Pid != instance.Pid
                || !string.Equals(current.InstanceId, instance.InstanceId, StringComparison.Ordinal)
                || !string.Equals(current.Token, instance.Token, StringComparison.Ordinal))
                return;
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 读取本版本的实例记录；顺带删除本版本写入、但进程已退出或启动时间不符的陈旧记录。
    /// 无法解析或声明其他 schema 的文件不动：可能属于别的写入者，删掉会破坏它正在使用的那份记录。
    /// </summary>
    public static IReadOnlyList<AgentInstance> Enumerate(string? directoryOverride = null)
    {
        var directory = ResolveDirectory(directoryOverride);
        if (!Directory.Exists(directory)) return [];

        var result = new List<AgentInstance>();
        // 目录按 *.json 通用扫描；记录是否属于本版本由内容（schema + 进程代次）判定，文件名不参与身份判断。
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            var instance = TryReadOwnRecord(file);
            if (instance is null)
            {
                // 读不出（暂不可读/无法归属）不是陈旧证据，保留等待下次读取或由对应写入者处置。
                continue;
            }

            if (string.IsNullOrWhiteSpace(instance.InstanceId) || !IsLive(instance))
            {
                // 删除前重新确认文件仍是同一条陈旧记录，避免并发刷新后误删新写入的内容。
                TryDeleteIfUnchanged(file, instance);
                continue;
            }
            result.Add(instance);
        }
        return result.OrderBy(i => i.Pid).ThenBy(i => i.InstanceId, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 按 pid/进程名/窗口标题/InstanceId 解析。显式 instance 找不到时不再返回「未注入」结论，
    /// 而是返回 <see cref="UnknownInjection"/> 或初始化证据对应的错误；已找到的 ready 实例优先。
    /// </summary>
    public static AgentResolution Resolve(
        string process,
        string instance = "",
        string? directoryOverride = null)
    {
        var all = Enumerate(directoryOverride);
        var diagnostics = AgentInitializationDiagnostics.ReadValid(directoryOverride);
        var processText = (process ?? "").Trim();
        var instanceText = (instance ?? "").Trim();

        if (instanceText.Length > 0)
            return ResolveInstance(all, diagnostics, processText, instanceText);

        if (processText.Length == 0)
        {
            return new AgentResolution(null, "目标进程不能为空：给 pid 或进程名。", all)
            {
                Status = AgentDiscoveryStatus.InvalidSelector,
            };
        }

        return ResolveProcess(all, diagnostics, processText);
    }

    private static AgentResolution ResolveInstance(
        IReadOnlyList<AgentInstance> all,
        IReadOnlyList<AgentInitializationRecord> diagnostics,
        string processText,
        string instanceText)
    {
        var instanceMatches = all.Where(i => MatchesInstance(i, instanceText)).ToList();
        var matches = processText.Length > 0
            ? instanceMatches.Where(i => MatchesProcess(i, processText)).ToList()
            : instanceMatches;

        if (matches.Count == 1)
            return new AgentResolution(matches[0], null, []);
        if (matches.Count > 1)
        {
            return new AgentResolution(null,
                $"实例「{instanceText}」匹配到多个目标，请改用 InstanceId 精确指定：{Describe(matches)}", matches)
            {
                Status = AgentDiscoveryStatus.Ambiguous,
            };
        }

        if (instanceMatches.Count > 0)
        {
            return new AgentResolution(null,
                $"实例「{instanceText}」存在，但与 process=「{processText}」不一致"
                + (all.Count > 0 ? $"；当前可用实例：{Describe(all)}" : "。"),
                all)
            {
                Status = AgentDiscoveryStatus.Conflict,
            };
        }

        var evidence = diagnostics.Where(d => MatchesDiagnosticProcess(d, instanceText)).ToList();
        if (processText.Length > 0)
            evidence = evidence.Where(d => MatchesDiagnosticProcess(d, processText)).ToList();

        return evidence.Count > 0 ? FromDiagnostics(evidence, all) : Unknown(all);
    }

    private static AgentResolution ResolveProcess(
        IReadOnlyList<AgentInstance> all,
        IReadOnlyList<AgentInitializationRecord> diagnostics,
        string processText)
    {
        if (int.TryParse(processText, out var pid))
        {
            var exact = all.Where(i => i.Pid == pid).ToList();
            if (exact.Count == 1) return new AgentResolution(exact[0], null, []);
            if (exact.Count > 1)
            {
                return new AgentResolution(null,
                    $"pid={pid} 存在多个已注入 Agent 的实例，请用 instance=InstanceId 精确指定：{Describe(exact)}",
                    exact)
                {
                    Status = AgentDiscoveryStatus.Ambiguous,
                };
            }

            var evidence = diagnostics.Where(d => d.Pid == pid).ToList();
            return evidence.Count > 0 ? FromDiagnostics(evidence, all) : Unknown([]);
        }

        var byName = all.Where(i => MatchesProcess(i, processText)).ToList();
        if (byName.Count == 1) return new AgentResolution(byName[0], null, []);
        if (byName.Count > 1)
        {
            return new AgentResolution(null,
                $"进程「{processText}」匹配到多个已注入 Agent 的实例，请用 instance=InstanceId 或 pid 指定：{Describe(byName)}",
                byName)
            {
                Status = AgentDiscoveryStatus.Ambiguous,
            };
        }

        var evidenceByName = diagnostics.Where(d => MatchesDiagnosticProcess(d, processText)).ToList();
        return evidenceByName.Count > 0 ? FromDiagnostics(evidenceByName, all) : Unknown([]);
    }

    /// <summary>把初始化证据转成可操作的错误；状态让宿主区分「正在初始化」与「已报告失败」。</summary>
    private static AgentResolution FromDiagnostics(
        IReadOnlyList<AgentInitializationRecord> evidence,
        IReadOnlyList<AgentInstance> candidates)
    {
        var status = evidence.Any(r => r.State == AgentInitializationState.Initializing)
            ? AgentDiscoveryStatus.Initializing
            : evidence.Any(r => r.State == AgentInitializationState.Unsupported)
                ? AgentDiscoveryStatus.Unsupported
                : evidence.Any(r => r.State == AgentInitializationState.InitializationFailed)
                    ? AgentDiscoveryStatus.InitializationFailed
                    : AgentDiscoveryStatus.InitializationCanceled;

        if (evidence.Count > 1)
        {
            var multipleProcesses = evidence.Select(record => record.Pid).Distinct().Skip(1).Any();
            var advice = multipleProcesses ? "请改用 pid 或 instance=InstanceId 精确指定；" : "";
            return new AgentResolution(null,
                $"检测到 {evidence.Count} 条运行时 Agent 初始化记录："
                + $"{string.Join("；", evidence.Select(DescribeDiagnostic))}。"
                + advice + "未就绪前不能确认可用。",
                candidates)
            {
                Status = status,
            };
        }

        var record = evidence[0];
        var message = status switch
        {
            AgentDiscoveryStatus.Unsupported when IsApplicationAgentConflict(record) =>
                $"自动接入因目标应用的 Agent 程序集冲突保护而跳过（{DescribeDiagnostic(record)}）。依赖存在不代表已显式初始化。",
            AgentDiscoveryStatus.Unsupported =>
                $"检测到运行时 Agent 初始化证据（{DescribeDiagnostic(record)}）：当前框架/版本不受支持，本次不会就绪；"
                + "请查看应用启动日志或改用受支持的框架版本。",
            AgentDiscoveryStatus.InitializationFailed =>
                $"检测到运行时 Agent 初始化证据（{DescribeDiagnostic(record)}）：初始化失败，本次不会就绪；"
                + "请查看应用启动日志，按接入方式检查显式接入的 UseSharpSightAgent() 调用或 Startup Hook 诊断。",
            AgentDiscoveryStatus.InitializationCanceled =>
                $"检测到运行时 Agent 初始化证据（{DescribeDiagnostic(record)}）：本次尝试已停止，未确认 Agent 可用。",
            _ =>
                $"检测到运行时 Agent 初始化证据（{DescribeDiagnostic(record)}）：正在初始化，尚未就绪；"
                + "请稍后重试，初始化完成前不能确认可用。",
        };
        return new AgentResolution(null, message, candidates) { Status = status };
    }

    private static string DescribeDiagnostic(AgentInitializationRecord record)
    {
        var framework = string.IsNullOrWhiteSpace(record.Framework) ? "" : $" {record.Framework}";
        var stage = string.IsNullOrWhiteSpace(record.Stage) ? "" : $"，阶段 {record.Stage}";
        var state = record.State switch
        {
            AgentInitializationState.Unsupported when IsApplicationAgentConflict(record) =>
                $"自动接入跳过（{record.Reason}）",
            AgentInitializationState.Unsupported =>
                "不受支持" + (string.IsNullOrWhiteSpace(record.Reason) ? "" : $"（{record.Reason}）"),
            AgentInitializationState.InitializationFailed =>
                "初始化失败" + (string.IsNullOrWhiteSpace(record.ErrorType) ? "" : $"（{record.ErrorType}）"),
            AgentInitializationState.Canceled =>
                "已取消或退出" + (string.IsNullOrWhiteSpace(record.Reason) ? "" : $"（{record.Reason}）"),
            _ => "正在初始化",
        };
        return $"pid={record.Pid}{framework}{stage}，{state}";
    }

    private static bool IsApplicationAgentConflict(AgentInitializationRecord record)
        => record.Reason?.StartsWith(ApplicationAgentConflictPrefix, StringComparison.Ordinal) == true;

    private static AgentResolution Unknown(IReadOnlyList<AgentInstance> candidates)
        => new(null, UnknownInjection, candidates) { Status = AgentDiscoveryStatus.UnknownInjection };

    private static bool MatchesDiagnosticProcess(AgentInitializationRecord record, string text)
        => record.Pid.ToString() == text
           || string.Equals(record.ProcessName, text, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesInstance(AgentInstance instance, string text)
        => string.Equals(instance.InstanceId, text, StringComparison.Ordinal)
           || instance.Pid.ToString() == text
           || string.Equals(instance.ProcessName, text, StringComparison.OrdinalIgnoreCase)
           || string.Equals(instance.PipeName, text, StringComparison.Ordinal)
           || (instance.MainWindowTitle?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool MatchesProcess(AgentInstance instance, string text)
        => instance.Pid.ToString() == text
           || string.Equals(instance.ProcessName, text, StringComparison.OrdinalIgnoreCase)
           || (instance.MainWindowTitle?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);

    public static string Describe(IEnumerable<AgentInstance> instances)
        => string.Join("；", instances.Select(i =>
            $"{i.DisplayName} 标题「{i.MainWindowTitle ?? "(无)"}」instance={i.InstanceId}"));

    private static bool IsLive(AgentInstance instance)
        => IsProcessGenerationLive(instance.Pid, instance.ProcessStartedUtc);

    /// <summary>进程存活且创建时间精确一致；PID 复用/旧代次记录一律视为不存活。</summary>
    internal static bool IsProcessGenerationLive(int pid, DateTimeOffset processStartedUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            var started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            return started.UtcDateTime.Ticks == processStartedUtc.UtcDateTime.Ticks;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static AgentInstance? TryRead(string file)
    {
        try { return AgentJson.Deserialize<AgentInstance>(File.ReadAllText(file)); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// 只认领声明了本版本实例 schema 的记录；其他格式属于别的写入者，
    /// 既不构成可用实例，也不能作为删除陈旧记录的凭据。
    /// </summary>
    private static AgentInstance? TryReadOwnRecord(string file)
    {
        var instance = TryRead(file);
        return instance is not null
               && string.Equals(instance.Schema, AgentProtocol.InstanceSchema, StringComparison.Ordinal)
            ? instance
            : null;
    }

    private static void TryDeleteIfUnchanged(string file, AgentInstance expected)
    {
        try
        {
            var current = TryReadOwnRecord(file);
            if (current is null
                || current.Pid != expected.Pid
                || !string.Equals(current.InstanceId, expected.InstanceId, StringComparison.Ordinal)
                || current.ProcessStartedUtc.UtcDateTime.Ticks != expected.ProcessStartedUtc.UtcDateTime.Ticks)
                return;
            File.Delete(file);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public sealed record AgentResolution(
    AgentInstance? Instance,
    string? Error,
    IReadOnlyList<AgentInstance> Candidates)
{
    /// <summary>
    /// 解析结论。宿主用 <see cref="AgentDiscoveryStatus.UnknownInjection"/> 区分「未找到可用 Agent」，
    /// 用 Initializing/InitializationFailed 区分「注入口已报告状态但尚未就绪」。
    /// </summary>
    public AgentDiscoveryStatus Status { get; init; } = AgentDiscoveryStatus.Found;

    public bool HasAmbiguity => Candidates.Count > 1;

    /// <summary>没有 ready 文件也没有初始化证据；可据此前置到「上次已知实例」检查。</summary>
    public bool IsUnknownInjection => Status == AgentDiscoveryStatus.UnknownInjection;

    /// <summary>是否存在初始化阶段证据（正在初始化、已报告失败或框架不受支持）；只用于诊断，不代表可用。</summary>
    public bool HasInjectionEvidence
        => Status is AgentDiscoveryStatus.Initializing
            or AgentDiscoveryStatus.InitializationFailed
            or AgentDiscoveryStatus.InitializationCanceled
            or AgentDiscoveryStatus.Unsupported;
}

/// <summary>Agent 解析结论的稳定分类；Error 文本可能调整，宿主应优先按此判断。</summary>
public enum AgentDiscoveryStatus
{
    /// <summary>已有 ready 发现文件（是否真正可用仍需握手确认）。</summary>
    Found,

    /// <summary>没有 ready 文件，也没有初始化证据；不能断言目标进程未注入。</summary>
    UnknownInjection,

    /// <summary>注入口报告正在初始化；尚未就绪。</summary>
    Initializing,

    /// <summary>注入口报告初始化失败；本次不会就绪。</summary>
    InitializationFailed,

    /// <summary>注入口报告当前框架/版本不受支持；本次不会就绪。</summary>
    Unsupported,

    /// <summary>显式 instance 与 process 指向不同目标。</summary>
    Conflict,

    /// <summary>选择器匹配到多个已就绪实例，需精确指定。</summary>
    Ambiguous,

    /// <summary>选择器本身无效（例如 process 为空）。</summary>
    InvalidSelector,

    /// <summary>注入口报告本次初始化已取消或随应用退出；不能由此确认 Agent 可用。</summary>
    InitializationCanceled,
}
