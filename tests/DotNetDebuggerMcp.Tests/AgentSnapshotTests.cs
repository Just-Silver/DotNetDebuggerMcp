using DotNetDebuggerMcp.Services;
using SharpSight.Agent.Core;
using System.Diagnostics;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>快照解析的歧义/唯一性：同名控件必须报歧义，不得 FirstOrDefault。</summary>
public sealed class AgentSnapshotTests
{
    [Fact]
    public void ResolveNode_MultipleMatches_ReturnsAmbiguityNotFirst()
    {
        var snapshot = new AgentSnapshot(
            "instance", 1, 10, 1, "window",
            [
                Node(1, "dup"),
                Node(2, "dup"),
                Node(3, "other"),
            ],
            IsComplete: true);

        var ex = Assert.Throws<AgentException>(() => AgentUi.ResolveNode(snapshot, -1, "dup", ""));
        Assert.Contains("匹配到 2 个", ex.Message);
    }

    [Fact]
    public void ResolveNode_UniqueMatch_ReturnsNode()
    {
        var snapshot = new AgentSnapshot(
            "instance", 1, 10, 1, "window",
            [Node(7, "unique")],
            IsComplete: true);

        var node = AgentUi.ResolveNode(snapshot, -1, "unique", "");
        Assert.Equal(7, node.Id);
    }

    [Fact]
    public void ResolveNode_IndexOutOfRange_IsRejected()
    {
        var snapshot = new AgentSnapshot(
            "instance", 1, 10, 1, "window",
            [Node(1, "a")],
            IsComplete: true);

        var ex = Assert.Throws<AgentException>(() => AgentUi.ResolveNode(snapshot, 5, "", ""));
        Assert.Contains("超出该快照", ex.Message);
    }

    private static AgentNode Node(int id, string name)
        => new(id, "Button", null, name, null, null, name,
            true, true, false, false, null, null, null, null);

    [Fact]
    public void KnownInstances_DeadProcess_IsPrunedWithSnapshot()
    {
        AgentUi.ClearForTests();
        var dead = Instance(pid: int.MaxValue);
        AgentUi.Store(dead, new AgentFindResult(1, "t", 0, false, []));
        AgentUi.PruneForTests();

        Assert.Equal(0, AgentUi.SnapshotCount);
        Assert.Equal(0, AgentUi.KnownInstanceCount);
    }

    [Fact]
    public void KnownInstances_AreBounded()
    {
        AgentUi.ClearForTests();
        for (var i = 0; i < 200; i++)
            AgentUi.Store(Instance(pid: Environment.ProcessId), new AgentFindResult(1, "t", 0, false, []));
        AgentUi.PruneForTests();

        Assert.True(AgentUi.KnownInstanceCount <= 128, $"KnownInstanceCount={AgentUi.KnownInstanceCount}");
        Assert.True(AgentUi.SnapshotCount <= 128, $"SnapshotCount={AgentUi.SnapshotCount}");
    }

    private static AgentInstance Instance(int pid)
    {
        using var process = Process.GetCurrentProcess();
        return new AgentInstance
        {
            Schema = AgentProtocol.InstanceSchema,
            InstanceId = Guid.NewGuid().ToString("N"),
            Pid = pid,
            ProcessName = "Test",
            ProcessStartedUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero),
            PipeName = "test-" + Guid.NewGuid().ToString("N"),
            Token = "token",
            Framework = "Test",
            FrameworkVersion = "1.0",
            AgentVersion = "1.0",
            Capabilities = ["test"],
        };
    }
}
