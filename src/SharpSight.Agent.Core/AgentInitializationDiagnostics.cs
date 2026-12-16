using System.Diagnostics;
using System.Text.Json;

namespace SharpSight.Agent.Core;

/// <summary>
/// 注入入口在 ready 发现文件之前/失败时留下的轻量状态记录。
/// 记录只用于解释「为什么当前不可用」，不是可用凭据；可用仍以 ready 文件 + 握手为准。
/// 每次尝试写自己的 <c>&lt;pid&gt;-&lt;attemptId&gt;.init.json</c>，同进程的多个加载上下文不会互相覆盖。
/// 文件位于发现目录的 <c>diagnostics</c> 子目录，避免被 <see cref="AgentDiscovery.Enumerate"/> 当成实例。
/// </summary>
/// <remarks>
/// 同一次尝试的读改写用按尝试命名的 Mutex 线性化（跨加载上下文/进程）；只持有一次很小的读写，
/// 拿不到锁时放弃本次诊断更新，绝不阻塞目标应用。仍存活的初始化记录不因展示窗口过期被删除，
/// 只停止作为「正在初始化」证据，这样之后发布的取消/失败终态不会丢失。
/// </remarks>
public static class AgentInitializationDiagnostics
{
    public const string DirectoryName = "diagnostics";
    public const string FileSuffix = ".init.json";
    public const string Schema = "sharpsight-agent-init/1";

    /// <summary>同一进程代次最多保留的记录数；防止反复注入失败时目录无限增长。</summary>
    internal const int MaxRecordsPerProcessGeneration = 32;

    private static readonly TimeSpan InitializingLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CanceledLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TerminalLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan TempFileLifetime = TimeSpan.FromMinutes(10);

    /// <summary>单次诊断更新等待同尝试锁的上限；争用通常只有微秒级，超时即放弃本次更新。</summary>
    private static readonly TimeSpan LockWait = TimeSpan.FromMilliseconds(100);

    /// <summary>成功后清理要等并发的同尝试写入完成；磁盘/扫描抖动可能超过百毫秒，仍保持有界等待。</summary>
    private static readonly TimeSpan SucceededLockWait = TimeSpan.FromSeconds(1);

    public static string ResolveDirectory(string? directoryOverride = null)
        => Path.Combine(AgentDiscovery.ResolveDirectory(directoryOverride), DirectoryName);

    /// <summary>
    /// 记录一次初始化开始。任何失败都不上抛；写入失败时仍返回可传给
    /// <see cref="Failed"/> / <see cref="Succeeded"/> 的尝试标识（后续操作为空操作）。
    /// 同时做一次有界回收，保证没人读取诊断目录时也不会无限积累。
    /// </summary>
    public static AgentInitializationAttempt Begin(string? framework = null, string? directoryOverride = null)
    {
        try
        {
            var record = CreateRecord(framework);
            var directory = ResolveDirectory(directoryOverride);
            var path = Path.Combine(directory, RecordFileName(record.Pid, record.AttemptId));
            WriteRecordCore(record, path);
            _ = Scan(directory);
            return new AgentInitializationAttempt(record.AttemptId, path, record);
        }
        catch (Exception)
        {
            return default;
        }
    }

    /// <summary>
    /// 记录初始化失败。只保存异常类型名，不保存消息/token/堆栈等可能含敏感内容的信息。
    /// 只对仍处于初始化中的同一次尝试生效，迟到调用不会改写已终止的记录。
    /// </summary>
    public static void Failed(AgentInitializationAttempt attempt, Exception error)
        => TryMutateActive(attempt, current => current with
        {
            State = AgentInitializationState.InitializationFailed,
            ErrorType = error.GetType().Name,
            UpdatedUtc = DateTimeOffset.UtcNow,
        });

    /// <summary>
    /// 更新当前尝试所处阶段（例如 dispatcher/ipc）。只接受固定短标识：
    /// 小写字母、数字、连字符，最长 64；其他内容一律记为 unknown，不落异常消息/路径/token。
    /// </summary>
    public static void UpdateStage(AgentInitializationAttempt attempt, string stage)
        => TryMutateActive(attempt, current => current with
        {
            Stage = SafeToken(stage),
            UpdatedUtc = DateTimeOffset.UtcNow,
        });

