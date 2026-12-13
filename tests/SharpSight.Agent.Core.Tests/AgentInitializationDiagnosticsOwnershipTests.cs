using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 初始化诊断的尝试所有权：同一进程里多个加载上下文（ALC）各自 Begin，必须留下互不覆盖的独立记录；
/// 过期、PID 复用与退出清理只处理自己那条记录，其他格式的记录既不作证据也不删除。
/// </summary>
public sealed class AgentInitializationDiagnosticsOwnershipTests
{
    /// <summary>与生产代码的每进程代次记录上限保持一致；用于验证清理策略确实有界。</summary>
    private const int RecordCap = 32;

    private const int ConcurrencyRounds = 40;

    /// <summary>放大的 framework 值只用于拉长单次记录写入窗口，让同尝试的读改写竞争可复现。</summary>
    private static readonly string Payload = "WPF-" + new string('x', 96 * 1024);

    [Fact]
    public void TwoLoadContexts_InterleavedAttempts_AreRecordedAndCompletedIndependently()
    {
        var dir = NewDir();
        try
        {
            var typeA = LoadDiagnosticsType();
            var typeB = LoadDiagnosticsType();

            var attemptA = Begin(typeA, "WPF", dir);
            var attemptB = Begin(typeB, "Avalonia", dir);

            UpdateStage(typeA, attemptA, "dispatcher");
            UpdateStage(typeB, attemptB, "ipc");

            // 交错写入后两次尝试都在，且各自保留自己的阶段。
            var records = AgentInitializationDiagnostics.ReadValid(dir);
            Assert.Equal(2, records.Count);
            Assert.Equal(2, records.Select(r => r.AttemptId).Distinct(StringComparer.Ordinal).Count());
            Assert.Contains(records, r => r.AttemptId == AttemptId(attemptA)
                && r.Framework == "WPF"
                && r.Stage == "dispatcher"
                && r.State == AgentInitializationState.Initializing);
            Assert.Contains(records, r => r.AttemptId == AttemptId(attemptB)
                && r.Framework == "Avalonia"
                && r.Stage == "ipc"
                && r.State == AgentInitializationState.Initializing);

            // 宿主按 PID 解析时能同时看到两条，而不是被后一次 Begin 覆盖成一条。
            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Equal(AgentDiscoveryStatus.Initializing, resolution.Status);
            Assert.Contains("2 条", resolution.Error);

            // A 完成删自己的记录，不影响 B；B 继续以阶段 ipc 可见。
            Succeeded(typeA, attemptA);
            var remaining = AgentInitializationDiagnostics.ReadValid(dir).Single();
            Assert.Equal(AttemptId(attemptB), remaining.AttemptId);
            Assert.Equal("ipc", remaining.Stage);

            // A 迟到的失败不能抹掉 B。
            Failed(typeA, attemptA, new InvalidOperationException("late-a"));
            Assert.Equal(AttemptId(attemptB), AgentInitializationDiagnostics.ReadValid(dir).Single().AttemptId);

            Succeeded(typeB, attemptB);
            Assert.Empty(AgentInitializationDiagnostics.ReadValid(dir));
            Assert.Empty(RecordFiles(dir));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadValid_ExpiresInitializingByTtl_KeepsRecentFailure_AndDropsExpiredTerminalRecords()
    {
        var dir = NewDir();
        try
        {
            var expiredInitializing = CurrentRecord(AgentInitializationState.Initializing, DateTimeOffset.UtcNow.AddMinutes(-2));
            var recentFailed = CurrentRecord(AgentInitializationState.InitializationFailed, DateTimeOffset.UtcNow.AddMinutes(-2));
            var expiredFailed = CurrentRecord(AgentInitializationState.InitializationFailed, DateTimeOffset.UtcNow.AddHours(-2));
            var expiredUnsupported = CurrentRecord(AgentInitializationState.Unsupported, DateTimeOffset.UtcNow.AddHours(-2));
            AgentInitializationDiagnostics.WriteRecord(expiredInitializing, dir);
            AgentInitializationDiagnostics.WriteRecord(recentFailed, dir);
            AgentInitializationDiagnostics.WriteRecord(expiredFailed, dir);
            AgentInitializationDiagnostics.WriteRecord(expiredUnsupported, dir);

            var records = AgentInitializationDiagnostics.ReadValid(dir);

            // 展示过期的 initializing 不再作为「正在初始化」证据，但文件必须保留：
            // 该尝试仍可能稍后发布取消/失败终态，删掉会让结论丢失。
            var kept = Assert.Single(records);
            Assert.Equal(recentFailed.AttemptId, kept.AttemptId);
            Assert.Equal(AgentInitializationState.InitializationFailed, kept.State);
            Assert.NotNull(FindRecordPath(dir, recentFailed.AttemptId));
            Assert.NotNull(FindRecordPath(dir, expiredInitializing.AttemptId));
            Assert.Null(FindRecordPath(dir, expiredFailed.AttemptId));
            Assert.Null(FindRecordPath(dir, expiredUnsupported.AttemptId));

            // 过期证据不得让宿主误报初始化状态。
            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Equal(AgentDiscoveryStatus.InitializationFailed, resolution.Status);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadsOfDisplayExpiredLiveAttempt_KeepFile_SoTerminalConclusionIsNotLost()
    {
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("WPF", dir);
            AgentInitializationDiagnostics.WriteRecord(
                attempt.Record! with { UpdatedUtc = DateTimeOffset.UtcNow.AddMinutes(-2) }, dir);

            // 展示窗口过期：只读解析不再声称「正在初始化」，但不得删除仍活尝试的记录。
            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, resolution.Status);
            Assert.True(File.Exists(attempt.RecordPath));

            AgentInitializationDiagnostics.Canceled(attempt, "startup-timeout");
            var record = Assert.Single(AgentInitializationDiagnostics.ReadValid(dir));
            Assert.Equal(AgentInitializationState.Canceled, record.State);
            Assert.Equal("startup-timeout", record.Reason);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadValid_TemporarilyUnreadableRecord_IsNotDeletedAsCorrupt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("WPF", dir);
            using (var hold = new FileStream(
                       attempt.RecordPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
            {
                // 暂不可读 ≠ 确定损坏：读失败时不得删除活记录。
                Assert.Empty(AgentInitializationDiagnostics.ReadValid(dir));
                Assert.True(File.Exists(attempt.RecordPath));
            }

            Assert.Single(AgentInitializationDiagnostics.ReadValid(dir));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadValid_DoesNotDeleteAnotherLoadContextLiveAttempt()
    {
        var dir = NewDir();
        try
        {
            var typeB = LoadDiagnosticsType();
            var attempt = Begin(typeB, "Avalonia", dir);

            Assert.Single(AgentInitializationDiagnostics.ReadValid(dir));
            Assert.NotNull(FindRecordPath(dir, AttemptId(attempt)));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void UpdateStage_RacingCanceled_IsLinearized_AndCannotResurrectInitializing()
    {
        var dir = NewDir();
        try
        {
            for (var round = 0; round < ConcurrencyRounds; round++)
            {
                var attempt = AgentInitializationDiagnostics.Begin(Payload, dir);
                RunConcurrently(
                    () => AgentInitializationDiagnostics.UpdateStage(attempt, "ipc"),
                    () => AgentInitializationDiagnostics.Canceled(attempt, "exit"));

                var record = AgentInitializationDiagnostics.ReadValid(dir).Single();
                Assert.True(
                    record.State != AgentInitializationState.Initializing,
                    $"round {round}: stage 写入把已取消尝试复活成了 {record.State}");
                Assert.True(
                    record.State == AgentInitializationState.Canceled,
                    $"round {round}: 终态被改写为 {record.State}");

                AgentInitializationDiagnostics.Succeeded(attempt);
            }
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void UpdateStage_RacingSucceeded_CannotResurrectRecord()
    {
        var dir = NewDir();
        try
        {
            for (var round = 0; round < ConcurrencyRounds; round++)
            {
                var attempt = AgentInitializationDiagnostics.Begin(Payload, dir);
                RunConcurrently(
                    () => AgentInitializationDiagnostics.UpdateStage(attempt, "ipc"),
                    () => AgentInitializationDiagnostics.Succeeded(attempt));

                var records = AgentInitializationDiagnostics.ReadValid(dir);
                Assert.True(records.Count == 0, $"round {round}: 成功删除后记录被阶段写入复活");

                AgentInitializationDiagnostics.Succeeded(attempt);
            }
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadValid_CleansStaleTempFiles_AndKeepsRecentOnes()
    {
        var dir = NewDir();
        try
        {
            var diagnosticsDir = AgentInitializationDiagnostics.ResolveDirectory(dir);
            Directory.CreateDirectory(diagnosticsDir);
            var stale = Path.Combine(diagnosticsDir, "123-dead" + AgentInitializationDiagnostics.FileSuffix + ".tmp");
            var recent = Path.Combine(diagnosticsDir, "123-live" + AgentInitializationDiagnostics.FileSuffix + ".tmp");
            File.WriteAllText(stale, "partial");
            File.WriteAllText(recent, "partial");
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));

            AgentInitializationDiagnostics.ReadValid(dir);

            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(recent));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Begin_ScavengesExcess_AndPrefersEvictingTerminalRecords()
    {
        var dir = NewDir();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var live = new List<AgentInitializationRecord>();
            for (var i = 0; i < RecordCap - 1; i++)
            {
                var record = CurrentRecord(AgentInitializationState.Initializing, now.AddSeconds(-i - 60));
                AgentInitializationDiagnostics.WriteRecord(record, dir);
                live.Add(record);
            }

            // 终态记录比 live 初始化更新：按「最旧优先」会误删 live，必须优先淘汰终态。
            var terminal = new List<AgentInitializationRecord>();
            for (var i = 0; i < 8; i++)
            {
                var record = CurrentRecord(AgentInitializationState.Canceled, now.AddSeconds(-i));
                AgentInitializationDiagnostics.WriteRecord(record, dir);
                terminal.Add(record);
            }
            Assert.Equal(RecordCap + 7, RecordFiles(dir).Count);

            // Begin 自身必须做有界回收，不能依赖之后是否有人调用 ReadValid。
            var attempt = AgentInitializationDiagnostics.Begin("WPF", dir);

            Assert.All(live, r => Assert.NotNull(FindRecordPath(dir, r.AttemptId)));
            Assert.All(terminal, r => Assert.Null(FindRecordPath(dir, r.AttemptId)));
            Assert.NotNull(FindRecordPath(dir, attempt.AttemptId!));
            Assert.True(
                RecordFiles(dir).Count <= RecordCap,
                $"Begin 后仍有 {RecordFiles(dir).Count} 条记录，超过上限 {RecordCap}");
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadValid_RemovesRecordWhosePidWasReusedByAnotherProcessGeneration()
    {
        var dir = NewDir();
        try
        {
            var record = CurrentRecord(AgentInitializationState.InitializationFailed, DateTimeOffset.UtcNow) with
            {
                ProcessStartedUtc = DateTimeOffset.UtcNow.AddDays(-30),
            };
            AgentInitializationDiagnostics.WriteRecord(record, dir);

            Assert.Empty(AgentInitializationDiagnostics.ReadValid(dir));
            Assert.Null(FindRecordPath(dir, record.AttemptId));

            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, resolution.Status);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Canceled_IsTerminal_AndLateUpdatesCannotReviveOrRewriteIt()
    {
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("WPF", dir);
            AgentInitializationDiagnostics.UpdateStage(attempt, "waiting-for-application");
            AgentInitializationDiagnostics.Canceled(attempt, "startup-timeout");

            var canceled = Assert.Single(AgentInitializationDiagnostics.ReadValid(dir));
            Assert.Equal(AgentInitializationState.Canceled, canceled.State);
            Assert.Equal("startup-timeout", canceled.Reason);
            Assert.Equal("waiting-for-application", canceled.Stage);

            // 迟到的阶段/失败/不受支持/重复取消不得复活或改写终态。
            AgentInitializationDiagnostics.UpdateStage(attempt, "ipc");
            AgentInitializationDiagnostics.Failed(attempt, new InvalidOperationException("late"));
            AgentInitializationDiagnostics.Unsupported(attempt, "late");
            AgentInitializationDiagnostics.Canceled(attempt, "another-reason");

            var still = Assert.Single(AgentInitializationDiagnostics.ReadValid(dir));
            Assert.Equal(AgentInitializationState.Canceled, still.State);
            Assert.Equal("startup-timeout", still.Reason);
            Assert.Equal("waiting-for-application", still.Stage);
            Assert.Null(still.ErrorType);

            // ready 仍以握手为准：真正成功时移除该尝试的证据。
            AgentInitializationDiagnostics.Succeeded(attempt);
            Assert.Empty(AgentInitializationDiagnostics.ReadValid(dir));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Canceled_StoresOnlySafeFixedTokens()
    {
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("WPF", dir);
            AgentInitializationDiagnostics.Canceled(attempt, "C:\\secret\\path token=abc");

            var record = Assert.Single(AgentInitializationDiagnostics.ReadValid(dir));
            Assert.Equal("unknown", record.Reason);
            Assert.DoesNotContain("secret", record.Reason);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Canceled_ExpiresSoonerThanFailure()
    {
        var dir = NewDir();
        try
        {
            var expiredCanceled = CurrentRecord(AgentInitializationState.Canceled, DateTimeOffset.UtcNow.AddMinutes(-15));
            var recentFailed = CurrentRecord(AgentInitializationState.InitializationFailed, DateTimeOffset.UtcNow.AddMinutes(-15));
            var freshCanceled = CurrentRecord(AgentInitializationState.Canceled, DateTimeOffset.UtcNow);
            AgentInitializationDiagnostics.WriteRecord(expiredCanceled, dir);
            AgentInitializationDiagnostics.WriteRecord(recentFailed, dir);
            AgentInitializationDiagnostics.WriteRecord(freshCanceled, dir);

            var records = AgentInitializationDiagnostics.ReadValid(dir);
            Assert.Equal(2, records.Count);
            Assert.Contains(records, r => r.AttemptId == freshCanceled.AttemptId
                && r.State == AgentInitializationState.Canceled);
            Assert.Contains(records, r => r.AttemptId == recentFailed.AttemptId);
            Assert.Null(FindRecordPath(dir, expiredCanceled.AttemptId));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Canceled_OnUnwritableDiagnosticsDirectory_DoesNotThrow()
    {
        var parent = NewDir();
        var blocker = Path.Combine(parent, "not-a-directory");
        File.WriteAllText(blocker, "x");
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("WPF", blocker);
            AgentInitializationDiagnostics.Canceled(attempt, "startup-timeout");
            Assert.Empty(AgentInitializationDiagnostics.ReadValid(blocker));
        }
        finally { Delete(parent); }
    }

    [Fact]
    public void ReadValid_RemovesEvidenceForExitedProcess_WithoutTouchingLiveAttempt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = NewDir();
        try
        {
            using var child = StartExitingChild();
            var started = new DateTimeOffset(child.StartTime.ToUniversalTime(), TimeSpan.Zero);
            child.WaitForExit();

            var dead = new AgentInitializationRecord
            {
                Schema = AgentInitializationDiagnostics.Schema,
                AttemptId = Guid.NewGuid().ToString("N"),
                State = AgentInitializationState.Initializing,
                Pid = child.Id,
                ProcessName = "exited-child",
                ProcessStartedUtc = started,
                UpdatedUtc = DateTimeOffset.UtcNow,
            };
            AgentInitializationDiagnostics.WriteRecord(dead, dir);
            var liveAttempt = AgentInitializationDiagnostics.Begin("WPF", dir);

            var records = AgentInitializationDiagnostics.ReadValid(dir);
            Assert.Equal(liveAttempt.AttemptId, Assert.Single(records).AttemptId);
            Assert.Null(FindRecordPath(dir, dead.AttemptId));
            Assert.True(File.Exists(liveAttempt.RecordPath));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadValid_IgnoresAndPreservesRecordWithForeignSchema()
    {
        var dir = NewDir();
        try
        {
            var diagnosticsDir = AgentInitializationDiagnostics.ResolveDirectory(dir);
            Directory.CreateDirectory(diagnosticsDir);
            var path = Path.Combine(
                diagnosticsDir, Environment.ProcessId + "-foreign" + AgentInitializationDiagnostics.FileSuffix);
            File.WriteAllText(path, AgentJson.Serialize(CurrentRecord(
                AgentInitializationState.Initializing, DateTimeOffset.UtcNow) with
            {
                Schema = "sharpsight-agent-init/2",
            }));

            // 其他版本的诊断格式不属于本版本：既不作为证据，也不能被当成损坏记录删除。
            Assert.Empty(AgentInitializationDiagnostics.ReadValid(dir));
            Assert.True(File.Exists(path));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadValid_CleansOnlyDamagedRecordsAndLeavesNewerAttemptsIntact()
    {
        var dir = NewDir();
        try
        {
            var freshAttempt = AgentInitializationDiagnostics.Begin("WPF", dir);
            var diagnosticsDir = AgentInitializationDiagnostics.ResolveDirectory(dir);
            var damaged = Path.Combine(
                diagnosticsDir, Environment.ProcessId + "-damaged" + AgentInitializationDiagnostics.FileSuffix);
            File.WriteAllText(damaged, "{ not-json");

            var afterCleanup = AgentInitializationDiagnostics.ReadValid(dir);
            Assert.Equal(freshAttempt.AttemptId, Assert.Single(afterCleanup).AttemptId);
            Assert.False(File.Exists(damaged));
            Assert.True(File.Exists(freshAttempt.RecordPath));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void ReadValid_BoundsRecordsPerProcessGeneration()
    {
        var dir = NewDir();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var written = new List<AgentInitializationRecord>();
            for (var i = 0; i < RecordCap + 8; i++)
            {
                var record = CurrentRecord(AgentInitializationState.Initializing, now.AddSeconds(-i));
                AgentInitializationDiagnostics.WriteRecord(record, dir);
                written.Add(record);
            }

            var records = AgentInitializationDiagnostics.ReadValid(dir);
            Assert.Equal(RecordCap, records.Count);

            var kept = records.Select(r => r.AttemptId).ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < written.Count; i++)
            {
                var expectedKept = i < RecordCap;
                Assert.Equal(expectedKept, kept.Contains(written[i].AttemptId));
                Assert.Equal(expectedKept, FindRecordPath(dir, written[i].AttemptId) is not null);
            }
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Begin_ConcurrentAttempts_LeaveOnlyCompleteParseableRecords()
    {
        var dir = NewDir();
        try
        {
            const int attempts = 16;
            var results = new AgentInitializationAttempt[attempts];
            Parallel.For(0, attempts, i =>
            {
                results[i] = AgentInitializationDiagnostics.Begin("Concurrent", dir);
            });

            var records = AgentInitializationDiagnostics.ReadValid(dir);
            Assert.Equal(attempts, records.Count);
            Assert.Equal(attempts, records.Select(r => r.AttemptId).Distinct(StringComparer.Ordinal).Count());
            Assert.All(records, r => Assert.Equal(AgentInitializationState.Initializing, r.State));
            Assert.Equal(attempts, results.Select(r => r.RecordPath).Distinct(StringComparer.Ordinal).Count());
            Assert.DoesNotContain(
                Directory.GetFiles(AgentInitializationDiagnostics.ResolveDirectory(dir)),
                f => f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
        }
        finally { Delete(dir); }
    }

    private static Type LoadDiagnosticsType()
    {
        var context = new IsolatedLoadContext();
        var assembly = context.LoadFromAssemblyPath(typeof(AgentInitializationDiagnostics).Assembly.Location);
        return assembly.GetType("SharpSight.Agent.Core.AgentInitializationDiagnostics", throwOnError: true)!;
    }

    private static object Begin(Type diagnostics, string framework, string dir)
        => diagnostics.GetMethod("Begin", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [framework, dir])!;

    private static void UpdateStage(Type diagnostics, object attempt, string stage)
        => diagnostics.GetMethod("UpdateStage", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [attempt, stage]);

    private static void Succeeded(Type diagnostics, object attempt)
        => diagnostics.GetMethod("Succeeded", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [attempt]);

    private static void Failed(Type diagnostics, object attempt, Exception error)
        => diagnostics.GetMethod("Failed", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [attempt, error]);

    private static string AttemptId(object attempt)
        => (string)attempt.GetType().GetProperty("AttemptId")!.GetValue(attempt)!;

    /// <summary>两个动作在同一道闸门后同时起跑，尽量贴近两个写者真正竞争同一记录的时序。</summary>
    private static void RunConcurrently(Action first, Action second)
    {
        using var barrier = new Barrier(2);
        var tasks = new[]
        {
            Task.Run(() => { barrier.SignalAndWait(); first(); }),
            Task.Run(() => { barrier.SignalAndWait(); second(); }),
        };
        Task.WaitAll(tasks);
    }

    private static string? FindRecordPath(string dir, string attemptId)
        => RecordFiles(dir).FirstOrDefault(file =>
            string.Equals(TryRead(file)?.AttemptId, attemptId, StringComparison.Ordinal));

    private static AgentInitializationRecord? TryRead(string file)
    {
        try { return AgentJson.Deserialize<AgentInitializationRecord>(File.ReadAllText(file)); }
        catch (Exception) { return null; }
    }

    private static IReadOnlyList<string> RecordFiles(string dir)
    {
        var diagnosticsDir = AgentInitializationDiagnostics.ResolveDirectory(dir);
        return Directory.Exists(diagnosticsDir)
            ? Directory.GetFiles(diagnosticsDir, "*" + AgentInitializationDiagnostics.FileSuffix)
            : [];
    }

    private static AgentInitializationRecord CurrentRecord(string state, DateTimeOffset updatedUtc)
    {
        using var process = Process.GetCurrentProcess();
        return new AgentInitializationRecord
        {
            Schema = AgentInitializationDiagnostics.Schema,
            AttemptId = Guid.NewGuid().ToString("N"),
            State = state,
            Pid = process.Id,
            ProcessName = process.ProcessName,
            ProcessStartedUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero),
            UpdatedUtc = updatedUtc,
        };
    }

    private static Process StartExitingChild()
        => Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("无法启动测试子进程");

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sharpsight-agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Delete(string dir)
    {
        try { Directory.Delete(dir, true); }
        catch (Exception) { }
    }

    private sealed class IsolatedLoadContext() : AssemblyLoadContext(isCollectible: true)
    {
        // Core 只依赖 BCL，交回默认上下文解析即可；本上下文只隔离 Core 自身的静态状态。
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }
}
