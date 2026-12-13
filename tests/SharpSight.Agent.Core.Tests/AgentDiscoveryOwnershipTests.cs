using System.Diagnostics;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 发现记录按实例拥有：旧实例的刷新/删除不得覆盖或删除同进程的新实例；
/// PID 代次按进程创建时间精确匹配；同 PID 的多个实例必须显式消歧。
/// </summary>
public sealed class AgentDiscoveryOwnershipTests
{
    [Fact]
    public async Task OldInstanceRefreshAndDispose_DoNotOverwriteOrDeleteNewerInstance()
    {
        var dir = NewDir();
        var target = new TitleTarget("new-title");
        try
        {
            await using var older = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            await using var newer = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                DiscoveryDirectory = dir,
                PipeName = "test-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);

            older.RefreshMainWindowTitle("old-title");

            var records = AgentDiscovery.Enumerate(dir);
            var newerRecord = records.Single(r => r.InstanceId == newer.Instance.InstanceId);
            Assert.Equal("new-title", newerRecord.MainWindowTitle);

            await older.DisposeAsync();
            Assert.Contains(
                AgentDiscovery.Enumerate(dir),
                r => r.InstanceId == newer.Instance.InstanceId && r.MainWindowTitle == "new-title");
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void DeleteWithOldToken_DeletesOnlyOwnedRecord()
    {
        var dir = NewDir();
        try
        {
            var first = CurrentInstance() with { Token = "token-first" };
            var second = CurrentInstance() with { Token = "token-second" };
            AgentDiscovery.Write(first, dir);
            AgentDiscovery.Write(second, dir);

            AgentDiscovery.Delete(first.Pid, first.Token, dir);

            var remaining = AgentDiscovery.Enumerate(dir);
            Assert.DoesNotContain(remaining, r => r.InstanceId == first.InstanceId);
            Assert.Contains(remaining, r => r.InstanceId == second.InstanceId);
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void RecordWithProcessStartTimeWithinOldTolerance_IsTreatedAsPidReuse()
    {
        var dir = NewDir();
        try
        {
            var instance = CurrentInstance() with { ProcessStartedUtc = CurrentStart() .AddSeconds(1) };
            AgentDiscovery.Write(instance, dir);

            Assert.Empty(AgentDiscovery.Enumerate(dir));
        }
        finally { Delete(dir); }
    }

    [Fact]
    public void MultipleLiveInstancesForSamePid_AreReportedAmbiguous()
    {
        var dir = NewDir();
        try
        {
            var first = CurrentInstance();
            var second = CurrentInstance();
            AgentDiscovery.Write(first, dir);
            AgentDiscovery.Write(second, dir);

            var resolution = AgentDiscovery.Resolve(first.Pid.ToString(), directoryOverride: dir);

            Assert.Null(resolution.Instance);
            Assert.Equal(AgentDiscoveryStatus.Ambiguous, resolution.Status);
            Assert.Equal(2, resolution.Candidates.Count);
        }
        finally { Delete(dir); }
    }

    private static DateTimeOffset CurrentStart()
    {
        using var process = Process.GetCurrentProcess();
        return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
    }

    private static AgentInstance CurrentInstance()
    {
        using var process = Process.GetCurrentProcess();
        return new AgentInstance
        {
            Schema = AgentProtocol.InstanceSchema,
            InstanceId = Guid.NewGuid().ToString("N"),
            Pid = process.Id,
            ProcessName = process.ProcessName,
            ProcessStartedUtc = CurrentStart(),
            PipeName = "test-pipe-" + Guid.NewGuid().ToString("N"),
            Token = "test-token",
            Framework = "Test",
            FrameworkVersion = "1.0",
            AgentVersion = "1.0",
            Capabilities = ["test"],
        };
    }

    private sealed class TitleTarget : IAgentTarget
    {
        private readonly string _title;

        public TitleTarget(string title) => _title = title;

        public AgentCapabilities Capabilities { get; } = new("Test", "1.0", "1.0", ["test"]);
        public string? MainWindowTitle => _title;

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
            => Task.FromResult(operation());

        public AgentFindResult Find(AgentFindRequest request)
            => new(1, _title, 0, false, []);

        public AgentActionResult Action(AgentActionRequest request)
            => new("done", "test", null);

        public AgentInputResult Input(AgentInputRequest request) => new("done", false, null, null);
        public AgentGetResult Get(AgentGetRequest request) => new("value", null);
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => new("", 1, 1, 1, null);
    }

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