    /// <summary>
    /// 把当前尝试标记为「框架/版本不受支持」这一终止状态。reason 与 stage 使用同一套
    /// 固定短标识约束，只保存可信代码，不保存任意文本；旧尝试不能覆盖新尝试。
    /// </summary>
    public static void Unsupported(AgentInitializationAttempt attempt, string reason)
        => TryMutateActive(attempt, current => current with
        {
            State = AgentInitializationState.Unsupported,
            Reason = SafeToken(reason),
            UpdatedUtc = DateTimeOffset.UtcNow,
        });

    /// <summary>
    /// 把当前尝试标记为「已取消/已停止」这一终止状态（等待期限外退出、显式停止等）。
    /// reason 约束与 stage 相同；只对初始化中的同一次尝试生效，迟到更新不会复活它。
    /// </summary>
    public static void Canceled(AgentInitializationAttempt attempt, string reason)
        => TryMutateActive(attempt, current => current with
        {
            State = AgentInitializationState.Canceled,
            Reason = SafeToken(reason),
            UpdatedUtc = DateTimeOffset.UtcNow,
        });

    /// <summary>初始化成功（ready 文件已由服务端写入）后删除本尝试的记录；不删除其他尝试的记录。</summary>
    public static void Succeeded(AgentInitializationAttempt attempt)
    {
        if (!TryGetAttemptKey(attempt, out var record)) return;
        try
        {
            using var gate = TryAcquireAttemptLock(record.Pid, record.AttemptId, SucceededLockWait);
            if (gate is null) return;

            var (status, current) = ReadRecord(attempt.RecordPath);
            if (status != RecordReadStatus.Ok
                || current is null
                || !string.Equals(current.AttemptId, record.AttemptId, StringComparison.Ordinal))
                return;
            File.Delete(attempt.RecordPath);
        }
        catch (Exception)
        {
            // 诊断清理失败不得影响目标应用。
        }
    }

    /// <summary>
    /// 读取仍属于存活进程代次的诊断记录，并清理损坏/过期/PID 复用留下的记录。
    /// 存活但展示窗口过期的初始化记录只停止展示、文件保留；同一进程代次只保留最新的
    /// <see cref="MaxRecordsPerProcessGeneration"/> 条（优先淘汰终态）。
    /// </summary>
    internal static IReadOnlyList<AgentInitializationRecord> ReadValid(string? directoryOverride = null)
    {
        var entries = Scan(ResolveDirectory(directoryOverride));
        return entries
            .Where(e => e.Display)
            .Select(e => e.Record)
            .OrderByDescending(r => r.UpdatedUtc)
            .ToList();
    }

    /// <summary>测试/工具写入指定记录，不校验进程存活；返回落盘路径，写入失败返回 null。</summary>
    internal static string? WriteRecord(AgentInitializationRecord record, string? directoryOverride = null)
    {
        try
        {
            var directory = ResolveDirectory(directoryOverride);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, RecordFileName(record.Pid, record.AttemptId));
            WriteRecordCore(record, path);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>同一次尝试的读改写必须在同一把锁内完成，否则阶段写入会把已终止/已删除的记录写回来。</summary>
    private static void TryMutateActive(
        AgentInitializationAttempt attempt,
        Func<AgentInitializationRecord, AgentInitializationRecord> update)
    {
        if (!TryGetAttemptKey(attempt, out var record)) return;
        try
        {
            using var gate = TryAcquireAttemptLock(record.Pid, record.AttemptId);
            if (gate is null) return;

            var (status, current) = ReadRecord(attempt.RecordPath);
            if (status != RecordReadStatus.Ok
                || current is null
                || !string.Equals(current.AttemptId, record.AttemptId, StringComparison.Ordinal)
                || current.State != AgentInitializationState.Initializing)
                return;

            WriteRecordCore(update(current), attempt.RecordPath);
        }
        catch (Exception)
        {
            // 诊断写入失败不得影响目标应用。
        }
    }

    private static bool TryGetAttemptKey(
        AgentInitializationAttempt attempt,
        out AgentInitializationRecord record)
    {
        record = null!;
        if (attempt.Record is not { } candidate
            || string.IsNullOrWhiteSpace(candidate.AttemptId)
            || string.IsNullOrWhiteSpace(attempt.RecordPath))
            return false;
        record = candidate;
        return true;
    }

    private static AgentInitializationRecord CreateRecord(string? framework)
    {
        using var process = Process.GetCurrentProcess();
        return new AgentInitializationRecord
        {
            Schema = Schema,
            AttemptId = AgentDiscovery.NewInstanceId(),
            State = AgentInitializationState.Initializing,
            Pid = Environment.ProcessId,
            ProcessName = process.ProcessName,
            ProcessStartedUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero),
            UpdatedUtc = DateTimeOffset.UtcNow,
            Framework = string.IsNullOrWhiteSpace(framework) ? null : framework.Trim(),
        };
    }

