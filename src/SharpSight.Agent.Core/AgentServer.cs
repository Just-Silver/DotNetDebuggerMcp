using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace SharpSight.Agent.Core;

/// <summary>
/// 目标进程内的命名管道服务端。每个连接有独立 reader/worker：
/// reader 负责有界读取、取消消息和断线检测；worker 串行执行目标 UI 操作。
/// 请求带绝对截止时间；worker 在出队和真正执行前都会重新检查，避免 CLR 暂停恢复后执行过期请求。
/// </summary>
public sealed partial class AgentServer : IAsyncDisposable
{
    private readonly IAgentTarget _target;
    private readonly AgentServerOptions _options;
    private readonly string _pipeName;
    private readonly string _token;
    private readonly string _instanceId;
    private readonly DefaultPipeOwnership? _defaultPipeOwnership;
    private readonly object _stateGate = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<long, Task> _connections = new();
    private readonly Task _acceptLoop;
    private AgentInstance _instance;
    private long _connectionId;
    private int _disposed;

    private AgentServer(
        IAgentTarget target,
        AgentServerOptions options,
        string pipeName,
        string token,
        string instanceId,
        AgentInstance instance,
        DefaultPipeOwnership? defaultPipeOwnership)
    {
        _target = target;
        _options = options;
        _pipeName = pipeName;
        _token = token;
        _instanceId = instanceId;
        _instance = instance;
        _defaultPipeOwnership = defaultPipeOwnership;
        ObjectRegistry = new(instanceId);
        _commandTickets = new(instanceId);
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_stopping.Token));
    }

    public AgentInstance Instance => _instance;

    /// <summary>
    /// 异步启动：在调用线程同步捕获框架能力与标题，随后异步等待监听、发布发现记录。
    /// 失败、取消或超时都会释放本次启动占用的管道与发现文件。
    /// </summary>
    public static async Task<AgentServer> StartAsync(
        IAgentTarget target,
        AgentServerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        options ??= new AgentServerOptions();
        cancellationToken.ThrowIfCancellationRequested();

        // 框架适配层要求这些状态在 UI/调用线程同步读取，不能在 await 之后访问。
        var capabilities = target.Capabilities;
        var mainWindowTitle = target.MainWindowTitle;

        var useDefaultPipe = string.IsNullOrWhiteSpace(options.PipeName);
        var pipeName = useDefaultPipe
            ? AgentProtocol.PipePrefix + Environment.ProcessId
            : options.PipeName!;
        var pipeOwnership = useDefaultPipe ? ClaimDefaultPipe(pipeName, options) : null;
        var token = AgentDiscovery.NewToken();
        var instanceId = AgentDiscovery.NewInstanceId();
        var instance = AgentDiscovery.CreateInstance(
            instanceId, pipeName, token, capabilities, mainWindowTitle);

        AgentServer server;
        try
        {
            server = new AgentServer(
                target, options, pipeName, token, instanceId, instance, pipeOwnership);
        }
        catch (Exception)
        {
            pipeOwnership?.Dispose();
            throw;
        }
        var stage = "命名管道";
        try
        {
            // 发现文件必须在管道真正可连接后写入；否则 host 可能拿到一个尚未 listen 的实例。
            await server.WaitUntilListeningAsync(options, cancellationToken).ConfigureAwait(false);
            stage = "发现文件";
            await AgentDiscovery.WriteAsync(instance, options.DiscoveryDirectory, cancellationToken)
                .ConfigureAwait(false);

            server.Log($"started pid={instance.Pid} instance={instanceId} pipe={pipeName} framework={instance.Framework}");
            return server;
        }
        catch (OperationCanceledException)
        {
            await DisposeQuietlyAsync(server).ConfigureAwait(false);
            throw;
        }
        catch (AgentException)
        {
            await DisposeQuietlyAsync(server).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await DisposeQuietlyAsync(server).ConfigureAwait(false);
            throw new AgentException($"Agent {stage}启动失败：{ex.Message}", AgentOutcome.Failed);
        }
    }

    private async Task WaitUntilListeningAsync(AgentServerOptions options, CancellationToken cancellationToken)
    {
        var timeout = options.StartupTimeout <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(AgentProtocol.HandshakeTimeoutMs)
            : options.StartupTimeout;
        try
        {
            await _ready.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new AgentException(
                $"Agent 命名管道未能在超时（{timeout.TotalMilliseconds:0.#} ms）内就绪。",
                AgentOutcome.Failed);
        }
    }

    private static async Task DisposeQuietlyAsync(AgentServer server)
    {
        try { await server.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { }
    }

    /// <summary>
    /// 默认管道按 PID 命名，同一进程内不可并行；所有 ALC 的 Core 副本共享 AppDomain 数据槽，
    /// 因此先占位者独占，后来者必须明确失败而不是再起一个同名管道服务端。
    /// </summary>
    private static DefaultPipeOwnership ClaimDefaultPipe(string pipeName, AgentServerOptions options)
    {
        if (DefaultPipeOwnership.TryAcquire() is { } ownership) return ownership;
        try { options.Log?.Invoke($"[sharpsight-agent] default pipe busy: {pipeName}"); }
        catch (Exception) { }
        throw new AgentException(
            $"本进程已有运行时 Agent 占用默认管道「{pipeName}」（可能来自另一框架入口或另一 AssemblyLoadContext）；"
            + "同一进程只允许一个默认 Agent。若确需并行启动多个实例（测试），请显式设置 AgentServerOptions.PipeName。",
            AgentOutcome.Failed);
    }

    /// <summary>主窗口创建/标题变化后由框架适配层调用，刷新发现文件（不重启管道）。</summary>
    public void RefreshMainWindowTitle(string? title)
    {
        string? log = null;
        // 与 DisposeAsync 的删除共用同一把锁：先判 disposed 再写盘的窗口会复活已删除的发现文件。
        lock (_stateGate)
        {
            if (_disposed != 0)
            {
                log = "refresh title ignored: server disposed";
            }
            else
            {
                try
                {
                    _instance = _instance with { MainWindowTitle = title };
                    AgentDiscovery.Write(_instance, _options.DiscoveryDirectory);
                }
                catch (Exception ex)
                {
                    log = "refresh title failed: " + ex.Message;
                }
            }
        }
        if (log is not null) Log(log);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateGate)
        {
            if (_disposed != 0) return;
            _disposed = 1;
        }
        try
        {
            TryCancel(_stopping);
            StopBindingErrorCollection();
            StopRuntimeLogCollection();
            _commandTickets.Close();
            ObjectRegistry.Close();
            await ReleaseHeldPropertyWatchesAsync().ConfigureAwait(false);
            _ready.TrySetCanceled();
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("accept loop shutdown: " + ex.Message); }

            var connections = _connections.Values.ToArray();
            if (connections.Length > 0)
            {
                try { await Task.WhenAll(connections).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (Exception) { /* 连接任务可能因停止 token 正常取消 */ }
            }

            lock (_stateGate)
            {
                // 只删除本实例独占的发现文件，避免 PID 复用/重复启停误删新 Agent。
                AgentDiscovery.Delete(_instance, _options.DiscoveryDirectory);
            }
        }
        finally
        {
            _stopping.Dispose();
            // 管道与发现文件都收尾后才让出默认管道，避免后来者与仍在退出的旧服务端重叠。
            _defaultPipeOwnership?.Dispose();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken stopping)
    {
        var listening = false;
        while (!stopping.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 8,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                if (!listening)
                {
                    listening = true;
                    _ready.TrySetResult();
                }

                await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                var task = HandleConnectionAsync(pipe, stopping);
                var id = Interlocked.Increment(ref _connectionId);
                _connections[id] = task;
                _ = task.ContinueWith(
                    completedTask => _connections.TryRemove(id, out var _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                pipe = null; // 连接任务接管所有权
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                if (!listening) _ready.TrySetCanceled(stopping);
                pipe?.Dispose();
                return;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                if (!listening)
                {
                    // 首个监听实例创建失败（如真实管道冲突）就是启动失败，不再无限重试。
                    _ready.TrySetException(new AgentException(
                        $"Agent 命名管道「{_pipeName}」启动失败：{ex.GetType().Name}: {ex.Message}",
                        AgentOutcome.Failed));
                    Log("listen failed: " + ex.GetType().Name + ": " + ex.Message);
                    return;
                }

                Log("accept failed: " + ex.GetType().Name + ": " + ex.Message);
                try { await Task.Delay(100, stopping).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken stopping)
    {
        using var _ = pipe;
        try
        {
            var reader = new BoundedLineReader(pipe);
            if (!await AuthenticateAsync(reader, pipe, stopping).ConfigureAwait(false)) return;
            await ProcessSessionAsync(reader, pipe, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log("connection ended: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>握手使用独立超时，且不读取任何 UI 线程状态（窗口标题由适配层异步刷新）。</summary>
    private async Task<bool> AuthenticateAsync(
        BoundedLineReader reader, Stream pipe, CancellationToken stopping)
    {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        handshakeCts.CancelAfter(AgentProtocol.HandshakeTimeoutMs);
        var helloLine = await reader.ReadLineAsync(64 * 1024, handshakeCts.Token).ConfigureAwait(false);
        if (helloLine is null) return false;

        AgentHello hello;
        try
        {
            hello = AgentJson.Deserialize<AgentHello>(helloLine);
        }
        catch (Exception)
        {
            await WriteResponseAsync(pipe, new AgentWireResponse(
                null, false, AgentOutcome.Rejected, null, "握手消息格式无效。"), handshakeCts.Token).ConfigureAwait(false);
            return false;
        }

        if (!TokenMatches(hello.Token))
        {
            Log("rejected client: token mismatch");
            await WriteResponseAsync(pipe, new AgentWireResponse(
                null, false, AgentOutcome.Rejected, null, "token 校验失败。"), handshakeCts.Token).ConfigureAwait(false);
            return false;
        }
        if (hello.ProtocolVersion != AgentProtocol.Version)
        {
            await WriteResponseAsync(pipe, new AgentWireResponse(
                null, false, AgentOutcome.Rejected, null,
                $"协议版本不匹配：客户端 {hello.ProtocolVersion}，Agent {AgentProtocol.Version}。请同步升级 SharpSight.Agent 与 DotNetDebuggerMcp。"),
                handshakeCts.Token).ConfigureAwait(false);
            return false;
        }

        var helloResult = new AgentHelloResult(true, null, _instance);
        await WriteObjectAsync(pipe, helloResult, null, handshakeCts.Token).ConfigureAwait(false);
        return true;
    }

    private async Task ProcessSessionAsync(
        BoundedLineReader reader, Stream pipe, CancellationToken stopping)
    {
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var channel = Channel.CreateBounded<AgentPendingRequest>(new BoundedChannelOptions(
            Math.Clamp(_options.MaxPendingRequests, 1, 4096))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
        var live = new ConcurrentDictionary<string, PendingRequest>(StringComparer.Ordinal);
        var completed = new CompletedRequestLedger(
            Math.Clamp(_options.MaxRememberedRequestIds, 1, 65536));
        var writeLock = new SemaphoreSlim(1, 1);
        var activity = new ActivityClock();

        var readerTask = ReaderLoopAsync(reader, pipe, channel, live, completed, sessionCts, writeLock, activity);
        var workerTask = WorkerLoopAsync(pipe, channel, live, completed, sessionCts, writeLock, activity);
        var idleTask = IdleWatchdogAsync(live, sessionCts, activity);
        try
        {
            await Task.WhenAll(readerTask, workerTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (sessionCts.IsCancellationRequested) { }
        finally
        {
            // writer 必须最先收尾：之后任何取消/释放异常都不能让 reader/worker 永久等待。
            channel.Writer.TryComplete();
            TryCancel(sessionCts);
            foreach (var pending in live.Values) pending.TryCancel();
            // worker 已结束：把仍未出队的请求 CTS 一并释放，避免取消场景泄漏。
            while (channel.Reader.TryRead(out var leftover)) leftover.Pending.Dispose();
            foreach (var pending in live.Values) pending.Dispose();
            live.Clear();
            try { await idleTask.ConfigureAwait(false); }
            catch (Exception) { }
            writeLock.Dispose();
        }
    }

    /// <summary>取消可能撞上并发 Dispose：ObjectDisposedException/回调异常都不该中断连接收尾。</summary>
    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
    }

    private async Task IdleWatchdogAsync(
        ConcurrentDictionary<string, PendingRequest> live,
        CancellationTokenSource sessionCts,
        ActivityClock activity)
    {
        var idle = _options.IdleTimeout <= TimeSpan.Zero
            ? TimeSpan.FromSeconds(30)
            : _options.IdleTimeout;
        var tick = TimeSpan.FromMilliseconds(Math.Clamp(idle.TotalMilliseconds / 4, 100, 1000));
        try
        {
            while (!sessionCts.IsCancellationRequested)
            {
                await Task.Delay(tick, sessionCts.Token).ConfigureAwait(false);
                if (live.IsEmpty && activity.IdleFor >= idle)
                {
                    Log("closing idle connection");
                    TryCancel(sessionCts);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReaderLoopAsync(
        BoundedLineReader reader,
        Stream pipe,
        Channel<AgentPendingRequest> channel,
        ConcurrentDictionary<string, PendingRequest> live,
        CompletedRequestLedger completed,
        CancellationTokenSource sessionCts,
        SemaphoreSlim writeLock,
        ActivityClock activity)
    {
        try
        {
            while (!sessionCts.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(AgentProtocol.MaxRequestBytes, sessionCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (AgentException ex)
                {
                    await WriteResponseAsync(pipe, new AgentWireResponse(
                        null, false, AgentOutcome.Rejected, null, ex.Message), sessionCts.Token, writeLock).ConfigureAwait(false);
                    return;
                }
                if (line is null) return;
                activity.Touch();

                AgentWireRequest? request;
                try
                {
                    request = AgentJson.Deserialize<AgentWireRequest>(line);
                }
                catch (Exception ex)
                {
                    await WriteResponseAsync(pipe, new AgentWireResponse(
                        null, false, AgentOutcome.Rejected, null, "请求格式无效：" + ex.Message),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(request.Id))
                {
                    await WriteResponseAsync(pipe, new AgentWireResponse(
                        null, false, AgentOutcome.Rejected, null, "请求缺少唯一 Id。"),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                    continue;
                }

                if (request.Id.Length > AgentProtocol.MaxRequestIdChars)
                {
                    // 不回显超长 Id：拒绝信息只带长度，避免把受理端变成回显放大通道。
                    Log($"rejected request: id length {request.Id.Length} exceeds {AgentProtocol.MaxRequestIdChars}");
                    await WriteResponseAsync(pipe, new AgentWireResponse(
                        null, false, AgentOutcome.Rejected, null,
                        $"请求 Id 长度 {request.Id.Length} 超过上限 {AgentProtocol.MaxRequestIdChars}，未执行。"),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                    continue;
                }

                if (string.Equals(request.Method, AgentProtocol.MethodCancel, StringComparison.Ordinal))
                {
                    AgentCancelRequest? cancel = null;
                    try { cancel = request.Params is { } p ? AgentJson.FromElement<AgentCancelRequest>(p) : null; }
                    catch (Exception ex) when (ex is JsonException or AgentException) { }
                    AgentWireResponse response;
                    if (cancel?.Id is { Length: > 0 and <= AgentProtocol.MaxRequestIdChars } targetId
                        && live.TryGetValue(targetId, out var pending))
                    {
                        pending.TryCancel();
                        response = new AgentWireResponse(request.Id, true, AgentOutcome.Completed, null, null);
                    }
                    else
                        response = Failure(request.Id, AgentOutcome.Rejected, "未找到可取消的请求。");
                    await WriteResponseAsync(pipe, response, sessionCts.Token, writeLock).ConfigureAwait(false);
                    continue;
                }

                if (!TryGetDeadline(request, out var deadline, out var deadlineError))
                {
                    await WriteResponseAsync(pipe, Failure(request.Id, AgentOutcome.Rejected, deadlineError!),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                    continue;
                }

                if (live.ContainsKey(request.Id) || completed.Contains(request.Id))
                {
                    await WriteResponseAsync(pipe, Failure(request.Id, AgentOutcome.Rejected,
                        $"请求 Id「{request.Id}」在当前连接中已完成或正在处理；同一连接内不会重复执行"
                        + "（去重仅限当前连接且有界，不承诺跨连接 exactly once）。"),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                    continue;
                }

                var requestCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
                var pendingRequest = new PendingRequest(request.Id, deadline, requestCts);
                if (!live.TryAdd(request.Id, pendingRequest))
                {
                    requestCts.Dispose();
                    await WriteResponseAsync(pipe, Failure(request.Id, AgentOutcome.Rejected,
                        $"重复的请求 Id「{request.Id}」；同一连接内 Id 必须唯一。"),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                    continue;
                }

                // 队列满时必须立即拒绝，不能阻塞 reader——否则后续 cancel/断线无法处理。
                if (!channel.Writer.TryWrite(new AgentPendingRequest(request, pendingRequest)))
                {
                    live.TryRemove(request.Id, out _);
                    requestCts.Dispose();
                    await WriteResponseAsync(pipe, Failure(request.Id, AgentOutcome.Rejected,
                        $"请求队列已满（上限 {_options.MaxPendingRequests}），请求未执行。"),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                    continue;
                }
            }
        }
        finally
        {
            // 客户端断开/连接结束：先收尾 writer，再取消所有排队及执行中的请求；
            // worker 会在出队/执行前检查取消状态。
            channel.Writer.TryComplete();
            foreach (var pending in live.Values) pending.TryCancel();
        }
    }

    private static bool TryGetDeadline(AgentWireRequest request, out DateTime deadline, out string? error)
    {
        deadline = default;
        error = null;
        if (request.DeadlineUtcTicks <= 0 || request.DeadlineUtcTicks > DateTime.MaxValue.Ticks)
        {
            error = "请求截止时间无效（DeadlineUtcTicks 超出 DateTime 范围），已拒绝。";
            return false;
        }
        try
        {
            deadline = new DateTime(request.DeadlineUtcTicks, DateTimeKind.Utc);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            error = "请求截止时间无效（DeadlineUtcTicks 超出 DateTime 范围），已拒绝。";
            return false;
        }
    }

    private async Task WorkerLoopAsync(
        Stream pipe,
        Channel<AgentPendingRequest> channel,
        ConcurrentDictionary<string, PendingRequest> live,
        CompletedRequestLedger completed,
        CancellationTokenSource sessionCts,
        SemaphoreSlim writeLock,
        ActivityClock activity)
    {
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(sessionCts.Token).ConfigureAwait(false))
            {
                var pending = item.Pending;
                try
                {
                    if (pending.DeadlineUtc <= DateTime.UtcNow)
                    {
                        await WriteResponseAsync(pipe, Failure(pending.Id, AgentOutcome.Expired,
                            "请求在排队期间已超过截止时间，未执行。"), sessionCts.Token, writeLock).ConfigureAwait(false);
                        continue;
                    }
                    if (pending.IsCancellationRequested || !IsPipeConnected(pipe))
                    {
                        await WriteResponseAsync(pipe, Failure(pending.Id, AgentOutcome.NotExecuted,
                            "请求在执行前被取消或客户端已断开，未执行。"), sessionCts.Token, writeLock).ConfigureAwait(false);
                        continue;
                    }

                    // Started 是中间响应：客户端据此把「超时/断线」判定为结果未知，而不是未执行。
                    // 注意：Started 之后若前置检查失败，服务端必须显式回 NotExecuted 才能纠正。
                    await WriteResponseAsync(pipe, new AgentWireResponse(
                        pending.Id, true, AgentOutcome.Started, null, null),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                    activity.Touch();

                    object? result;
                    AgentOutcome status;
                    try
                    {
                        (result, status) = await DispatchAsync(item.Request, pending.DeadlineUtc, pending.Token)
                            .ConfigureAwait(false);
                    }
                    catch (AgentOperationException ex) when (
                        ex.Outcome is AgentOutcome.NotExecuted or AgentOutcome.Expired or AgentOutcome.Canceled)
                    {
                        // 目标在真正执行前拒绝了操作：可以明确确认未执行（覆盖已发送的 Started 中间态）。
                        await WriteResponseAsync(pipe, Failure(pending.Id, AgentOutcome.NotExecuted,
                            "已确认未执行：" + ex.Message), sessionCts.Token, writeLock).ConfigureAwait(false);
                        continue;
                    }
                    catch (AgentOperationException ex)
                    {
                        var message = ex.Outcome == AgentOutcome.Failed
                            ? "已开始执行，操作失败，可能已产生部分副作用：" + ex.Message
                            : ex.Message;
                        await WriteResponseAsync(pipe, Failure(pending.Id, ex.Outcome, message),
                            sessionCts.Token, writeLock).ConfigureAwait(false);
                        continue;
                    }
                    catch (OperationCanceledException)
                    {
                        // Started 已发送：取消/超时只能说明结果未知，不能暗示未执行。
                        var message = pending.DeadlineUtc <= DateTime.UtcNow
                            ? "已开始执行，执行期间超过截止时间；结果可能已生效但无法确认（OutcomeUnknown）。"
                            : "已开始执行后被取消；结果可能已生效但无法确认（OutcomeUnknown）。";
                        await WriteResponseAsync(pipe, Failure(pending.Id, AgentOutcome.OutcomeUnknown, message),
                            sessionCts.Token, writeLock).ConfigureAwait(false);
                        continue;
                    }
                    catch (Exception ex)
                    {
                        // 业务异常统一带类型，消息只在框架 Message 实现时读取（有界）：
                        // 覆写的 getter 属应用代码不调用。绑定路径不再单独吞掉消息。
                        var detail = AgentExceptionText.Format(ex);
                        await WriteResponseAsync(pipe, Failure(pending.Id, AgentOutcome.Failed,
                            $"已开始执行，操作失败，可能已产生部分副作用：{detail}"),
                            sessionCts.Token, writeLock).ConfigureAwait(false);
                        continue;
                    }

                    await WriteResponseAsync(pipe, new AgentWireResponse(
                        pending.Id, true, status, AgentJson.ToElement(result), null),
                        sessionCts.Token, writeLock).ConfigureAwait(false);
                }
                finally
                {
                    activity.Touch();
                    // 先记入有界完成表再移出 live：reader 看到的任意时刻都至少能命中其中一处。
                    completed.Add(pending.Id);
                    live.TryRemove(pending.Id, out _);
                    pending.Dispose();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log("worker ended: " + ex.GetType().Name + ": " + ex.Message);
            TryCancel(sessionCts);
        }
    }

    private async Task<(object? Result, AgentOutcome Status)> DispatchAsync(
        AgentWireRequest request, DateTime deadlineUtc, CancellationToken ct)
    {
        if (request.Params is not { } parameters)
            throw new AgentOperationException(AgentOutcome.Rejected, "请求缺少 params。");
        if (IsRuntimeInspectionMethod(request.Method))
            return await DispatchRuntimeInspectionAsync(request.Method, parameters, deadlineUtc, ct).ConfigureAwait(false);
        if (IsVisualDiagnosticMethod(request.Method))
            return await DispatchVisualDiagnosticsAsync(request.Method, parameters, deadlineUtc, ct).ConfigureAwait(false);

        return request.Method switch
        {
            AgentProtocol.MethodFind => await RunAsync(
                () => _target.Find(AgentJson.FromElement<AgentFindRequest>(parameters)), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodAction => await RunAsync(
                () => _target.Action(AgentJson.FromElement<AgentActionRequest>(parameters), deadlineUtc, ct),
                deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodInput => await RunAsync(
                () => _target.Input(AgentJson.FromElement<AgentInputRequest>(parameters)), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodGet => await RunAsync(
                () => _target.Get(AgentJson.FromElement<AgentGetRequest>(parameters)), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodHitTest => await RunAsync(
                () => _target.HitTest(AgentJson.FromElement<AgentHitTestRequest>(parameters)), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodWheelEvent => await RunAsync(
                () => _target.WheelEvent(AgentJson.FromElement<AgentWheelEventRequest>(parameters)), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodBindingInspect => await RunAsync(
                () => InspectBinding(AgentJson.FromElement<AgentBindingRequest>(parameters)), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodBindingUpdate => await RunAsync(
                () => UpdateBinding(AgentJson.FromElement<AgentBindingUpdateRequest>(parameters)), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodBindingErrors => await ReadBindingErrorsAsync(
                AgentJson.FromElement<AgentBindingErrorRequest>(parameters), deadlineUtc, ct).ConfigureAwait(false),
            AgentRuntimeLogProtocol.Method => await ReadRuntimeLogsAsync(
                AgentJson.FromElement<AgentRuntimeLogRequest>(parameters), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodWaitSample => await RunAsync(
                () => _target is IAgentWaitTarget waitTarget
                    ? waitTarget.WaitSample(AgentJson.FromElement<AgentWaitSampleRequest>(parameters))
                    : throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 不支持 UI 条件等待采样。"),
                deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodPropertyWatch => await WatchPropertyAsync(
                AgentJson.FromElement<AgentPropertyWatchRequest>(parameters), deadlineUtc, ct).ConfigureAwait(false),
            AgentProtocol.MethodScreenshot => await RunAsync(
                () => _target.Screenshot(AgentJson.FromElement<AgentScreenshotRequest>(parameters)), deadlineUtc, ct).ConfigureAwait(false),
            _ => throw new AgentOperationException(AgentOutcome.Unsupported, $"未知方法：{request.Method}。"),
        };
    }

    private async Task<(object? Result, AgentOutcome Status)> RunAsync<T>(
        Func<T> operation, DateTime deadlineUtc, CancellationToken ct)
    {
        var result = await _target.RunOnUiAsync(operation, deadlineUtc, ct).ConfigureAwait(false);
        var status = result switch
        {
            AgentActionResult action => action.Outcome,
            AgentWheelEventResult wheel => wheel.Outcome,
            AgentInputResult input => input.Outcome,
            AgentGetResult get => get.Outcome,
            AgentBindingUpdateResult update => update.Outcome,
            AgentCommandExecutionResult command => command.Outcome,
            AgentScreenshotResult shot => shot.Outcome,
            _ => AgentOutcome.Completed,
        };
        return (result, status);
    }

    private static AgentWireResponse Failure(string id, AgentOutcome outcome, string message)
        => new(id, false, outcome, null, message);

    private static bool IsPipeConnected(Stream pipe)
        => pipe is not NamedPipeServerStream named || named.IsConnected;

    private async Task WriteObjectAsync<T>(Stream pipe, T value, string? id, CancellationToken ct)
    {
        var json = AgentJson.Serialize(value);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task WriteResponseAsync(
        Stream pipe, AgentWireResponse response, CancellationToken ct, SemaphoreSlim? writeLock = null)
    {
        var json = AgentJson.Serialize(response);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        if (bytes.Length > AgentProtocol.MaxResponseBytes)
        {
            json = AgentJson.Serialize(new AgentWireResponse(
                response.Id, false, AgentOutcome.Rejected, null,
                $"响应 {bytes.Length} 字节超过上限 {AgentProtocol.MaxResponseBytes}；可降低截图 scale 或改用落盘。"));
            bytes = Encoding.UTF8.GetBytes(json + "\n");
        }

        var lockTaken = writeLock is not null;
        if (lockTaken) await writeLock!.WaitAsync(ct).ConfigureAwait(false);
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writeTimeout = _options.ResponseWriteTimeout <= TimeSpan.Zero
            ? TimeSpan.FromSeconds(5)
            : _options.ResponseWriteTimeout;
        writeCts.CancelAfter(writeTimeout);
        try
        {
            await pipe.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
        }
        finally
        {
            if (lockTaken) writeLock!.Release();
        }
    }

    private bool TokenMatches(string? presented)
    {
        if (presented is null) return false;
        var a = Encoding.UTF8.GetBytes(presented);
        var b = Encoding.UTF8.GetBytes(_token);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private void Log(string message)
    {
        try { _options.Log?.Invoke("[sharpsight-agent] " + message); }
        catch (Exception) { }
    }

    /// <summary>
    /// 单请求取消源。reader 的 cancel 与 worker 的释放会并发：统一经锁进入，
    /// 已释放后 Cancel 直接返回，避免 ObjectDisposedException 打断连接循环。
    /// </summary>
    private sealed class PendingRequest
    {
        private readonly CancellationTokenSource _cts;
        private int _disposed;

        public PendingRequest(string id, DateTime deadlineUtc, CancellationTokenSource cts)
        {
            Id = id;
            DeadlineUtc = deadlineUtc;
            _cts = cts;
        }

        public string Id { get; }

        public DateTime DeadlineUtc { get; }

        public CancellationToken Token => _cts.Token;

        public bool IsCancellationRequested => _cts.IsCancellationRequested;

        public void TryCancel()
        {
            lock (_cts)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                try { _cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            lock (_cts)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                _cts.Dispose();
            }
        }
    }

    private sealed record AgentPendingRequest(AgentWireRequest Request, PendingRequest Pending);

    /// <summary>同一连接内已完成请求 Id 的有界 LRU 集合；只用于当前连接去重。</summary>
    private sealed class CompletedRequestLedger(int capacity)
    {
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        public bool Contains(string id)
        {
            lock (_order) return _ids.Contains(id);
        }

        public void Add(string id)
        {
            lock (_order)
            {
                if (!_ids.Add(id)) return;
                _order.Enqueue(id);
                while (_order.Count > capacity) _ids.Remove(_order.Dequeue());
            }
        }
    }

    private sealed class ActivityClock
    {
        private long _lastTicks = DateTime.UtcNow.Ticks;

        public void Touch() => Interlocked.Exchange(ref _lastTicks, DateTime.UtcNow.Ticks);

        public TimeSpan IdleFor
            => TimeSpan.FromTicks(Math.Max(0, DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastTicks)));
    }
}
