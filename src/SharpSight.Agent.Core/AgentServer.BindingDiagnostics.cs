using System.Runtime.CompilerServices;

namespace SharpSight.Agent.Core;

public sealed partial class AgentServer
{
    private const int MaxPropertyWatches = 4;

    // 槽键域：node = 控件节点上的观察（绑定属性/DataContext），object = 对象引用观察。
    // 名额对整个作用域跨域合计计数，域只用于键空间区分与提示措辞。
    private const string SlotDomainNode = "node";
    private const string SlotDomainObject = "object";
    // 引用与 kind 的分隔段：kind 是键尾段且不含该字符，(引用, kind) 拆分唯一，不会与其他键碰撞。
    private const string SlotKeySeparator = "|";

    // 单次退订等待预算：同键重试与观察收尾共用，避免连接 worker 在停滞的 Dispatcher 上挂过久。
    private static readonly TimeSpan CleanupWaitWindow = TimeSpan.FromSeconds(1);

    // 名额表按 ObservationScope（同一框架 Dispatcher）在代次间共享：value 为 null 表示观察进行中或
    // 退订投递中；非 null 是退订失败保留的清理所有权。槽键带代次以区分不同代次注册表里的同名节点；
    // 限额对整个作用域计数——同一 Dispatcher 上循环 Stop→Start 不得累积真实订阅。
    private static readonly ConditionalWeakTable<object, Dictionary<SlotKey, HeldCleanup?>> ScopeTables = new();
    private readonly object _scopeGate = new();
    private Dictionary<SlotKey, HeldCleanup?>? _propertyWatches;

    private Dictionary<SlotKey, HeldCleanup?> PropertyWatches
    {
        get
        {
            if (_propertyWatches is not null) return _propertyWatches;
            lock (_scopeGate)
                return _propertyWatches ??= ScopeTables.GetValue(_target.ObservationScope, static _ => []);
        }
    }