    /// <summary>一次扫描的结果；<see cref="Display"/> 为 false 表示文件保留但不再作为当前证据。</summary>
    private readonly record struct ScannedRecord(
        string File,
        AgentInitializationRecord Record,
        bool Display);

    /// <summary>清理 + 上限回收 + 收集；Begin 与 ReadValid 共用，保证无读时也有界。</summary>
    private static List<ScannedRecord> Scan(string directory)
    {
        var entries = new List<ScannedRecord>();
        CleanStaleTempFiles(directory);

        foreach (var file in EnumerateRecordFiles(directory))
        {
            var (status, record) = ReadRecord(file);
            if (status == RecordReadStatus.Corrupt)
            {
                TryDeleteDamaged(file);
                continue;
            }
            if (status != RecordReadStatus.Ok || record is null)
            {
                // 文件暂时不可读（IO/共享冲突）不是损坏证据，保留等待下次读取。
                continue;
            }

            if (!string.Equals(record.Schema, Schema, StringComparison.Ordinal))
            {
                // 其他版本/未来格式不属于本版本清理范围，保留给对应版本处理。
                continue;
            }

            if (string.IsNullOrWhiteSpace(record.AttemptId) || string.IsNullOrWhiteSpace(record.ProcessName))
            {
                // 结构化损坏（读得出但缺关键字段）；没有可用的尝试键，复核后按内容删除。
                TryDeleteDamaged(file);
                continue;
            }

            if (!AgentDiscovery.IsProcessGenerationLive(record.Pid, record.ProcessStartedUtc))
            {
                TryDeleteRecord(file, record);
                continue;
            }

            if (record.State == AgentInitializationState.Initializing)
            {
                entries.Add(new ScannedRecord(file, record, Display: IsWithinInitializingWindow(record)));
                continue;
            }

            if (IsTerminalState(record.State))
            {
                if (IsExpiredTerminal(record))
                {
                    TryDeleteRecord(file, record);
                    continue;
                }
                entries.Add(new ScannedRecord(file, record, Display: true));
                continue;
            }

            // 本版本不认识的未来状态：保留文件、不展示、不删除（前向兼容）。
            entries.Add(new ScannedRecord(file, record, Display: false));
        }

        ScavengeExcess(entries);
        return entries;
    }

    /// <summary>
    /// 每进程代次超出上限时回收：先淘汰终态，再淘汰展示过期的初始化记录，最后才轮到
    /// 常规存活初始化（仅在异常地超过 32 个并发尝试时作为兜底）。
    /// </summary>
    private static void ScavengeExcess(List<ScannedRecord> entries)
    {
        var groups = entries
            .GroupBy(e => (e.Record.Pid, e.Record.ProcessStartedUtc.UtcDateTime.Ticks))
            .ToList();
        foreach (var group in groups)
        {
            var ordered = group
                .OrderBy(EvictionPriority)
                .ThenBy(e => e.Record.UpdatedUtc)
                .ThenBy(e => e.Record.AttemptId, StringComparer.Ordinal)
                .ToList();
            var excess = ordered.Count - MaxRecordsPerProcessGeneration;
            for (var i = 0; i < excess; i++)
            {
                var victim = ordered[i];
                TryDeleteRecord(victim.File, victim.Record);
                entries.Remove(victim);
            }
        }
    }

