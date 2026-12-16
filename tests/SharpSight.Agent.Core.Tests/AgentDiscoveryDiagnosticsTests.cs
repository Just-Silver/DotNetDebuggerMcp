using System.Diagnostics;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 注入入口的初始化诊断：证据只用于解释「为什么现在不可用」，不构成可用凭据；
/// 可用仍以 ready 发现文件 + 握手为准。
/// </summary>
public sealed class AgentDiscoveryDiagnosticsTests
{
    [Theory]
    [InlineData(AgentInitializationState.Initializing)]
    [InlineData(AgentInitializationState.InitializationFailed)]
    public void Resolve_OldDiagnosticForLiveProcessDoesNotClaimCurrentInitializationState(string state)
    {
        var directory = Path.Combine(Path.GetTempPath(), "agent-diagnostic-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var process = Process.GetCurrentProcess();
            AgentInitializationDiagnostics.WriteRecord(new AgentInitializationRecord
            {
                Schema = AgentInitializationDiagnostics.Schema,
                AttemptId = Guid.NewGuid().ToString("N"),
                State = state,
                Pid = process.Id,
                ProcessName = process.ProcessName,
                ProcessStartedUtc = process.StartTime.ToUniversalTime(),
                UpdatedUtc = DateTimeOffset.UtcNow.AddDays(-1),
            }, directory);

            var result = AgentDiscovery.Resolve(process.Id.ToString(), directoryOverride: directory);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, result.Status);
            Assert.Null(result.Instance);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Resolve_NoReadyFileAndNoEvidence_ReturnsUnknownInjection()
    {
        var dir = NewDir();
        try
        {
            var byPid = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Null(byPid.Instance);
            Assert.Equal(AgentDiscovery.UnknownInjection, byPid.Error);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, byPid.Status);
            Assert.True(byPid.IsUnknownInjection);
            Assert.False(byPid.HasInjectionEvidence);

            var byName = AgentDiscovery.Resolve("no-such-agent-process", directoryOverride: dir);
            Assert.Null(byName.Instance);
            Assert.Equal(AgentDiscovery.UnknownInjection, byName.Error);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, byName.Status);

            var byInstance = AgentDiscovery.Resolve("1234", "missing-instance", dir);
            Assert.Null(byInstance.Instance);
            Assert.Equal(AgentDiscovery.UnknownInjection, byInstance.Error);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, byInstance.Status);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_ProcessNameEvidence_ReportsInitializing()
    {
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("Test", dir);
            var processName = attempt.Record!.ProcessName;

            var resolution = AgentDiscovery.Resolve(processName, directoryOverride: dir);
            Assert.Null(resolution.Instance);
            Assert.Equal(AgentDiscoveryStatus.Initializing, resolution.Status);
            Assert.True(resolution.HasInjectionEvidence);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_InitializingEvidence_ReportsInitializing_AndIsNotAReadyInstance()
    {
        var dir = NewDir();
        try
        {
            AgentInitializationDiagnostics.Begin("Test", dir);

            // 诊断文件位于子目录，不得被 ready reader 当成实例文件。
            Assert.Empty(AgentDiscovery.Enumerate(dir));
            Assert.Empty(Directory.GetFiles(dir, "*.json"));

            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Null(resolution.Instance);
            Assert.Equal(AgentDiscoveryStatus.Initializing, resolution.Status);
            Assert.Contains("正在初始化", resolution.Error);
            Assert.NotEqual(AgentDiscovery.UnknownInjection, resolution.Error);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_InitializationFailedEvidence_ReportsFailure_WithoutExceptionDetail()
    {
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("WPF", dir);
            AgentInitializationDiagnostics.Failed(attempt, new InvalidOperationException("token=super-secret-value"));

            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Null(resolution.Instance);
            Assert.Equal(AgentDiscoveryStatus.InitializationFailed, resolution.Status);
            Assert.Contains("初始化失败", resolution.Error);
            Assert.Contains("显式接入", resolution.Error);
            Assert.Contains("Startup Hook", resolution.Error);
            Assert.DoesNotContain("super-secret-value", resolution.Error);

            Assert.True(File.Exists(attempt.RecordPath));
            var recordText = File.ReadAllText(attempt.RecordPath);
            Assert.DoesNotContain("super-secret-value", recordText);
            Assert.Contains(AgentInitializationState.InitializationFailed, recordText);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_ReadyFileWinsOverInitializationEvidence()
    {
        var dir = NewDir();
        try
        {
            var instance = CurrentInstance("ready");
            AgentDiscovery.Write(instance, dir);
            AgentInitializationDiagnostics.Begin("Test", dir);

            var resolution = AgentDiscovery.Resolve(instance.Pid.ToString(), directoryOverride: dir);
            Assert.Equal(AgentDiscoveryStatus.Found, resolution.Status);
            Assert.Equal(instance.InstanceId, resolution.Instance?.InstanceId);
            Assert.Null(resolution.Error);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_DeadProcessEvidence_IsIgnoredAndRemoved()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = NewDir();
        try
        {
            using var child = StartExitingChild();
            var started = new DateTimeOffset(child.StartTime.ToUniversalTime(), TimeSpan.Zero);
            child.WaitForExit();
            var record = DiagnosticRecord(child.Id, started, AgentInitializationState.Initializing);
            var path = AgentInitializationDiagnostics.WriteRecord(record, dir);

            var resolution = AgentDiscovery.Resolve(child.Id.ToString(), directoryOverride: dir);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, resolution.Status);
            Assert.Equal(AgentDiscovery.UnknownInjection, resolution.Error);
            Assert.False(File.Exists(path));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_ProcessStartGenerationMismatch_IsTreatedAsPidReuse()
    {
        var dir = NewDir();
        try
        {
            var record = DiagnosticRecord(
                Environment.ProcessId, DateTimeOffset.UtcNow.AddDays(-30), AgentInitializationState.InitializationFailed);
            var path = AgentInitializationDiagnostics.WriteRecord(record, dir);

            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, resolution.Status);
            Assert.Equal(AgentDiscovery.UnknownInjection, resolution.Error);
            Assert.False(File.Exists(path));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_CorruptEvidence_IsIgnoredAndRemoved()
    {
        var dir = NewDir();
        try
        {
            var diagnosticsDir = AgentInitializationDiagnostics.ResolveDirectory(dir);
            Directory.CreateDirectory(diagnosticsDir);
            var path = Path.Combine(diagnosticsDir, Environment.ProcessId + AgentInitializationDiagnostics.FileSuffix);
            File.WriteAllText(path, "{ not-json");

            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, resolution.Status);
            Assert.False(File.Exists(path));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_OldAttemptCannotClearOrOverwriteNewerAttempt()
    {
        var dir = NewDir();
        try
        {
            var first = AgentInitializationDiagnostics.Begin("Test", dir);
            var second = AgentInitializationDiagnostics.Begin("Test", dir);

            AgentInitializationDiagnostics.Succeeded(first);
            Assert.Equal(AgentDiscoveryStatus.Initializing, ResolveCurrent(dir).Status);

            AgentInitializationDiagnostics.Failed(first, new InvalidOperationException("old attempt"));
            Assert.Equal(AgentDiscoveryStatus.Initializing, ResolveCurrent(dir).Status);

            AgentInitializationDiagnostics.Succeeded(second);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, ResolveCurrent(dir).Status);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Diagnostics_WriteFailure_DoesNotThrow_AndLeavesNoEvidence()
    {
        var parent = NewDir();
        var blocker = Path.Combine(parent, "not-a-directory");
        File.WriteAllText(blocker, "x");
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("Test", blocker);
            AgentInitializationDiagnostics.Failed(attempt, new InvalidOperationException("secret"));

            var resolution = AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: blocker);
            Assert.Equal(AgentDiscoveryStatus.UnknownInjection, resolution.Status);
            Assert.Equal(AgentDiscovery.UnknownInjection, resolution.Error);
        }
        finally { Delete(parent); }
    }

    [Fact]
    public void Unsupported_IsReportedAsDistinctTerminalStatus()
    {
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("Avalonia", dir);
            AgentInitializationDiagnostics.UpdateStage(attempt, "dispatcher");
            AgentInitializationDiagnostics.Unsupported(attempt, "framework-version");

            var resolution = ResolveCurrent(dir);
            Assert.Null(resolution.Instance);
            Assert.Equal(AgentDiscoveryStatus.Unsupported, resolution.Status);
            Assert.True(resolution.HasInjectionEvidence);
            Assert.Contains("不受支持", resolution.Error);
            Assert.Contains("framework-version", resolution.Error);

            var record = AgentInitializationDiagnostics.ReadValid(dir).Single();
            Assert.Equal(AgentInitializationState.Unsupported, record.State);
            Assert.Equal("dispatcher", record.Stage);
            Assert.Equal("framework-version", record.Reason);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void UpdateStage_IsVisibleWhileInitializing_AndDoesNotChangeState()
    {
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("WPF", dir);
            AgentInitializationDiagnostics.UpdateStage(attempt, "ipc");

            var resolution = ResolveCurrent(dir);
            Assert.Equal(AgentDiscoveryStatus.Initializing, resolution.Status);
            Assert.Contains("ipc", resolution.Error);
            Assert.Equal("ipc", AgentInitializationDiagnostics.ReadValid(dir).Single().Stage);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Unsupported_StoresOnlySafeFixedTokens()
    {
        var dir = NewDir();
        try
        {
            var attempt = AgentInitializationDiagnostics.Begin("WPF", dir);
            AgentInitializationDiagnostics.UpdateStage(attempt, "C:\\secret\\path token=abc");
            AgentInitializationDiagnostics.Unsupported(attempt, "token=super-secret-value");

            var record = AgentInitializationDiagnostics.ReadValid(dir).Single();
            Assert.DoesNotContain("secret", record.Stage);
            Assert.DoesNotContain("secret", record.Reason);
            Assert.Equal("unknown", record.Stage);
            Assert.Equal("unknown", record.Reason);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void OldAttemptUpdatesOnlyItsOwnRecord_AndNeverChangesNewerAttempt()
    {
        var dir = NewDir();
        try
        {
            var first = AgentInitializationDiagnostics.Begin("Test", dir);
            var second = AgentInitializationDiagnostics.Begin("Test", dir);

            AgentInitializationDiagnostics.UpdateStage(first, "stale");
            AgentInitializationDiagnostics.Unsupported(first, "stale-reason");

            var resolution = ResolveCurrent(dir);
            Assert.Equal(AgentDiscoveryStatus.Initializing, resolution.Status);

            // 旧尝试只能终止自己那条记录；新尝试仍是干净、无阶段、无原因的初始化中状态。
            var records = AgentInitializationDiagnostics.ReadValid(dir);
            Assert.Equal(2, records.Count);
            var newer = records.Single(r => r.AttemptId == second.AttemptId);
            Assert.Equal(AgentInitializationState.Initializing, newer.State);
            Assert.Null(newer.Stage);
            Assert.Null(newer.Reason);
            var older = records.Single(r => r.AttemptId == first.AttemptId);
            Assert.Equal(AgentInitializationState.Unsupported, older.State);
            Assert.Equal("stale", older.Stage);
            Assert.Equal("stale-reason", older.Reason);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Enumerate_IgnoresAndPreservesRecordWithForeignSchema()
    {
        var dir = NewDir();
        try
        {
            var path = WriteForeignSchemaInstance(dir, "foreign-token");

            // 不是本版本的记录格式：既不枚举，也不能以「陈旧」为名删除，否则会破坏仍在运行的写入者。
            Assert.Empty(AgentDiscovery.Enumerate(dir));
            Assert.True(File.Exists(path));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Delete_ByPidAndToken_PreservesRecordWithForeignSchema()
    {
        var dir = NewDir();
        try
        {
            var path = WriteForeignSchemaInstance(dir, "shared-token");

            // 同 PID + 同 token 也不构成删除凭据：本版本无法核对该记录的身份格式。
            AgentDiscovery.Delete(Environment.ProcessId, "shared-token", dir);

            Assert.True(File.Exists(path));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Enumerate_IdentifiesRecordByContentNotByFileName()
    {
        var dir = NewDir();
        try
        {
            using var process = Process.GetCurrentProcess();
            var instance = CurrentInstance("content-identified");
            File.WriteAllText(Path.Combine(dir, process.Id + ".json"), AgentJson.Serialize(instance));

            // 发现目录按 *.json 通用扫描，实例身份由内容（schema + 进程代次）决定；文件名形状不参与判定。
            var found = Assert.Single(AgentDiscovery.Enumerate(dir));
            Assert.Equal(instance.InstanceId, found.InstanceId);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Enumerate_IgnoresAndPreservesUnparseableFile()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, Environment.ProcessId + ".json");
            File.WriteAllText(path, "{ not-json");

            // 读不出内容无法归属，不能当作本版本的陈旧记录清理（与诊断目录「不可读≠损坏」口径一致）。
            Assert.Empty(AgentDiscovery.Enumerate(dir));
            Assert.True(File.Exists(path));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_ExplicitInstanceProcessMismatch_ReportsConflict()
    {
        var dir = NewDir();
        try
        {
            var instance = CurrentInstance("conflict-proc");
            AgentDiscovery.Write(instance, dir);

            var resolution = AgentDiscovery.Resolve("another-process", instance.InstanceId, dir);
            Assert.Null(resolution.Instance);
            Assert.Equal(AgentDiscoveryStatus.Conflict, resolution.Status);
            Assert.Contains("不一致", resolution.Error);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void Resolve_ProcessNameAmbiguity_StillReportsMultipleCandidates()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = NewDir();
        using var child = StartLongLivedChild();
        try
        {
            AgentDiscovery.Write(CurrentInstance("dup-proc"), dir);
            AgentDiscovery.Write(InstanceFor(child, "dup-proc"), dir);

            var resolution = AgentDiscovery.Resolve("dup-proc", directoryOverride: dir);
            Assert.Null(resolution.Instance);
            Assert.Equal(AgentDiscoveryStatus.Ambiguous, resolution.Status);
            Assert.Contains("匹配到多个", resolution.Error);
            Assert.Equal(2, resolution.Candidates.Count);
        }
        finally
        {
            try { child.Kill(); child.WaitForExit(5000); } catch (Exception) { }
            Delete(dir);
        }
    }

    private static AgentResolution ResolveCurrent(string dir)
        => AgentDiscovery.Resolve(Environment.ProcessId.ToString(), directoryOverride: dir);

    private static AgentInitializationRecord DiagnosticRecord(int pid, DateTimeOffset startedUtc, string state)
        => new()
        {
            Schema = AgentInitializationDiagnostics.Schema,
            AttemptId = Guid.NewGuid().ToString("N"),
            State = state,
            Pid = pid,
            ProcessName = "diagnostic-test",
            ProcessStartedUtc = startedUtc,
            UpdatedUtc = DateTimeOffset.UtcNow,
        };

    private static AgentInstance CurrentInstance(string processName, string token = "test-token")
    {
        using var process = Process.GetCurrentProcess();
        return InstanceFor(process, processName, token);
    }

    /// <summary>写入一条声明其他 schema 的实例记录：本版本既不该把它当成实例，也无权删除它。</summary>
    private static string WriteForeignSchemaInstance(string dir, string token)
    {
        using var process = Process.GetCurrentProcess();
        var path = Path.Combine(dir, process.Id + ".json");
        File.WriteAllText(path, AgentJson.Serialize(new
        {
            schema = "sharpsight-agent-instance/3",
            instanceId = Guid.NewGuid().ToString("N"),
            pid = process.Id,
            processName = process.ProcessName,
            processStartedUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero),
            pipeName = "foreign-pipe-" + Guid.NewGuid().ToString("N"),
            token,
            framework = "Foreign",
            frameworkVersion = "9.0",
            agentVersion = "9.0",
            capabilities = new[] { "test" },
        }));
        return path;
    }

    private static AgentInstance InstanceFor(Process process, string processName, string token = "test-token")
        => new()
        {
            Schema = AgentProtocol.InstanceSchema,
            InstanceId = Guid.NewGuid().ToString("N"),
            Pid = process.Id,
            ProcessName = processName,
            ProcessStartedUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero),
            PipeName = "test-pipe-" + Guid.NewGuid().ToString("N"),
            Token = token,
            Framework = "Test",
            FrameworkVersion = "1.0",
            AgentVersion = "1.0",
            Capabilities = ["test"],
        };

    private static Process StartExitingChild()
        => Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("无法启动测试子进程");

    private static Process StartLongLivedChild()
        => Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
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
}
