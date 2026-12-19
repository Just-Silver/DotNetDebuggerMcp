using System.Collections.Concurrent;
using System.Diagnostics;
using DotNetDebugger.Engine.Models;
using DotNetDebuggerMcp.RuntimeHistory;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Services;

/// <summary>
/// 宿主侧运行时 Agent 门面：解析实例、调用 Agent、保存最近一次 ui_find 快照。
/// 快照以 InstanceId（启动代次）为键，不能用 PID 复用。
/// </summary>
internal static class AgentUi
{
    internal const string MissingAgent = AgentDiscovery.UnknownInjection
        + "。请核对筛选条件和启动状态，稍后用 ui_instances 再查。已接入的运行中应用无需重启或再次注入。"
        + "WPF/Avalonia（.NET 8+）可用 ui_launch 或 debug_launch(agent=true) 请求 Startup Hook，仅在新进程启动时生效，请勿重复启动。"
        + "也可通过 NuGet 引用 SharpSight.Agent.Wpf 或 SharpSight.Agent.Avalonia，在启动代码中调用 UseSharpSightAgent() 后构建运行。";

    private const int MaxKnownInstances = 128;
    private static readonly ConcurrentDictionary<string, AgentSnapshot> Snapshots = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, AgentInstance> KnownInstances = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> SeenTicks = new(StringComparer.Ordinal);
    private static long _lastPruneTicks;
    private static int _frame;

    internal static int SnapshotCount => Snapshots.Count;
    internal static int KnownInstanceCount => KnownInstances.Count;

    public static AgentResolution Resolve(string process, string instance = "", string missingMessage = MissingAgent)
    {
        PruneIfNeeded();
        var resolution = AgentClient.Resolve(process, instance);
        if (resolution.Instance is { } found)
        {
            KnownInstances[found.InstanceId] = found;
            SeenTicks[found.InstanceId] = DateTime.UtcNow.Ticks;
            return resolution;
        }
        if (resolution.Status != AgentDiscoveryStatus.UnknownInjection) return resolution;

        // 只缓存诊断和快照；不使用已消失的发现记录连接管道。
        var processText = (process ?? "").Trim();
        var instanceText = (instance ?? "").Trim();
        var known = KnownInstances.Values.Where(i =>
            (instanceText.Length == 0 || i.InstanceId == instanceText || i.Pid.ToString() == instanceText)
            && (processText.Length == 0 || i.Pid.ToString() == processText
                || string.Equals(i.ProcessName, processText, StringComparison.OrdinalIgnoreCase)
                || (i.MainWindowTitle?.Contains(processText, StringComparison.OrdinalIgnoreCase) ?? false))
            && IsProcessAlive(i)).Take(2).ToArray();
        if (known.Length == 1)
        {
            var prior = known[0];
            SeenTicks[prior.InstanceId] = DateTime.UtcNow.Ticks;
            return resolution with
            {
                Error = $"已知 Agent 实例 {prior.InstanceId}（pid={prior.Pid}）的发现文件暂时缺失或不可读；"
                    + "本次未发送请求，请检查该应用中的 Agent 状态。",
                Candidates = [prior],
            };
        }

        return resolution with { Error = missingMessage };
    }

    public static string? DebuggerPausedReason(AgentInstance agent)
        => DebuggerPausedReason(agent.Pid);

    public static string? DebuggerPausedReason(int pid)
    {
        var active = DebugSessionService.Manager.Active;
        if (active is null || active.ProcessId != pid) return null;
        if (active.Buffer.CurrentState is not (DebugSessionState.None or DebugSessionState.Attaching
            or DebugSessionState.Launching or DebugSessionState.Stopped)) return null;
        return $"目标进程 pid={pid} 已被 CLR 调试器暂停（初始冻结、断点或异常），运行时 UI 线程不可用。"
               + "请先 debug_continue 再操作 UI；本工具不会自动继续被调试进程。";
    }

    public static Task<T> InvokeAsync<T>(
        AgentInstance instance,
        string method,
        object parameters,
        int timeoutSeconds,
        CancellationToken cancellationToken)
        => InvokeUntilAsync<T>(instance, method, parameters, RequestDeadline(timeoutSeconds), cancellationToken);