    private static int EvictionPriority(ScannedRecord entry)
        => entry.Record.State != AgentInitializationState.Initializing
            ? 0
            : entry.Display ? 2 : 1;

    private static bool IsTerminalState(string state)
        => state is AgentInitializationState.InitializationFailed
            or AgentInitializationState.Unsupported
            or AgentInitializationState.Canceled;

    private static bool IsWithinInitializingWindow(AgentInitializationRecord record)
    {
        var age = DateTimeOffset.UtcNow - record.UpdatedUtc;
        return age >= TimeSpan.Zero && age <= InitializingLifetime;
    }

    /// <summary>取消是「本次已明确停止」，保留时间短于失败/不受支持，避免旧退出证据长期占据诊断。</summary>
    private static bool IsExpiredTerminal(AgentInitializationRecord record)
    {
        var age = DateTimeOffset.UtcNow - record.UpdatedUtc;
        if (age < TimeSpan.Zero) return true;
        return age > (record.State == AgentInitializationState.Canceled
            ? CanceledLifetime
            : TerminalLifetime);
    }

    private static List<string> EnumerateRecordFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*" + FileSuffix).ToList()
                : [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>崩溃遗留的临时文件按年龄清理；正在写入的临时文件会持续刷新，不会命中。</summary>
    private static void CleanStaleTempFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var cutoff = DateTime.UtcNow - TempFileLifetime;
            foreach (var file in Directory.EnumerateFiles(directory, "*.tmp"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                    File.Delete(file);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }

    private static string RecordFileName(int pid, string attemptId)
        => pid + "-" + SafeFileNamePart(attemptId) + FileSuffix;

    private static string SafeFileNamePart(string value)
    {
        var text = value.Trim();
        var chars = (text.Length > 64 ? text[..64] : text).ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsLetterOrDigit(chars[i]) && chars[i] is not '-' and not '_')
                chars[i] = '_';
        }
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    /// <summary>只保留固定机器可读短标识；不合法内容记为 unknown，避免把路径/token/异常消息写入磁盘。</summary>
    private static string SafeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unknown";
        var text = value.Trim().ToLowerInvariant();
        if (text.Length > 64) return "unknown";
        foreach (var c in text)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') continue;
            return "unknown";
        }
        return text;
    }

    private enum RecordReadStatus
    {
        Ok,
        Missing,
        Unreadable,
        Corrupt,
    }

    /// <summary>区分「暂时读不到」与「确定损坏」：前者只跳过，后者才允许清理。</summary>
    private static (RecordReadStatus Status, AgentInitializationRecord? Record) ReadRecord(string file)
    {
        string text;
        try
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return (RecordReadStatus.Missing, null); }
        catch (DirectoryNotFoundException) { return (RecordReadStatus.Missing, null); }
        catch (IOException) { return (RecordReadStatus.Unreadable, null); }
        catch (UnauthorizedAccessException) { return (RecordReadStatus.Unreadable, null); }
        catch (Exception) { return (RecordReadStatus.Unreadable, null); }

        try
        {
            var record = AgentJson.Deserialize<AgentInitializationRecord>(text);
            return record is null
                ? (RecordReadStatus.Corrupt, null)
                : (RecordReadStatus.Ok, record);
        }
        catch (JsonException) { return (RecordReadStatus.Corrupt, null); }
        catch (NotSupportedException) { return (RecordReadStatus.Corrupt, null); }
        catch (AgentException) { return (RecordReadStatus.Corrupt, null); }
        catch (Exception) { return (RecordReadStatus.Unreadable, null); }
    }

    private static bool TryDeleteDamaged(string file)
    {
        try
        {
            var (status, record) = ReadRecord(file);
            var damaged = status == RecordReadStatus.Corrupt
                || (status == RecordReadStatus.Ok
                    && record is not null
                    && (string.IsNullOrWhiteSpace(record.AttemptId)
                        || string.IsNullOrWhiteSpace(record.ProcessName)));
            if (!damaged) return false;
            File.Delete(file);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>在与写者相同的尝试锁内复核并删除，避免把并发刷新后的新记录（或活记录）删掉。</summary>
    private static bool TryDeleteRecord(string file, AgentInitializationRecord expected)
    {
        try
        {
            using var gate = TryAcquireAttemptLock(expected.Pid, expected.AttemptId, TimeSpan.Zero);
            if (gate is null) return false;

            var (status, current) = ReadRecord(file);
            if (status != RecordReadStatus.Ok
                || current is null
                || !string.Equals(current.AttemptId, expected.AttemptId, StringComparison.Ordinal)
                || !string.Equals(current.State, expected.State, StringComparison.Ordinal)
                || current.UpdatedUtc.UtcDateTime.Ticks != expected.UpdatedUtc.UtcDateTime.Ticks)
                return false;

            File.Delete(file);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>按「pid + attemptId」跨加载上下文/进程串行同一次尝试的读改写；拿不到锁就放弃本次更新。</summary>
    private static AttemptLock? TryAcquireAttemptLock(int pid, string attemptId, TimeSpan? wait = null)
    {
        var name = AttemptLockName(pid, attemptId);
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name);
            try
            {
                if (!mutex.WaitOne(wait ?? LockWait)) return null;
            }
            catch (AbandonedMutexException)
            {
                // 上一个持有者已退出；异常同时表示所有权已转给当前线程。
            }
            var gate = new AttemptLock(mutex);
            mutex = null;
            return gate;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SharpSight] 无法协调初始化诊断：{ex.GetType().Name}");
            return null;
        }
        finally { mutex?.Dispose(); }
    }

    private static string AttemptLockName(int pid, string attemptId)
        => "Local\\SharpSight.Agent.Init." + pid + "." + SafeFileNamePart(attemptId);

    private sealed class AttemptLock(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            finally { mutex.Dispose(); }
        }
    }

    private static void WriteRecordCore(AgentInitializationRecord record, string path)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, AgentJson.Serialize(record));
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        catch (Exception)
        {
            // 容量/权限/并发问题只影响诊断可见性，不影响目标应用。
        }
        finally
        {
            if (temp is not null) TryDelete(temp);
        }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception) { }
    }
}

