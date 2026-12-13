using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;

namespace SharpSight.Agent.Core;

/// <summary>
/// Host 侧客户端。按调用建立短连接（应用重启后自然重连），同一 InstanceId 的调用用信号量串行。
/// 总超时覆盖排队、连接、握手、执行和响应读取；客户端超时/断线返回 OutcomeUnknown 或 NotExecuted，
/// 不会自动重试有副作用的操作。
/// </summary>
public static class AgentClient
{
    private const int MaxGates = 512;
    private static readonly ConcurrentDictionary<string, GateHolder> Gates = new(StringComparer.Ordinal);

    internal static int GateCount => Gates.Count;

    public static IReadOnlyList<AgentInstance> Discover(string? directoryOverride = null)
        => AgentDiscovery.Enumerate(directoryOverride);

    public static AgentResolution Resolve(string process, string instance = "", string? directoryOverride = null)
        => AgentDiscovery.Resolve(process, instance, directoryOverride);

    public static Task<T> InvokeAsync<T>(
        AgentInstance instance,
        string method,
        object? parameters,
        int timeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        // 旧入口保持原 clamp 语义：超时窗口从调用起点计算，随后交给共用实现。
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds <= 0 ? 5 : timeoutSeconds, 1, 300));
        return InvokeUntilAsyncCore<T>(instance, method, parameters, DateTime.UtcNow.Add(timeout), timeout, cancellationToken);
    }

    /// <summary>
    /// 按绝对截止调用：CTS 只按剩余时长触发，wire 写同一个 deadlineUtc——
    /// 截止后的尾段时间不再被单次调用占用（无尾段 1 秒延长）。
    /// </summary>
    public static Task<T> InvokeUntilAsync<T>(
        AgentInstance instance,
        string method,
        object? parameters,
        DateTime deadlineUtc,
        CancellationToken cancellationToken = default)
        => InvokeUntilAsyncCore<T>(instance, method, parameters, deadlineUtc, timeoutForMessage: null, cancellationToken);

    private static async Task<T> InvokeUntilAsyncCore<T>(
        AgentInstance instance,
        string method,
        object? parameters,
        DateTime deadlineUtc,
        TimeSpan? timeoutForMessage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var remaining = deadlineUtc - DateTime.UtcNow;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        var timeout = timeoutForMessage ?? remaining;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // CTS 只覆盖剩余时长（上限为 CTS 支持的最大延迟）；wire 截止始终是调用方给的 deadlineUtc。
        timeoutCts.CancelAfter(remaining > MaxCtsDelay ? MaxCtsDelay : remaining);
        GateLease? lease = null;
        var enteredConnection = false;
        try
        {
            try
            {
                // 观察通过自己的管道等待，其他调用仍可驱动同实例的属性变化。
                if (method is not (AgentProtocol.MethodPropertyWatch or AgentProtocol.MethodObjectWatch))
                    lease = await AcquireGateAsync(instance.InstanceId, timeoutCts.Token).ConfigureAwait(false);
                enteredConnection = true;
                return await InvokeCoreAsync<T>(
                    instance, method, parameters, deadlineUtc,
                    timeoutCts.Token, cancellationToken).ConfigureAwait(false);
            }
            catch (AgentCallException) { throw; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new AgentCallException("调用已被调用方取消（请求可能尚未发送或已发送）。", AgentOutcome.Canceled,
                    stage: enteredConnection ? AgentCallStage.Request : AgentCallStage.Connect);
            }
            catch (OperationCanceledException)
            {
                throw new AgentCallException(
                    $"运行时 Agent 在 {timeout.TotalSeconds:0.#}s 内未完成（pid={instance.Pid}，{instance.Framework}）。"
                    + "目标进程可能已被 CLR 调试器暂停、卡死或正在退出；若当前有调试会话停在断点，请先 debug_continue。"
                    + (enteredConnection
                        ? "请求可能已开始执行，结果可能已生效但无法确认（OutcomeUnknown，不会自动重试；请先查询实际状态）。"
                        : "请求未进入 Agent 连接，未执行（NotExecuted）。"),
                    enteredConnection ? AgentOutcome.OutcomeUnknown : AgentOutcome.NotExecuted,
                    stage: enteredConnection ? AgentCallStage.Request : AgentCallStage.Connect);
            }
        }
        finally
        {
            lease?.Dispose();
        }
    }

    /// <summary>CTS 单次触发延迟上限（UInt32.MaxValue-1 毫秒，约 49.7 天）。</summary>
    private static readonly TimeSpan MaxCtsDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private static async Task<T> InvokeCoreAsync<T>(
        AgentInstance instance,
        string method,
        object? parameters,
        DateTime deadlineUtc,
        CancellationToken timeoutToken,
        CancellationToken userToken)
    {
        var sawStarted = false;
        // 一旦开始写请求行，服务端就可能已经接收并执行；此后未收到可信最终响应时必须保守为 OutcomeUnknown。
        var requestPossiblySent = false;
        var requestWritten = false;
        string? requestId = null;
        await using var pipe = new NamedPipeClientStream(
            ".", instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await pipe.ConnectAsync(3000, timeoutToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new AgentCallException(
                $"连接运行时 Agent 失败（pid={instance.Pid}，管道 {instance.PipeName}）。应用可能已退出或 Agent 未启动。",
                AgentOutcome.NotExecuted, stage: AgentCallStage.Connect);
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            throw new AgentCallException("连接阶段已取消。", AgentOutcome.Canceled, stage: AgentCallStage.Connect);
        }
        catch (OperationCanceledException)
        {
            throw new AgentCallException("连接运行时 Agent 超时，未执行请求。", AgentOutcome.NotExecuted,
                stage: AgentCallStage.Connect);
        }
        catch (IOException ex)
        {
            throw new AgentCallException($"连接运行时 Agent 失败（pid={instance.Pid}）：{ex.Message}",
                AgentOutcome.NotExecuted, stage: AgentCallStage.Connect);
        }

        var reader = new BoundedLineReader(pipe);

        async Task WriteLineAsync(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            await pipe.WriteAsync(bytes, timeoutToken).ConfigureAwait(false);
            await pipe.FlushAsync(timeoutToken).ConfigureAwait(false);
        }

        try
        {
            await WriteLineAsync(AgentJson.Serialize(new AgentHello(instance.Token, AgentProtocol.Version))).ConfigureAwait(false);
            var helloLine = await reader.ReadLineAsync(64 * 1024, timeoutToken).ConfigureAwait(false)
                ?? throw new AgentCallException("运行时 Agent 在握手阶段关闭了连接。", AgentOutcome.NotExecuted,
                    stage: AgentCallStage.Handshake);
            var hello = AgentJson.Deserialize<AgentHelloResult>(helloLine);
            if (!hello.Ok)
                throw new AgentCallException(hello.Error ?? "运行时 Agent 拒绝握手。", AgentOutcome.NotExecuted,
                    stage: AgentCallStage.Handshake);
            if (hello.Instance is not { } connected || connected.InstanceId != instance.InstanceId
                || connected.Pid != instance.Pid || connected.ProcessStartedUtc != instance.ProcessStartedUtc)
                throw new AgentCallException("运行时 Agent 握手返回的实例与发现记录不一致；未发送请求。", AgentOutcome.NotExecuted,
                    stage: AgentCallStage.Identity);

            requestId = Guid.NewGuid().ToString("N");
            var request = new AgentWireRequest(
                requestId,
                method,
                parameters is null ? null : AgentJson.ToElement(parameters),
                deadlineUtc.Ticks);
            // 从这一行开始，请求可能已经被服务端读取并执行；后续失败不得再断言「未执行」。
            requestPossiblySent = true;
            await WriteLineAsync(AgentJson.Serialize(request)).ConfigureAwait(false);
            requestWritten = true;

            while (true)
            {
                var responseLine = await reader.ReadLineAsync(AgentProtocol.MaxResponseBytes, timeoutToken).ConfigureAwait(false)
                    ?? throw new AgentCallException(
                        requestPossiblySent || sawStarted
                            ? "运行时 Agent 在请求处理中断开连接；请求可能已执行，结果未知（不会自动重试）。"
                            : "运行时 Agent 在请求发送前断开连接，请求未执行。",
                        requestPossiblySent || sawStarted ? AgentOutcome.OutcomeUnknown : AgentOutcome.NotExecuted,
                        requestId,
                        requestPossiblySent || sawStarted ? AgentCallStage.Request : AgentCallStage.Handshake);

                var response = AgentJson.Deserialize<AgentWireResponse>(responseLine);
                if (response.Id != requestId)
                    throw new AgentCallException("运行时 Agent 响应缺少匹配的请求 Id，无法确认执行结果。", AgentOutcome.OutcomeUnknown, requestId,
                        AgentCallStage.Request);

                if (response.Status == AgentOutcome.Started)
                {
                    sawStarted = true;
                    continue;
                }
                if (!response.Ok)
                {
                    // 服务端明确说 NotExecuted 才可信；Started 之后的 Expired/Canceled 不足以证明未执行。
                    if (sawStarted && response.Status is AgentOutcome.Expired or AgentOutcome.Canceled)
                        throw new AgentCallException(
                            (response.Error ?? "请求已开始执行后取消/超时。")
                            + " 请求已开始执行，结果可能已生效但无法确认（OutcomeUnknown，不会自动重试；请先查询实际状态）。",
                            AgentOutcome.OutcomeUnknown, requestId, AgentCallStage.Request);
                    throw new AgentCallException(response.Error ?? "运行时 Agent 返回失败。", response.Status, requestId,
                        AgentCallStage.Request);
                }
                if (response.Result is not { } result)
                    throw new AgentCallException("运行时 Agent 返回了空结果，无法确认执行结果。", AgentOutcome.OutcomeUnknown, requestId,
                        AgentCallStage.Request);
                return AgentJson.FromElement<T>(result);
            }
        }
        catch (AgentCallException ex) when (ex.RequestId is null && requestId is not null)
        {
            throw new AgentCallException(ex.Message, ex.Outcome, requestId, ex.Stage);
        }
        catch (AgentCallException) { throw; }
        catch (AgentException ex)
        {
            // 本地解析/序列化失败：请求可能已发出，不能再断言未执行。
            var unknown = requestPossiblySent || sawStarted;
            throw new AgentCallException(ex.Message, unknown ? AgentOutcome.OutcomeUnknown : ex.Outcome, requestId,
                unknown ? AgentCallStage.Request : AgentCallStage.Handshake);
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            var unknown = requestPossiblySent || sawStarted;
            var acknowledged = requestWritten && method is (AgentProtocol.MethodPropertyWatch or AgentProtocol.MethodObjectWatch)
                && await TryConfirmCancellationAsync(pipe, reader, requestId!).ConfigureAwait(false);
            throw new AgentCallException(
                acknowledged
                    ? "调用已取消；Agent 已确认收到取消。实际退订可能仍在进行，结果未知。"
                    : unknown
                    ? "调用已取消；请求已开始发送/执行，结果未知（不会自动重试；请先查询实际状态）。"
                    : "调用已取消，请求未发送，未执行。",
                unknown ? AgentOutcome.OutcomeUnknown : AgentOutcome.Canceled, requestId,
                unknown ? AgentCallStage.Request : AgentCallStage.Handshake);
        }
        catch (OperationCanceledException)
        {
            var unknown = requestPossiblySent || sawStarted;
            throw new AgentCallException(
                unknown
                    ? "等待结果超时；请求已开始发送/执行，结果未知（不会自动重试；请先查询实际状态）。"
                    : "请求在发送前超时，未执行。",
                unknown ? AgentOutcome.OutcomeUnknown : AgentOutcome.NotExecuted, requestId,
                unknown ? AgentCallStage.Request : AgentCallStage.Handshake);
        }
        catch (IOException)
        {
            var unknown = requestPossiblySent || sawStarted;
            throw new AgentCallException(
                unknown
                    ? "与运行时 Agent 的连接中断；请求可能已执行，结果未知（不会自动重试）。"
                    : "与运行时 Agent 的连接在请求发送前中断，请求未执行。",
                unknown ? AgentOutcome.OutcomeUnknown : AgentOutcome.NotExecuted, requestId,
                unknown ? AgentCallStage.Request : AgentCallStage.Handshake);
        }
        catch (Exception ex) when (ex is not AgentException)
        {
            var unknown = requestPossiblySent || sawStarted;
            throw new AgentCallException(
                $"运行时 Agent 响应无法解析：{ex.GetType().Name}: {ex.Message}",
                unknown ? AgentOutcome.OutcomeUnknown : AgentOutcome.Failed,
                requestId,
                unknown ? AgentCallStage.Request : AgentCallStage.Handshake);
        }
    }

    private static async Task<bool> TryConfirmCancellationAsync(Stream pipe, BoundedLineReader reader, string requestId)
    {
        // 取消通知走独立预算，即使 UI 线程或连接 worker 正在等待，reader 仍能确认收到。
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var id = Guid.NewGuid().ToString("N");
        var request = new AgentWireRequest(id, AgentProtocol.MethodCancel,
            AgentJson.ToElement(new AgentCancelRequest(requestId)), 0);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(AgentJson.Serialize(request) + "\n");
            await pipe.WriteAsync(bytes, budget.Token).ConfigureAwait(false);
            while (await reader.ReadLineAsync(AgentProtocol.MaxResponseBytes, budget.Token).ConfigureAwait(false) is { } line)
            {
                var response = AgentJson.Deserialize<AgentWireResponse>(line);
                if (response.Id == id) return response.Ok && response.Status == AgentOutcome.Completed;
                if (response.Id != requestId) return false;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or AgentException or System.Text.Json.JsonException)
        {
            // 管道关闭后服务端仍可通过断开回收请求，客户端没有确认凭据。
        }
        return false;
    }

    private static async Task<GateLease> AcquireGateAsync(string instanceId, CancellationToken token)
    {
        PruneGatesIfNeeded();
        while (true)
        {
            var holder = Gates.GetOrAdd(instanceId, static _ => new GateHolder());
            Interlocked.Increment(ref holder.RefCount);
            if (Volatile.Read(ref holder.Removed) != 0)
            {
                ReleaseRef(holder);
                continue;
            }
            try
            {
                await holder.Gate.WaitAsync(token).ConfigureAwait(false);
            }
            catch
            {
                ReleaseRef(holder);
                throw;
            }
            return new GateLease(instanceId, holder);
        }
    }

    private static void ReleaseRef(GateHolder holder)
    {
        if (Interlocked.Decrement(ref holder.RefCount) == 0)
            Interlocked.Exchange(ref holder.LastUsedTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>只在无持有者/无等待者时移除，避免删除正在串行化的信号量。</summary>
    private static void PruneGatesIfNeeded()
    {
        if (Gates.Count <= MaxGates) return;
        foreach (var pair in Gates)
        {
            var holder = pair.Value;
            if (Volatile.Read(ref holder.RefCount) != 0 || holder.Gate.CurrentCount != 1) continue;
            if (Interlocked.CompareExchange(ref holder.Removed, 1, 0) != 0) continue;
            if (Volatile.Read(ref holder.RefCount) == 0 && holder.Gate.CurrentCount == 1)
                Gates.TryRemove(pair);
            else
                Interlocked.Exchange(ref holder.Removed, 0);
        }
    }

    private sealed class GateHolder
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int RefCount;
        public int Removed;
        public long LastUsedTicks = DateTime.UtcNow.Ticks;
    }

    private readonly struct GateLease : IDisposable
    {
        private readonly string _instanceId;
        private readonly GateHolder _holder;

        public GateLease(string instanceId, GateHolder holder)
        {
            _instanceId = instanceId;
            _holder = holder;
        }

        public void Dispose()
        {
            _holder.Gate.Release();
            ReleaseRef(_holder);
            if (Volatile.Read(ref _holder.RefCount) != 0 || _holder.Gate.CurrentCount != 1) return;
            if (Interlocked.CompareExchange(ref _holder.Removed, 1, 0) != 0) return;
            if (Volatile.Read(ref _holder.RefCount) == 0 && _holder.Gate.CurrentCount == 1)
            {
                if (!Gates.TryRemove(new KeyValuePair<string, GateHolder>(_instanceId, _holder)))
                    Interlocked.Exchange(ref _holder.Removed, 0);
            }
            else
            {
                Interlocked.Exchange(ref _holder.Removed, 0);
            }
        }
    }
}