    public static async Task<T> InvokeUntilAsync<T>(AgentInstance instance, string method, object parameters,
        DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        try
        {
            var evidence = await AgentClient.InvokeUntilAsync<T>(instance, method, parameters, deadlineUtc, cancellationToken);
            RuntimeEvidence.RecordAgent(instance, method, parameters, evidence);
            return evidence;
        }
        catch (AgentCallException ex) when (ex.Outcome == AgentOutcome.OutcomeUnknown)
        {
            RuntimeEvidence.RecordUnknownOutcome(instance, method, parameters, ex);
            throw;
        }
    }

    public static DateTime RequestDeadline(int timeoutSeconds)
        => DateTime.UtcNow.AddSeconds(Math.Clamp(timeoutSeconds <= 0 ? 5 : timeoutSeconds, 1, 300));

    public static AgentSnapshot Store(AgentInstance instance, AgentFindResult result, bool filtered = false)
    {
        PruneIfNeeded();
        var snapshot = new AgentSnapshot(
            InstanceId: instance.InstanceId,
            Pid: instance.Pid,
            FrameId: Interlocked.Increment(ref _frame),
            WindowNodeId: result.WindowNodeId,
            WindowTitle: result.WindowTitle,
            Nodes: result.Nodes,
            IsComplete: !filtered && !result.Truncated && result.Total <= result.Nodes.Count);
        Snapshots[instance.InstanceId] = snapshot;
        KnownInstances[instance.InstanceId] = instance;
        SeenTicks[instance.InstanceId] = DateTime.UtcNow.Ticks;
        return snapshot;
    }