/// <summary>一次初始化尝试的标识；默认值为写入前的失败兜底，后续操作全部为空操作。</summary>
public readonly record struct AgentInitializationAttempt(
    string? AttemptId,
    string RecordPath,
    AgentInitializationRecord? Record);

/// <summary>注入入口写入的初始化状态；这些状态只出现在诊断目录，成功后只保留 ready 文件。</summary>
public static class AgentInitializationState
{
    public const string Initializing = "initializing";
    public const string InitializationFailed = "initialization-failed";

    /// <summary>当前框架/版本不受支持；与初始化失败区分，宿主可给出不同处置建议。</summary>
    public const string Unsupported = "unsupported";

    /// <summary>本次尝试已被显式取消/停止（含等待期限外退出）；宿主不应把它当成可重试的初始化失败。</summary>
    public const string Canceled = "canceled";
}

/// <summary>诊断记录：不含 token、管道名或异常消息，只描述进程代次与初始化状态。</summary>
public sealed record AgentInitializationRecord
{
    public required string Schema { get; init; }
    public required string AttemptId { get; init; }
    public required string State { get; init; }
    public required int Pid { get; init; }
    public required string ProcessName { get; init; }
    public required DateTimeOffset ProcessStartedUtc { get; init; }
    public required DateTimeOffset UpdatedUtc { get; init; }
    public string? Framework { get; init; }
    public string? ErrorType { get; init; }

    /// <summary>初始化阶段固定短标识（如 dispatcher/ipc）；不含路径或异常消息。</summary>
    public string? Stage { get; init; }

    /// <summary>「不受支持」或「已取消」的固定短原因标识；不含路径或异常消息。</summary>
    public string? Reason { get; init; }
}