    private AgentBindingDiagnosticResult InspectBinding(AgentBindingRequest request)
    {
        ValidateBindingTarget(request.NodeId, request.Property);
        if (request.DataContextPath is { Length: > AgentProtocol.MaxDiagnosticPathChars })
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"dataContextPath 最多支持 {AgentProtocol.MaxDiagnosticPathChars} 个字符。");
        return _target.InspectBinding(request);
    }

    private AgentBindingUpdateResult UpdateBinding(AgentBindingUpdateRequest request)
    {
        ValidateBindingTarget(request.NodeId, request.Property);
        if (request.Direction is not ("source" or "target"))
            throw new AgentOperationException(AgentOutcome.Rejected, "direction 必须明确为 source 或 target。");
        var result = _target.UpdateBinding(request);
        return result;
    }

    private static void ValidateBindingTarget(int nodeId, string property)
    {
        if (nodeId <= 0 || string.IsNullOrWhiteSpace(property) || property.Length > AgentProtocol.MaxDiagnosticPropertyChars)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"必须提供有效节点及长度不超过 {AgentProtocol.MaxDiagnosticPropertyChars} 的属性名。");
    }

    private async Task<(object? Result, AgentOutcome Status)> WatchPropertyAsync(
        AgentPropertyWatchRequest request, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        ValidateBindingTarget(request.NodeId, request.Property);
        if (request.DurationMilliseconds is < AgentProtocol.MinPropertyWatchMilliseconds or > AgentProtocol.MaxPropertyWatchMilliseconds)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"观察时长必须在 {AgentProtocol.MinPropertyWatchMilliseconds}–{AgentProtocol.MaxPropertyWatchMilliseconds} 毫秒内。");

        var key = new SlotKey(_instanceId, SlotDomainNode, request.NodeId, request.Property);
        var (observation, reason, cleanup) = await RunObservationAsync(key, request.DurationMilliseconds,
            (state, ct) => BeginObservation(_ => _target.StartPropertyWatch(request), key, state, ct),
            deadlineUtc, cancellationToken).ConfigureAwait(false);
        return (observation.Result(reason) with { Cleanup = cleanup }, AgentOutcome.Completed);
    }

    /// <summary>
    /// Phase 01 观察生命周期的共享骨架：占名额 → UI 线程建立订阅 → 按时长/截止等待 → 收尾退订。
    /// 建立方式由调用方注入（绑定属性 / DataContext / 业务对象订阅），名额、截止与清理所有权语义一致。
    /// </summary>
    private async Task<(AgentPropertyObservation Observation, string Reason, string Cleanup)> RunObservationAsync(
        SlotKey key,
        int durationMilliseconds,
        Func<ObservationStart, CancellationToken, AgentPropertyObservation> establish,
        DateTime deadlineUtc,
        CancellationToken cancellationToken)
    {
        await ClaimPropertyWatchAsync(key, deadlineUtc, cancellationToken).ConfigureAwait(false);
        var state = new ObservationStart();
        AgentPropertyObservation observation;
        string reason;
        string cleanup;
        try
        {
            observation = await _target.RunOnUiAsync(
                () => establish(state, cancellationToken), deadlineUtc, cancellationToken).ConfigureAwait(false);
            var duration = TimeSpan.FromMilliseconds(durationMilliseconds);
            var left = deadlineUtc - DateTime.UtcNow;
            var time = left < duration ? (left > TimeSpan.Zero ? left : TimeSpan.Zero) : duration;
            var elapsed = Task.Delay(time, cancellationToken);
            if (await Task.WhenAny(observation.Completion, elapsed).ConfigureAwait(false) == elapsed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                observation.End(left < duration ? "Deadline" : "Elapsed");
            }
            reason = await observation.Completion.ConfigureAwait(false);
        }
        finally
        {
            cleanup = await FinishObservationAsync(key, state).ConfigureAwait(false);
        }
        return (observation, reason, cleanup);
    }

    private AgentPropertyObservation BeginObservation(Func<ObservationStart, AgentPropertyObservation> starter,
        SlotKey key, ObservationStart state, CancellationToken cancellationToken)
    {
        lock (state)
        {
            if (state.Abandoned)
                throw new AgentOperationException(AgentOutcome.NotExecuted, "观察请求已结束，未建立订阅。");
            state.Starting = true;
        }

        AgentPropertyObservation? observation = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            observation = starter(state);
            return observation;
        }
        finally
        {
            bool abandoned;
            lock (state)
            {
                abandoned = state.Abandoned;
                state.Starting = false;
                // 建立失败但所有权未知时，starter 已把观察交接进 state（退订责任不得随异常丢弃）。
                state.Observation ??= observation;
                observation = state.Observation;
            }
            if (abandoned)
            {
                observation?.End("Canceled");
                // 收尾发生在 UI 线程：退订确认才归还名额，失败则保留所有权交给重试。
                if (observation is null || observation.Release())
                    ReleaseSlot(state, key);
                else
                    HoldObservation(state, key, observation);
            }
        }
    }

    private async Task<string> FinishObservationAsync(SlotKey key, ObservationStart state)
    {
        AgentPropertyObservation? observation;
        lock (state)
        {
            state.Abandoned = true;
            if (state.Starting) return "PendingDispatcher";
            observation = state.Observation;
        }
        if (observation is null)
        {
            ReleaseSlot(state, key);
            return "NoSubscription";
        }
        observation.End("Canceled");
        // 请求的取消令牌已失效，退订仍须投递到 UI 线程。
        var release = ReleaseObservationAsync(key, state, observation);
        // 明确保留名额直至退订，避免 Dispatcher 暂停期间累积无界的订阅和释放任务。
        if (await Task.WhenAny(release, Task.Delay(CleanupWaitWindow)).ConfigureAwait(false) != release)
            return "PendingDispatcher";
        return await release.ConfigureAwait(false) == ReleaseStatus.Confirmed
            ? "Removed"
            // DispatcherGone 与 Failed 都未执行退订动作，如实回报失败；前者名额已安全归还。
            : "CleanupFailed";
    }

    /// <summary>
    /// 占用一个观察名额（对整个共享作用域计数）。同代同键若保留着退订失败的清理所有权，
    /// 由本请求作为唯一重试者完成它——等待受请求取消约束，清理任务本身始终持有单飞与释放责任；
    /// 确认后名额被移除、本请求在表锁内重新占位，其余同键请求在此之前一律拒绝。
    /// </summary>
    private async Task ClaimPropertyWatchAsync(SlotKey key, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        HeldCleanup? held = null;
        var occupied = false;
        lock (PropertyWatches)
        {
            if (PropertyWatches.TryGetValue(key, out var entry))
            {
                if (entry is null) occupied = true;
                else held = entry;
            }
        }

        try
        {
            if (held is not null)
            {
                // 等待同时受请求取消与绝对截止约束（直接 IPC 客户端可能保持连接不断开）：
                // 上限取剩余截止与一个清理等待窗口（与观察收尾同预算）的较小者；超时放弃等待，
                // 后台单飞退订继续在途，回报明确可重试。
                var remaining = deadlineUtc - DateTime.UtcNow;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                var wait = remaining < CleanupWaitWindow ? remaining : CleanupWaitWindow;
                bool confirmed;
                try
                {
                    confirmed = await RetryHeldAsync(key, held).WaitAsync(wait, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw new AgentOperationException(AgentOutcome.Rejected,
                        $"该{DescribeSlot(key)}的退订重试未在等待窗口内完成，后台退订仍在进行，请稍后重试。");
                }
                if (!confirmed)
                    throw new AgentOperationException(AgentOutcome.Rejected,
                        $"该{DescribeSlot(key)}的上一次退订尚未完成，请稍后重试。");
            }
            else if (occupied)
            {
                throw new AgentOperationException(AgentOutcome.Rejected,
                    $"该{DescribeSlot(key)}已有观察请求，或观察数已达上限。");
            }

            lock (PropertyWatches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DateTime.UtcNow >= deadlineUtc)
                    throw new AgentOperationException(AgentOutcome.Expired, "观察请求已超过截止时间，未建立订阅。");
                // 重试确认到重新占位之间并发者可能已抢先：公平拒绝，名额计数不被绕过。
                if (PropertyWatches.TryGetValue(key, out _))
                    throw new AgentOperationException(AgentOutcome.Rejected,
                        $"该{DescribeSlot(key)}已有观察请求，或观察数已达上限。");
                if (PropertyWatches.Count >= MaxPropertyWatches)
                    throw new AgentOperationException(AgentOutcome.Rejected,
                        $"该{DescribeSlot(key)}已有观察请求，或观察数已达上限。");
                PropertyWatches[key] = null;
            }
        }
        finally
        {
            // 排除本键：同键保留只由等待它的请求处理；其余（含同代其他键）各启动一次单飞重试——
            // 四个键占满后条件恢复，新键请求靠这条排水解锁，被拒请求同样触发。
            KickPendingCleanups(key);
        }
    }

    /// <summary>对保留的待清理所有权做一次单飞重试；确认后移除名额（同键请求随后在表锁内重新占位）。
    /// 投递走所有权登记时的适配层：同作用域共享同一 Dispatcher，代次停机后仍能安全投递退订。</summary>
    private async Task<bool> RetryHeldAsync(SlotKey key, HeldCleanup held)
    {
        lock (PropertyWatches)
        {
            // 快照可能已陈旧（其他任务已确认并移除该 held）：在共享表锁内核验槽位仍指向该所有权，
            // 并同时取得单飞标志——待清理投递始终受当前槽约束，不追加重复的 UI 动作。
            if (!PropertyWatches.TryGetValue(key, out var entry) || !ReferenceEquals(entry, held))
                return true;
            if (Interlocked.Exchange(ref held.RetryOwner, 1) != 0) return false;
        }
        try
        {
            var status = await DispatchReleaseAsync(held.Owner, held.Observation).ConfigureAwait(false);
            if (status is not (ReleaseStatus.Confirmed or ReleaseStatus.DispatcherGone)) return false;
            lock (PropertyWatches)
            {
                // 名额可能已被停机收尾或后续 Hold 接管：只移除仍指向本所有权的条目。
                if (PropertyWatches.TryGetValue(key, out var entry) && ReferenceEquals(entry, held))
                    PropertyWatches.Remove(key);
                return true;
            }
        }
        finally
        {
            Volatile.Write(ref held.RetryOwner, 0);
        }
    }

    /// <summary>为除本请求正在处理的键之外的保留项各启动一次有限重试（含同代其他键）；
    /// 只挑当前仍持有槽位的条目，每槽单飞，任务数受名额上限约束。</summary>
    private void KickPendingCleanups(SlotKey excludeKey)
    {
        List<(SlotKey Key, HeldCleanup Held)>? pending = null;
        lock (PropertyWatches)
        {
            foreach (var pair in PropertyWatches)
            {
                if (pair.Value is not { } held || pair.Key == excludeKey) continue;
                if (Volatile.Read(ref held.RetryOwner) != 0) continue;
                (pending ??= []).Add((pair.Key, held));
            }
        }
        if (pending is null) return;
        foreach (var (key, held) in pending)
            _ = RetryHeldAsync(key, held);
    }

    /// <summary>
    /// 停机主动处理本代次保留的待清理所有权：每槽一次单飞重试，有界等待不拖住停机；
    /// 框架已终结时投递只会被中止并按放弃归还名额。Dispatcher 长阻塞时任务继续（单飞约束），
    /// 之后由其他代次的请求有限重试。
    /// </summary>
    private async Task ReleaseHeldPropertyWatchesAsync()
    {
        var table = _propertyWatches;
        if (table is null) return;
        List<(SlotKey Key, HeldCleanup Held)>? pending = null;
        lock (table)
        {
            foreach (var pair in table)
                if (pair.Value is { } held && pair.Key.Generation == _instanceId)
                    (pending ??= []).Add((pair.Key, held));
        }
        if (pending is null || pending.Count == 0) return;
        var tasks = pending.Select(item => RetryHeldAsync(item.Key, item.Held)).ToList();
        await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
    }

    private async Task<ReleaseStatus> ReleaseObservationAsync(SlotKey key, ObservationStart state, AgentPropertyObservation observation)
    {
        var status = await DispatchReleaseAsync(_target, observation).ConfigureAwait(false);
        if (status is ReleaseStatus.Confirmed or ReleaseStatus.DispatcherGone)
            ReleaseSlot(state, key);
        else
            HoldObservation(state, key, observation);
        return status;
    }

    /// <summary>
    /// 把退订投递到 UI 线程。默认令牌与无限截止下，取消只可能来自投递被中止；
    /// 只有拿到框架 Dispatcher 已进入终结的公开证据才按安全释放处理，否则视为
    /// 单次投递被外部取消而 Dispatcher 仍活，按失败保留名额与清理所有权。
    /// </summary>
    private async Task<ReleaseStatus> DispatchReleaseAsync(IAgentTarget target, AgentPropertyObservation observation)
    {
        try
        {
            if (await target.RunOnUiAsync(observation.Release, DateTime.MaxValue, default).ConfigureAwait(false))
                return ReleaseStatus.Confirmed;
            Log("property observation cleanup: " + (observation.CleanupFailureName ?? "Failed"));
            return ReleaseStatus.Failed;
        }
        catch (OperationCanceledException)
        {
            if (target.UiDispatcherShuttingDown)
            {
                Log("property observation cleanup: DispatcherGone");
                return ReleaseStatus.DispatcherGone;
            }
            Log("property observation cleanup: CanceledButDispatcherAlive");
            return ReleaseStatus.Failed;
        }
        catch (Exception ex)
        {
            Log("property observation cleanup: " + ex.GetType().Name);
            return ReleaseStatus.Failed;
        }
    }

    private void ReleaseSlot(ObservationStart state, SlotKey key)
    {
        lock (state)
        {
            if (state.Resolved) return;
            state.Resolved = true;
        }
        lock (PropertyWatches) PropertyWatches.Remove(key);
    }

    private void HoldObservation(ObservationStart state, SlotKey key, AgentPropertyObservation observation)
    {
        lock (state)
        {
            if (state.Resolved) return;
            state.Resolved = true;
        }
        HeldCleanup held;
        lock (PropertyWatches)
        {
            // 名额仍在本尝试名下才登记所有权；缺席时不复活，避免误占已归还的名额。
            if (!PropertyWatches.ContainsKey(key)) return;
            held = new HeldCleanup(observation, _target);
            PropertyWatches[key] = held;
        }
        // 停机扫描之后才登记的晚到保留（在途/迟于扫描的 Release 失败）：先写槽、后读停止位，
        // 保证扫描与该检查至少有一方接住它；此处补一次单飞停机重试，失败留给下代请求的有限重试。
        if (Volatile.Read(ref _disposed) != 0)
            _ = RetryHeldAsync(key, held);
    }

    /// <summary>当前代次占用的观察名额数（含退订失败保留项）；测试用它确定性等待名额归还。</summary>
    internal int PropertyWatchSlotCount
    {
        get
        {
            var table = _propertyWatches;
            if (table is null) return 0;
            lock (table)
            {
                var count = 0;
                foreach (var slotKey in table.Keys)
                    if (slotKey.Generation == _instanceId) count++;
                return count;
            }
        }
    }

    /// <summary>共享作用域（同一 Dispatcher 全部代次）占用的名额总数；测试用它断言跨代次预算。</summary>
    internal int SharedPropertyWatchSlotCount
    {
        get
        {
            var table = _propertyWatches;
            if (table is null) return 0;
            lock (table) return table.Count;
        }
    }

    private enum ReleaseStatus
    {
        /// <summary>退订已确认执行。</summary>
        Confirmed,
        /// <summary>框架 Dispatcher 已终结，投递被中止；订阅不会再触发。</summary>
        DispatcherGone,
        /// <summary>退订执行失败，所有权保留待重试。</summary>
        Failed,
    }

    private readonly record struct SlotKey(string Generation, string Domain, int NodeId, string Key);

    /// <summary>槽位提示语：object 域报「对象」，node 域空键报「节点」，否则报「属性」。</summary>
    private static string DescribeSlot(SlotKey key)
        => key.Domain == SlotDomainObject ? "对象" : key.Key.Length == 0 ? "节点" : "属性";

    /// <summary>退订失败后保留的槽位所有权；<see cref="RetryOwner"/> 保证同一时刻只有一个重试投递。</summary>
    private sealed class HeldCleanup(AgentPropertyObservation observation, IAgentTarget owner)
    {
        public AgentPropertyObservation Observation { get; } = observation;
        public IAgentTarget Owner { get; } = owner;
        public int RetryOwner;
    }

    private sealed class ObservationStart
    {
        public bool Abandoned;
        public bool Starting;
        public bool Resolved;
        public AgentPropertyObservation? Observation;
    }
}