    private static void PruneIfNeeded(bool force = false)
    {
        var now = DateTime.UtcNow.Ticks;
        if (!force
            && KnownInstances.Count <= MaxKnownInstances
            && now - Interlocked.Read(ref _lastPruneTicks) < TimeSpan.FromSeconds(30).Ticks)
            return;
        Interlocked.Exchange(ref _lastPruneTicks, now);

        foreach (var pair in KnownInstances)
        {
            if (IsProcessAlive(pair.Value)) continue;
            KnownInstances.TryRemove(pair.Key, out _);
            Snapshots.TryRemove(pair.Key, out _);
            SeenTicks.TryRemove(pair.Key, out _);
        }

        if (KnownInstances.Count <= MaxKnownInstances) return;
        var keep = KnownInstances.Keys
            .OrderByDescending(id => SeenTicks.TryGetValue(id, out var ticks) ? ticks : 0)
            .Take(MaxKnownInstances)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in KnownInstances.Keys.Where(id => !keep.Contains(id)))
        {
            KnownInstances.TryRemove(id, out _);
            Snapshots.TryRemove(id, out _);
            SeenTicks.TryRemove(id, out _);
        }
    }

    /// <summary>测试入口：强制清理已退出/超量的实例缓存。</summary>
    internal static void PruneForTests() => PruneIfNeeded(force: true);

    /// <summary>测试入口：清空静态缓存，避免用例间互相污染。</summary>
    internal static void ClearForTests()
    {
        Snapshots.Clear();
        KnownInstances.Clear();
        SeenTicks.Clear();
        Interlocked.Exchange(ref _lastPruneTicks, 0);
    }

    public static bool TryGetSnapshot(string instanceId, out AgentSnapshot snapshot)
        => Snapshots.TryGetValue(instanceId, out snapshot!);

    public static async Task<AgentNode> ResolveNodeAsync(
        AgentInstance agent, string name, string type, DateTime deadlineUtc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(type))
            throw new AgentException("请提供 name/type，或使用此工具支持的 ui_find 节点定位参数。", AgentOutcome.Rejected);

        // 全局查找必须覆盖所有根（多窗口/Popup），并区分「当前返回页唯一」与「全局唯一」。
        var find = await InvokeUntilAsync<AgentFindResult>(
            agent, AgentProtocol.MethodFind,
            new AgentFindRequest(null, string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
                string.IsNullOrWhiteSpace(type) ? null : type.Trim(), null, 500, 0, null, AllRoots: true),
            deadlineUtc, ct);
        var matches = find.Nodes.Where(n => MatchesNode(n, name, type)).ToList();
        var truncated = find.Truncated || find.Total > find.Nodes.Count;
        if (matches.Count == 0)
        {
            if (truncated)
                throw new AgentException("查找结果被截断且当前页未命中，无法确认不存在；请缩小 name/type 或改用 index。");
            throw new AgentException($"未找到匹配 name={name} type={type} 的控件；请放宽条件。");
        }
        if (matches.Count > 1)
            throw new AgentException(
                $"匹配到 {matches.Count} 个控件（可能跨窗口/Popup）：{string.Join("、", matches.Take(8).Select(n => $"{n.Type} Name={n.Name ?? ""} AutoId={n.AutomationId ?? ""}"))}；请用更精确的 automationId，或先 ui_find 后用 index+frameId。");
        if (truncated)
            throw new AgentException("查找结果被截断，无法确认该控件全局唯一；请用更精确的 automationId，或先 ui_find 后用 index+frameId。");
        return matches[0];
    }

    private static bool MatchesNode(AgentNode node, string name, string type)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            var probe = name.Trim();
            if (!((node.Name?.Contains(probe, StringComparison.OrdinalIgnoreCase) ?? false)
                  || (node.AutomationName?.Contains(probe, StringComparison.OrdinalIgnoreCase) ?? false)
                  || (node.AutomationId?.Contains(probe, StringComparison.OrdinalIgnoreCase) ?? false)
                  || (node.Text?.Contains(probe, StringComparison.OrdinalIgnoreCase) ?? false)))
                return false;
        }
        if (!string.IsNullOrWhiteSpace(type))
        {
            var probe = type.Trim();
            if (!(string.Equals(node.Type, probe, StringComparison.OrdinalIgnoreCase)
                  || string.Equals(node.FullType, probe, StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    /// <summary>为 windowstate 等需要窗口节点的操作取快照；没有快照时才创建。</summary>
    public static async Task<AgentSnapshot> EnsureSnapshotAsync(
        AgentInstance agent, DateTime deadlineUtc, CancellationToken ct)
    {
        if (TryGetSnapshot(agent.InstanceId, out var snapshot)) return snapshot;
        var find = await InvokeUntilAsync<AgentFindResult>(
            agent, AgentProtocol.MethodFind,
            new AgentFindRequest(null, null, null, null, 1, 0, null), deadlineUtc, ct);
        return Store(agent, find, filtered: true);
    }

    public static AgentNode ResolveNode(AgentSnapshot snapshot, int index, string name, string type)
    {
        if (index >= 0)
        {
            if (index >= snapshot.Nodes.Count)
                throw new AgentException($"index {index} 超出该快照的 {snapshot.Nodes.Count} 条结果；请重新 ui_find。");
            return snapshot.Nodes[index];
        }

        if (!snapshot.IsComplete)
            throw new AgentException("该快照未覆盖完整控件树，不能按名称判断全局唯一；请用 index+frameId 或去掉 frameId 按名称实时查找。", AgentOutcome.Rejected);
        var found = snapshot.Nodes.Where(n => MatchesNode(n, name, type)).ToList();
        if (found.Count == 0)
            throw new AgentException($"该快照中没有匹配 name={name} type={type} 的控件；请重新 ui_find 或放宽条件。");
        if (found.Count > 1)
            throw new AgentException(
                $"匹配到 {found.Count} 个控件：{string.Join("、", found.Take(8).Select(n => $"[{IndexOf(snapshot.Nodes, n)}] {n.Type} Name={n.Name ?? ""}"))}；请用 index 精确指定。");
        return found[0];
    }

    public static string DescribeInstances(IReadOnlyList<AgentInstance> instances)
        => instances.Count == 0
            ? AgentDiscovery.UnknownInjection
            : string.Join("\n", instances.Select(i =>
                $"pid={i.Pid} {i.ProcessName} 框架={i.Framework} {i.FrameworkVersion} 标题=「{i.MainWindowTitle ?? "(无)"}」 instance={i.InstanceId}"));

    private static bool IsProcessAlive(AgentInstance instance)
    {
        try
        {
            using var process = Process.GetProcessById(instance.Pid);
            return !process.HasExited
                   && Math.Abs((new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero)
                                - instance.ProcessStartedUtc).TotalSeconds) < 2;
        }
        catch (Exception) { return false; }
    }

    private static int IndexOf(IReadOnlyList<AgentNode> nodes, AgentNode node)
    {
        for (var i = 0; i < nodes.Count; i++)
            if (nodes[i].Id == node.Id) return i;
        return -1;
    }
}

internal sealed record AgentSnapshot(
    string InstanceId,
    int Pid,
    int FrameId,
    int WindowNodeId,
    string? WindowTitle,
    IReadOnlyList<AgentNode> Nodes,
    bool IsComplete = false);
