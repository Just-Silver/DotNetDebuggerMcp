using System.Numerics;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using ClrDebug;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using DotNetDebugger.Engine.Stepping;

namespace DotNetDebugger.Engine.Engine;

/// <summary>
/// 引擎核心：专用 MTA 线程 + 引导 + CorDebugManagedCallback 接线 + 命令泵 + DebugEvent 发布。
/// 引导与全部 ICorDebug 调用都发生在这条 MTA 线程（spec §5）；回调线程把停点/退出等状态变化发布为
/// DebugEvent；停点后进程保持停止，由外部命令（Continue/单步/读栈）经命令泵恢复。
/// </summary>
public sealed class DebugEngineCore : IAsyncDisposable
{
    private readonly object _gate = new();

    /// <summary>事件 SessionId（由 DebugSession 传入，保证与 <see cref="Session.DebugSession.SessionId"/> 一致）。
    /// 缺省值只服务不建立会话的直接构造（单测）；生产路径必须传真实会话 id。</summary>
    private readonly string _sessionId;

    /// <summary>P7：条件求值器由 Session 经构造注入（null=会话不支持条件断点）。
    /// R6：源行断点解析器由 Session 经构造注入（null=不支持 sourcePath+line 延迟断点）。</summary>
    internal DebugEngineCore(string? sessionId = null, IBreakpointConditionEvaluator? conditionEvaluator = null, ISourceLineBreakpointResolver? sourceLineResolver = null)
    {
        _sessionId = string.IsNullOrWhiteSpace(sessionId) ? "session" : sessionId;
        _conditionEvaluator = conditionEvaluator;
        _breakpoints = new BreakpointManager(sourceLineResolver);
    }

    private readonly Channel<DebugEvent> _outbound = Channel.CreateUnbounded<DebugEvent>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
    private Action<DebugEvent>? _sink;

    private Thread? _thread;
    private Exception? _startupError;
    private volatile bool _started;
    /// <summary>目标 pid（引导/CreateProcess 时记录）：退出竞态中 ICorDebug 无法给结论时，用 OS 存活作客观证据。</summary>
    private volatile int _processId;
    /// <summary>目标 pid（引导真实值，0=尚未引导）。</summary>
    internal int ProcessId => _processId;
    /// <summary>DisposeAsync 幂等闸：并发/重复释放单飞到同一次收口（后续调用方等同一次结果，不提前返回）。</summary>
    private int _disposeStarted;
    private readonly object _disposeGate = new();
    private TaskCompletionSource? _disposeCompletion;
    /// <summary>泵线程托管线程 id（0=未启动）：用于识别「泵线程内重入释放」。仅启动线程首行写入、其后只读。</summary>
    private int _pumpThreadId;
    /// <summary>泵线程 finally 已确认 detach/目标退出（ReleaseDebugObjectsOnPumpThread 回报）。</summary>
    private volatile bool _releaseConfirmed;
    /// <summary>ICorDebug 接口收尾失败信息（目标已确认时非空）：释放须报「目标已断开、接口收尾失败」，不得报全部成功。</summary>
    private volatile string? _interfaceCleanupFailure;
    /// <summary>已发起进程 Terminate 请求（请求 ≠ 目标已退出；重复请求幂等，不再触碰已死 COM 对象）。</summary>
    private volatile bool _terminateRequested;
    /// <summary>已请求停止命令泵：此后拒绝新命令，泵退出循环并由 MTA 线程完成资源释放。</summary>
    private volatile bool _pumpStopRequested;
    /// <summary>命令泵已进入执行循环（引导成功后置位；用于释放路径判断能否复用泵内 detach）。</summary>
    private volatile bool _pumpRunning;
    /// <summary>命令泵线程退出信号（引导失败、正常停止都会置位；绝不 Join 阻塞调用线程）。</summary>
    private readonly TaskCompletionSource _pumpExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>成功 detach 过（DisconnectAsync 或释放兜底）：已有 ExitProcess/Detach 前置，才允许 ICorDebug.Terminate。</summary>
    private volatile bool _detached;
    /// <summary>目标进程已退出（ExitProcess 回调置位）：detach 对已退出进程失败属预期，不报错。</summary>
    private volatile bool _processExited;
    private readonly object _exitGate = new();
    private bool _exitCallbackReceived;
    private bool _exitPublished;

    // 调试对象（仅在 MTA 线程创建/使用；_process 跨回调线程写/命令泵线程读，volatile）
    private CorDebug? _corDebug;
    private volatile CorDebugProcess? _process;
    private DbgShim? _dbgshim;
    private CorDebugManagedCallback? _callback;
    private CallbackHandler? _handler;
    private readonly BreakpointManager _breakpoints;

    // P7 条件断点：Session 注入的求值器（依赖倒置，见 IBreakpointConditionEvaluator；null=不支持条件断点）
    private readonly IBreakpointConditionEvaluator? _conditionEvaluator;

    /// <summary>
    /// 停点状态：最近停住的线程（断点/步/异常命中时由回调记录）。
    /// </summary>
    private volatile int _stoppedThreadId = -1;

    /// <summary>
    /// 停点纪元（单调，仅命令泵线程写）：每次进停点 / 离开停点都 +1。写值命令在投递时携带该值，
    /// 泵内执行时比对——命令排在 continue/单步之后时进程可能已停在另一处（甚至同方法同名变量），
    /// 不比对就会把旧停点的写落到新停点目标且事后无法撤回（0 = 尚无停点）。
    /// </summary>
    private long _stopSerial;

    /// <summary>当前停点纪元（写值命令采集基线；首停点前为 0）。</summary>
    internal long StopSerial => Interlocked.Read(ref _stopSerial);

    /// <summary>
    /// 进程是否正停在**引擎已发布**的停点上（断点/步/异常）。与「TryIsRunning 报未运行」不同：
    /// Continue 后的短暂未同步窗口也会报未运行，但那里没有停点语义时不应阻止 detach。
    /// </summary>
    private volatile bool _atPublishedStop;

    /// <summary>进入新停点（仅命令泵线程调）：纪元 +1，记录停住线程。所有停点发布都必须走这里。</summary>
    private void EnterStop(int threadId)
    {
        _stoppedThreadId = threadId;
        _atPublishedStop = true;
        Interlocked.Increment(ref _stopSerial);
    }

    /// <summary>
    /// 离开停点（仅命令泵线程调）：纪元 +1 使旧停点采集的写值命令失效。
    /// 继续/单步/终止/断开都必须调用——否则「continue 后重停到同名变量帧」仍会接受旧写。
    /// </summary>
    private void LeaveStop()
    {
        _stoppedThreadId = -1;
        _atPublishedStop = false;
        Interlocked.Increment(ref _stopSerial);
    }

    private readonly Channel<PendingCommand> _commandChannel
        = Channel.CreateUnbounded<PendingCommand>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    /// <summary>
    /// 队列中的一条命令：Pending → Started（泵出队）或 Terminal（取消/引擎停止，未执行）。
    /// 取消与出队用 CAS 竞争，只有一方生效——保证「未开始的可取消且绝不执行」「已开始的不会被伪报未执行」。
    /// </summary>
    internal sealed class PendingCommand
    {
        private const int StatePending = 0;
        private const int StateStarted = 1;
        private const int StateTerminal = 2;

        private int _state;
        private int _registrationDisposed;
        private CancellationTokenRegistration _registration;

        public PendingCommand(Func<Task> body) => Body = body;

        public Func<Task> Body { get; }
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>泵出队：只有仍处于 Pending 才能开始执行；已被取消则返回 false（跳过，不执行）。</summary>
        public bool TryStart()
            => Interlocked.CompareExchange(ref _state, StateStarted, StatePending) == StatePending;

        /// <summary>取消回调：只有仍处于 Pending 才能取消并报「未执行」；已在执行则无效。</summary>
        public bool TryCancelBeforeStart(CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref _state, StateTerminal, StatePending) != StatePending) return false;
            Completion.TrySetException(new DebugCommandCanceledException(ct));
            return true;
        }

        /// <summary>引擎停止/泵退出：未开始的命令显式失败（与取消同样不执行）。</summary>
        public bool TryFailBeforeStart(Exception error)
        {
            if (Interlocked.CompareExchange(ref _state, StateTerminal, StatePending) != StatePending) return false;
            Completion.TrySetException(error);
            return true;
        }

        /// <summary>
        /// 登记取消回调。注册与释放可能并发（泵已出队并执行完、DisposeRegistration 已跑过，投递线程才拿到
        /// registration 并赋值），故赋值前/后各复查一次：命令已终结或注册已释放过，就地释放本次注册——
        /// 否则这次注册永不释放（闭包会拖住命令对象直到令牌回收）。
        /// </summary>
        public void SetRegistration(CancellationTokenRegistration registration)
        {
            if (Completion.Task.IsCompleted || Volatile.Read(ref _registrationDisposed) != 0)
            {
                RejectLateRegistration(registration);
                return;
            }

            _registration = registration;
            if (Completion.Task.IsCompleted || Volatile.Read(ref _registrationDisposed) != 0)
                RejectLateRegistration(registration);
        }

        /// <summary>迟到的注册就地释放（泵的释放动作已发生过，不能再指望它）。</summary>
        private static void RejectLateRegistration(CancellationTokenRegistration registration)
        {
            Interlocked.Increment(ref LateRegistrationDisposalsForTest);
            registration.Dispose();
        }

        /// <summary>「注册迟到」被补释放的累计次数（仅单测观测用；生产路径无副作用）。</summary>
        internal static int LateRegistrationDisposalsForTest;

        /// <summary>释放取消回调（幂等：泵线程与投递线程都可能走到，只释放一次）。</summary>
        public void DisposeRegistration()
        {
            if (Interlocked.Exchange(ref _registrationDisposed, 1) != 0) return;
            Interlocked.Increment(ref RegistrationDisposalsForTest);
            _registration.Dispose();
        }

        /// <summary>取消注册被释放的次数（仅单测观测用）。</summary>
        internal static int RegistrationDisposalsForTest;

    }

    /// <summary>单测观测面：命令取消注册的生命周期计数（生产代码不读）。</summary>
    internal static class PendingCommandProbe
    {
        public static int LateDisposals => PendingCommand.LateRegistrationDisposalsForTest;
        public static int Disposals => PendingCommand.RegistrationDisposalsForTest;
    }

    // 回调入队 Channel：回调线程只入队，命令泵线程消费处理（单线程模型，避免并发 Continue）
    private readonly Channel<CorDebugManagedCallbackEventArgs> _eventChannel
        = Channel.CreateUnbounded<CorDebugManagedCallbackEventArgs>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    /// <summary>回调事件 Channel（CallbackHandler 入队目标）。</summary>
    public ChannelWriter<CorDebugManagedCallbackEventArgs> EventChannelWriter => _eventChannel.Writer;

    /// <summary>回调事件读端（命令泵线程消费）。</summary>
    public ChannelReader<CorDebugManagedCallbackEventArgs> EventChannel => _eventChannel.Reader;

    private long _seq;

    // ---- 启动/附加 ----

    /// <summary>启动新进程并附加。在专用 MTA 线程执行引导，完成后该线程转为命令泵。</summary>
    public Task LaunchAsync(string commandLine, int timeoutMs, string? workingDirectory, CancellationToken ct = default)
        => StartAsync(() => DoBootstrap(b => CorDebugBootstrap.Launch(b, commandLine, _callback!, timeoutMs, workingDirectory), DebugSessionState.Launching, ct), ct);

    /// <summary>附加到已运行进程。</summary>
    public Task AttachAsync(int processId, CancellationToken ct = default)
        => StartAsync(() => DoBootstrap(b => CorDebugBootstrap.Attach(b, processId, _callback!), DebugSessionState.Attaching, ct), ct);

    private Task StartAsync(Action work, CancellationToken ct)
    {
        EnsureNotStarted();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _thread = new Thread(() =>
        {
            _pumpThreadId = Environment.CurrentManagedThreadId;
            try
            {
                work();
                // 引导期间已被释放：不进入命令泵，让启动方拿到确定性失败（而不是一个命令永不执行的空会话）。
                if (_pumpStopRequested) throw new ObjectDisposedException(nameof(DebugEngineCore));
                _pumpRunning = true;
                _started = true;
                started.TrySetResult();
                RunCommandPump(); // 引导成功后本线程转命令泵，直到 dispose
            }
            catch (Exception ex)
            {
                _startupError = ex;
                started.TrySetException(ex);
            }
            finally
            {
                // 泵线程 finally 必须兜底：任收尾步异常都不得逃逸线程（会崩整个进程且外部等待者永挂）。
                try
                {
                    _pumpRunning = false;
                    _pumpStopRequested = true;
                    try { _commandChannel.Writer.TryComplete(); } catch { /* 已完成 */ }
                    try { FailPendingCommands(); } catch { /* 排队命令失败不得阻止后续收口 */ }
                    try { _releaseConfirmed = ReleaseDebugObjectsOnPumpThread(); }
                    catch (Exception ex)
                    {
                        _releaseConfirmed = false;
                        try { SafeLog("warn", $"释放收口异常（已兜底，退出信号仍完成）: {ex.Message}"); } catch { }
                    }
                    try { _outbound.Writer.TryComplete(); } catch { /* 已完成 */ }
                }
                catch { /* 最后防线：退出信号在外层 finally 完成 */ }
                finally
                {
                    _pumpExited.TrySetResult();
                }
            }
        });
        _thread.IsBackground = true;
        // .NET Core 起新线程默认即 MTA（满足 ClrDebug 硬性要求；显式 SetApartmentState 仅 STA 需要且触发 CA1416）
        _thread.Name = "DebugEngineMTA";
        _thread.Start();

        return started.Task.WaitAsync(ct);
    }

    /// <summary>内部：CreateProcess 回调时记录进程对象（供 Continue/读线程用）。</summary>
    internal void SetProcess(CorDebugProcess process)
    {
        // RCW 由包装层按原生指针单例托管，同一指针重复取得为同一外层 wrapper，自然回收；
        // 不得对已包装的 Raw 手动 Release（会破坏包装层引用平衡）。这里只合一记录逻辑。
        _process = process;
        try { _processId = process.Id; } catch { /* 对象已退出：保留引导期记录 */ }
    }

    /// <summary>内部：ExitProcess 回调时标记目标已退出（detach 失败按预期处理）。</summary>
    internal void MarkProcessExited()
    {
        _processExited = true;
    }

    internal void SignalExitCallback()
    {
        lock (_exitGate)
        {
            _exitCallbackReceived = true;
            Monitor.Pulse(_exitGate);
        }
    }

    internal void PublishProcessExit()
    {
        MarkProcessExited();
        if (_exitPublished) return;
        _exitPublished = true;
        PublishState(DebugSessionState.Exited, "process exited");
    }

    private void DoBootstrap(Func<DbgShim, BootstrapResult> bootstrap, DebugSessionState state, CancellationToken ct)
    {
        _dbgshim = DbgShimLoader.Load(targetRuntimeDir: null);
        _callback = new CorDebugManagedCallback();
        _handler = new CallbackHandler(this, _callback, _breakpoints);
        var result = bootstrap(_dbgshim);
        _corDebug = result.CorDebug;
        _processId = result.ProcessId;
        // 直接返回的进程对象优先采用（门控启动下 CreateProcess 回调迟到）。
        if (result.Process is not null) SetProcess(result.Process);
        if (result.StartupError is not null)
            throw new InvalidOperationException(result.StartupError);
        // 泵尚未启动：先同步处理已入队事件直到 _process 就绪（CreateProcess 回调）——最多等 3s
        var procDeadline = DateTime.UtcNow.AddSeconds(3);
        while (_process is null && DateTime.UtcNow < procDeadline)
        {
            if (_eventChannel.Reader.TryRead(out var evt)) _handler.HandleEvent(evt);
            else Thread.Sleep(10);
        }
        // attach 后枚举已加载模块登记（attach 已运行进程不补发 LoadModule——API 参考 §9.5）
        if (_process is not null) SyncLoadedModules();
        PublishState(state, state == DebugSessionState.Launching ? "launched" : "attached");
    }

    /// <summary>
    /// 枚举进程已加载模块登记到 BreakpointManager，返回本次重绑成功的断点数。
    /// 时机① attach 引导完成（attach 已运行进程不补发 LoadModule——API 参考 §9.5）；
    /// ② 首次 Continue 前（CI 实录：attach 窗口竞速——快照跑在入口模块加载完成之前时，
    /// 该模块既不在快照里也不会再发 LoadModule 回调，登记表永久缺失、pending 断点永不绑定；
    /// 进程仍冻结时重扫是完备快照，可在恢复运行前补绑断点）。
    /// </summary>
    private int SyncLoadedModules()
    {
        var rebound = 0;
        try
        {
            foreach (var ad in _process!.AppDomains)
            {
                foreach (var asm in ad.Assemblies)
                {
                    foreach (var mod in asm.Modules)
                    {
                        try { rebound += _breakpoints.TrackModule(mod); }
                        catch { /* 单个模块登记失败忽略 */ }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log("warn", $"枚举已加载模块失败: {ex.Message}");
        }
        return rebound;
    }

    // ---- 命令泵（单线程：事件处理 + 命令执行，避免并发 Continue）----

    private void RunCommandPump()
    {
        try
        {
            while (!_pumpStopRequested)
            {
                var didWork = false;
                // 1. 先处理已排队事件（停点事件在此停住进程并发布）
                while (_eventChannel.Reader.TryRead(out var evt))
                {
                    _handler?.HandleEvent(evt);
                    didWork = true;
                }
                // 2. 执行一个命令（Continue/断点/单步/读状态）
                if (_commandChannel.Reader.TryRead(out var cmd))
                {
                    didWork = true;
                    try
                    {
                        // 出队时已被取消/失败（未开始）→ 跳过，绝不执行其副作用。
                        if (cmd.TryStart())
                        {
                            try { cmd.Body().GetAwaiter().GetResult(); cmd.Completion.TrySetResult(); }
                            catch (Exception ex) { cmd.Completion.TrySetException(ex); }
                        }
                    }
                    finally
                    {
                        cmd.DisposeRegistration();
                    }
                }
                if (!didWork) Thread.Sleep(5); // 都空闲：短暂等待
            }
        }
        catch { /* 立即释放/异常退出：资源清理由线程 finally 统一完成 */ }
    }

    /// <summary>
    /// 单测缝：延迟「取消注册的赋值」——先让 <paramref name="gate"/> 决定何时真正 Register。
    /// 生产为 null。用于确定性复现「泵已执行并释放注册、投递线程才赋值」的竞态。
    /// </summary>
    internal Action<PendingCommand, Action>? RegistrationDelayForTest { get; set; }

    private Task PostAsync(Func<Task> body, CancellationToken ct = default)
    {
        // 已取消 → 从未入队；排队中取消 → 取消回调与泵出队用 CAS 二选一（未开始则不执行）。
        // 已开始执行后取消不再生效：调用方等待真实结果，不会伪报「未执行」。
        if (ct.IsCancellationRequested)
            return Task.FromException(new DebugCommandCanceledException(ct));

        var command = new PendingCommand(body);
        // 先判停止标志再写：与 DisposeAsync 的「置标志 → TryComplete」配合——
        // 置标志后的投递直接失败；此前写入的命令要么被泵执行，要么在泵退出时被 FailPendingCommands
        // 显式失败。绝不允许命令留在无人读取的 Channel 里让等待方悬挂。
        if (_pumpStopRequested || !_commandChannel.Writer.TryWrite(command))
        {
            command.TryFailBeforeStart(new ObjectDisposedException(nameof(DebugEngineCore), "调试引擎已停止，命令未执行。"));
            return command.Completion.Task;
        }
        if (ct.CanBeCanceled)
            RegisterCancellation(command, ct);
        return command.Completion.Task;
    }

    /// <summary>
    /// 登记取消回调；<see cref="RegistrationDelayForTest"/> 非 null 时把「Register 返回 + 赋值」推迟到 gate
    /// 指定时刻（确定性复现「泵已执行并释放注册、投递线程才赋值」的竞态）。
    /// </summary>
    private void RegisterCancellation(PendingCommand command, CancellationToken ct)
    {
        if (RegistrationDelayForTest is { } gate)
        {
            var registration = default(CancellationTokenRegistration);
            gate(command, () => registration = ct.Register(() => command.TryCancelBeforeStart(ct)));
            command.SetRegistration(registration);
            return;
        }
        command.SetRegistration(ct.Register(() => command.TryCancelBeforeStart(ct)));
    }

    /// <summary>泵退出/未启动时把仍排队的命令显式失败（只有泵线程或从未启动的调用线程会走到这里）。</summary>
    private void FailPendingCommands()
    {
        var ex = new ObjectDisposedException(nameof(DebugEngineCore), "调试引擎已释放，排队命令未执行。");
        while (_commandChannel.Reader.TryRead(out var cmd))
        {
            cmd.TryFailBeforeStart(ex);
            cmd.DisposeRegistration();
        }
    }

    /// <summary>
    /// 单测专用：直接投递一条命令（生产代码不调用）。用于构造「泵被一条命令阻塞 + 另一条命令排队 + 并发释放」
    /// 的可控关闭竞态，验证排队命令必然执行或显式失败，绝不悬挂。
    /// </summary>
    internal Task PostForTestAsync(Func<Task> body, CancellationToken ct = default) => PostAsync(body, ct);

    // ---- 公开命令（DebugSession 调） ----

    /// <summary>
    /// 继续执行（进程停在断点/步/异常后调用）。
    /// ICorDebug stop-counter 语义：每次回调派发 +1、每次 Continue -1，且每次 Continue 只派发一个排队回调；
    /// 因此需循环 Continue 直到进程真正 running（IsRunning=true），否则停在断点旁的排队事件会让进程不恢复
    /// （官方文档 HasQueuedCallbacks/stop-counter）。上限防异常情况死循环。
    /// </summary>
    public Task ContinueAsync(CancellationToken ct = default)
        => PostAsync(() =>
        {
            _handler?.ReleaseInitialHold(); // 清停点挂起，允许 OnAnyEvent 对后续排队事件继续 Continue
            LeaveStop();
            // attach 窗口竞速自愈（见 SyncLoadedModules 注释）：有未绑定断点时，趁进程仍冻结补扫模块并补绑
            if (_breakpoints.Breakpoints.Any(b => !b.IsBound))
            {
                var rebound = SyncLoadedModules();
                if (rebound > 0) PublishBreakpointsChanged();
            }
            if (_process is not null)
                ContinueLoop();
            PublishState(DebugSessionState.Running, "continued");
            return Task.CompletedTask;
        }, ct);

    /// <summary>
    /// 循环 Continue 直到进程真正运行（stop-counter 语义见 <see cref="ContinueAsync"/>）。仅命令泵线程调用；
    /// 断开路径在同一泵命令内复用它来离开停点——拆成两条命令会被中间排空的事件再次停住。
    /// </summary>
    private void ContinueLoop()
    {
        if (_process is null) return;
        const int maxContinues = 100;
        for (var i = 0; i < maxContinues; i++)
        {
            var hr = _process.TryIsRunning(out var running);
            if (hr == HRESULT.S_OK && running) break; // 进程已在运行
            try { _process.Continue(false); }
            catch (Exception ex) when (ex.Message.Contains("SUPERFLOUS_CONTINUE", StringComparison.OrdinalIgnoreCase))
            {
                break; // 已在运行
            }
        }
    }

    /// <summary>
    /// 安全 Continue：容忍 CORDBG_E_SUPERFLOUS_CONTINUE（注意微软拼写 SUPERFLOUS 少一 U；进程已在运行态时
    /// 再 Continue 会报此错，视为已运行即可）。其它异常向上抛。
    /// </summary>
    internal static void SafeContinue(CorDebugController? controller)
    {
        if (controller is null) return;
        try { controller.Continue(false); }
        catch (Exception ex) when (ex.Message.Contains("SUPERFLOUS_CONTINUE", StringComparison.OrdinalIgnoreCase))
        {
            // 进程已在运行：继续命令多余但无害
        }
    }

    /// <summary>
    /// 单测缝：断开时在 detach 前强制把进程停住**并标记为已发布停点**（模拟「窗口内异常/断点把进程截停」）。
    /// 生产为 0。只 Stop 不发布会话并不知道存在停点，与真实场景不符。
    /// </summary>
    internal int ForceStopBeforeDetachForTest { get; set; }

    /// <summary>
    /// 断开调试（detach）。detach 失败**如实上报**（含警告日志 + 抛出），不再静默吞掉——
    /// 静默会让「已断开」成为谎报、目标仍被残留附加、后续 attach 恒失败。
    /// <para><b>序：恢复运行 → 清断点 → detach</b>（实测约束，2026-10-15）：停点态 detach 会触发运行时 fail-fast
    /// 打死目标（0xC0000409）。先离开原停点并清除断点，再为 detach 建立所需的 CLR 同步状态。
    /// 成功断开后目标继续运行。</para>
    /// </summary>
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        // 分多条泵命令（每条一次泵迭代）：Continue 需泵处理完排队事件才真正进入运行态；
        // 停点态 detach 会打死目标、有断点/未停都会失败（实证）。
        // 有效序：清异常过滤 + 清断点 → Continue → Stop+Detach（Stop 满足 detach 的 synchronized 要求）。
        // 先清过滤/断点：断开窗口内新命中（异常或断点）会把进程重新停住，使 detach 命令处于停态。
        // 若 detach 命令到达时仍停在停点（窗口内又被截停），按「停态不裸 detach」拒绝并在本循环重试：
        // 重试会重新走「清过滤/断点 → Continue」，让目标真正离开停点再 detach。
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                await PostAsync(() => { _handler?.SetExceptionFilter(null); _breakpoints.Clear(); return Task.CompletedTask; }, ct)
                    .ConfigureAwait(false);
                await ContinueAsync(ct).ConfigureAwait(false);

                var result = await PostAsyncResult(() =>
                {
                    _handler?.SetExceptionFilter(null);
                    _breakpoints.Clear();
                    if (ForceStopBeforeDetachForTest > 0)
                    {
                        // 单测缝：模拟窗口内被异常/断点截停（进程停住且该停点已被引擎发布）。
                        ForceStopBeforeDetachForTest--;
                        if (_process is not null && _process.TryIsRunning(out var r) == HRESULT.S_OK && r)
                            _process.TryStop(0);
                        EnterStop(_stoppedThreadId > 0 ? _stoppedThreadId : 1);
                    }
                    return DetachFromPump();
                }, ct).ConfigureAwait(false);

                if (result != DetachAttemptResult.StillStopped) break;
                if (attempt >= MaxDetachAttempts)
                    throw new InvalidOperationException(
                        "断开未确认：进程仍在停点且未能进入运行态，已按「停态不裸 detach（会打死目标）」跳过 detach，"
                        + "目标仍被附加；请重试 disconnect，或 debug_session(action=reset) 后再试。");
            }
        }
        catch (OperationCanceledException) { throw; } // 取消语义原样上抛（类型化「未执行」，不包装）
        catch (Exception ex) when (_processExited || IsProcessGone(ex.Message) || !IsTargetProcessAlive())
        {
            // 目标已退出（ExitProcess 回调可能仍在队列、标志尚未置位）：无可断开对象，不报错。
            MarkProcessExited();
            Log("info", $"断开时目标进程已退出（{ex.Message}），无需 detach。");
        }
        catch (Exception ex)
        {
            Log("warn", $"Detach 失败（目标可能已被其它调试器占用）：{ex.Message}");
            throw new InvalidOperationException(
                $"断开调试失败：{ex.Message}（目标进程可能仍被附加；若为外部调试器残留，需重启目标恢复）。", ex);
        }
        LeaveStop();
        PublishState(DebugSessionState.Detached, "detached");
    }

    /// <summary>断开时「仍被截停 → 重新走完整断开序」的最大次数（防持续抛异常的目标无限循环）。</summary>
    private const int MaxDetachAttempts = 3;

    /// <summary>
    /// 泵内 detach：coreclr <c>CordbProcess::Detach</c> 要求 synchronized（<c>ATT_REQUIRE_SYNCED_OR_NONINIT_MAY_FAIL</c>），
    /// 故先 <c>Stop</c>。**停态裸 detach 会 fail-fast 打死目标**（与释放兜底同一实证），所以本方法只接受
    /// 「运行态 → Stop → Detach」；进来时仍停在停点则返回 <see cref="DetachAttemptResult.StillStopped"/>，由
    /// <see cref="DisconnectAsync"/> 重新走「清过滤/断点 → Continue」再试——不在此处继续/Stop 连做
    /// （Continue 紧接 Stop 同样会让目标 fail-fast，实测）。
    /// <para>**目标可能在停住前/停住瞬间自然退出**（毫秒级目标；Stop 返回 TERMINATED/E_ACCESSDENIED、
    /// Detach 返回 NOT_SYNCHRONIZED，而 ExitProcess 回调尚未被命令泵派发）——此时用 ICorDebug 确证或 OS 存活证据判定
    /// 「已退出、无可断开对象」，不谎报断开失败；目标仍存活的真失败如实抛出。</para>
    /// </summary>
    internal DetachAttemptResult DetachFromPump()
    {
        if (_process is null) return DetachAttemptResult.Detached;

        var stateHr = _process.TryIsRunning(out var running);
        if (IsProcessGone(stateHr))
        {
            MarkProcessExited();
            SafeLog("info", "目标进程已退出（ICorDebug 确证），无需 detach。");
            return DetachAttemptResult.ProcessGone;
        }
        if (stateHr == HRESULT.S_OK && !running && _atPublishedStop)
        {
            // 只有「确实停在引擎已发布的停点」才必须拒绝裸 detach；Continue 后的短暂未同步窗口
            // （事件尚未派发、RCET 未完成 sweep）也报未运行，但那不是停点，落到下方 Stop→Detach 正常处理。
            // 裸 detach 会 fail-fast 打死目标（与 ReleaseDebugObjectsOnPumpThread 同一判定）；
            // 在本条命令内先恢复再 Stop 同样危险（Continue 紧接 Stop 会让目标 fail-fast，实测）。
            // 故此处只判定、不 detach：由调用方重新走完整断开序（Continue → 清断点）后重试。
            SafeLog("warn", "detach 跳过：进程仍停在停点，停态裸 detach 会 fail-fast 打死目标（交回调用方重试断开）。");
            return DetachAttemptResult.StillStopped;
        }

        var prepare = stateHr == HRESULT.S_OK && running ? _process.TryStop(0) : stateHr;
        if (IsProcessGone(prepare))
        {
            MarkProcessExited();
            SafeLog("info", "目标进程已退出（ICorDebug 确证），无需 detach。");
            return DetachAttemptResult.ProcessGone;
        }
        if (prepare != HRESULT.S_OK)
        {
            // 无法确认已进入 synchronized：不猜、不裸 detach，如实交回调用方。
            SafeLog("warn", $"断开未确认：detach 前 Stop 未成功（{prepare}），已跳过 detach 以免在未同步态下打死目标。");
            return DetachAttemptResult.StillStopped;
        }

        var detachHr = _process.TryDetach();
        if (detachHr == HRESULT.S_OK)
        {
            _detached = true;
            return DetachAttemptResult.Detached;
        }
        if (IsProcessGone(detachHr))
        {
            MarkProcessExited();
            SafeLog("info", "目标进程已退出（ICorDebug 确证），detach 不适用。");
            return DetachAttemptResult.ProcessGone;
        }
        // Stop/Detach 都未给出「已退出」确证：用 OS 存活作客观证据区分「退出竞态」与「真失败」。
        if (!IsTargetProcessAlive())
        {
            MarkProcessExited();
            SafeLog("info", "目标进程已退出（OS 确认），无需 detach。");
            return DetachAttemptResult.ProcessGone;
        }
        throw new InvalidOperationException($"Detach 失败：{detachHr}（Stop 准备：{prepare}；目标进程仍存活）。");
    }

    /// <summary>泵内 detach 尝试结果：已断开 / 目标已退出 / 仍停在停点（未 detach，调用方须先恢复）。</summary>
    internal enum DetachAttemptResult { Detached, ProcessGone, StillStopped }

    /// <summary>
    /// 目标进程是否仍存活（OS 级客观证据）：退出竞态里 ICorDebug 可能只给出 E_ACCESSDENIED/NOT_SYNCHRONIZED，
    /// 无法区分「已退出」与「仍被占用」；pid 未知时按存活处理（不据此吞错）。
    /// </summary>
    private bool IsTargetProcessAlive()
    {
        var pid = _processId;
        if (pid <= 0) return true;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; } // 无此 pid = 已退出
        catch (InvalidOperationException) { return false; } // 进程已退出
        catch { return true; } // 无法判定：按存活处理，不吞错
    }

    /// <summary>ICorDebug 侧「目标已退出/对象已 neuter」证据：没有可 detach 的对象，不算断开失败。</summary>
    private static bool IsProcessGone(HRESULT hr) => IsProcessGone(hr.ToString());

    private static bool IsProcessGone(string comError)
        => comError.Contains("PROCESS_TERMINATED", StringComparison.OrdinalIgnoreCase)
           || comError.Contains("OBJECT_NEUTERED", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 终止目标进程（强制结束，非正常退出）——调试/验证结束后收口（disconnect 只断开调试、进程继续运行）。
    /// <para><b>运行态必须先停再终止</b>：<c>ICorDebugController::Terminate</c> 要求进程处于 synchronized（已停）态
    /// （coreclr <c>CordbProcess::Terminate</c> 的 <c>ATT_REQUIRE_SYNCED_OR_NONINIT_MAY_FAIL</c>），进程 Running 时
    /// 直接调用会因未同步失败（此前被 <c>catch {}</c> 静默吞掉、误报成功）。<c>Stop</c> 是唯一同步方法，故运行态
    /// 先协作停再终止；终止失败不再吞——向上抛出，由宿主如实报「终止失败」。</para>
    /// </summary>
    public Task TerminateAsync(int exitCode = 0, CancellationToken ct = default)
        => PostAsync(() =>
        {
            var process = _process;
            if (process is not null && !_terminateRequested && !_processExited)
            {
                var stateHr = process.TryIsRunning(out var running);
                if (IsProcessGone(stateHr) || !IsTargetProcessAlive())
                {
                    MarkProcessExited();
                }
                else
                {
                    HRESULT hr = stateHr == HRESULT.S_OK && !running ? HRESULT.S_OK : process.TryStop(0);
                    if (IsProcessGone(hr) || !IsTargetProcessAlive())
                    {
                        MarkProcessExited();
                    }
                    else if (hr == HRESULT.S_OK)
                    {
                        process.Terminate(exitCode);
                        _terminateRequested = true;
                        // 请求已发出 ≠ 目标已退出：_processExited 只由 ExitProcess 回调/OS 确证置位，
                        // 释放路径再据 OS 存活/回调确认；此处不盲目标记。
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"终止未确认：进程未能停入 synchronized（{hr}），已停止终止以避免未同步调用（目标状态请核对）。");
                    }
                }
            }
            else if (process is not null && !IsTargetProcessAlive())
            {
                // 重复请求或已请求后目标消失：幂等（证据确证退出），不再触碰已死 COM。
                MarkProcessExited();
            }
            LeaveStop();
            // ExitProcess 回调或 OS 确认前，不能把已受理的终止请求作为退出事件。
            if (_processExited) PublishProcessExit();
            else if (_terminateRequested) SafeLog("info", $"termination requested (exitCode={exitCode})");
            return Task.CompletedTask;
        }, ct);

    /// <summary>设置断点（模块未加载时登记为 pending，LoadModule 自动重绑；方法 token 无效抛错）。
    /// P5：hitCount=第 N 次起生效（默认 1）；mode=Stop 命中停 / Trace 命中不停记轨迹。
    /// P7：condition=P6 表达式子集条件（非空时须已注入求值器；条件先于计数，false/求值失败放行）。</summary>
    public Task<DebugBreakpoint> SetBreakpointAsync(string moduleName, int methodToken, int ilOffset, int hitCount = 1, DebugBreakpointMode mode = DebugBreakpointMode.Stop, string? condition = null, CancellationToken ct = default)
        => PostAsyncResult(() =>
        {
            if (!string.IsNullOrWhiteSpace(condition) && _conditionEvaluator is null)
                throw new InvalidOperationException("当前会话无条件求值器，条件断点不可用（会话创建须注入求值器）。");
            var bp = _breakpoints.Add(moduleName, methodToken, ilOffset, hitCount, mode, condition);
            PublishBreakpointsChanged();
            return bp;
        }, ct);

    /// <summary>
    /// 设置源行型断点（R6）：sourcePath+line 按 PDB 解析绑定。模块未加载/未命中时登记为 pending，
    /// 后续模块加载（TrackModule）自动解析补设。moduleName 非空=限该模块（未加载也登记 pending）；
    /// 空=任意模块（当前已加载模块立即尝试，未命中则等后续模块）。无源行解析器（会话创建未注入）抛中文提示。
    /// </summary>
    public Task<DebugBreakpoint> SetSourceLineBreakpointAsync(string sourcePath, int line, string moduleName = "", int hitCount = 1, DebugBreakpointMode mode = DebugBreakpointMode.Stop, string? condition = null, CancellationToken ct = default)
        => PostAsyncResult(() =>
        {
            if (_breakpoints.HasNoSourceLineResolver)
                throw new InvalidOperationException("当前会话无源行解析器，sourcePath+line 断点不可用（会话创建须注入 ISourceLineBreakpointResolver）。");
            if (string.IsNullOrWhiteSpace(sourcePath) || line <= 0)
                throw new InvalidOperationException("源行断点须提供 sourcePath 与 line（1-based）。");
            var bp = _breakpoints.AddSourceLine(sourcePath.Trim(), line, moduleName, hitCount, mode, condition);
            // 模块已加载（attach 已运行进程 / launch 后模块已就绪）时立即尝试解析绑定
            TryBindSourceLineNow(bp);
            PublishBreakpointsChanged();
            return bp;
        }, ct);

    /// <summary>源行 pending 在已登记模块上立即尝试解析绑定（模块加载时 TrackModule 已自动做；此处兜 attach 后快照已登记模块）。命令泵内调用。</summary>
    private void TryBindSourceLineNow(DebugBreakpoint bp)
    {
        if (bp.IsBound || !bp.IsSourceLine || bp.MethodToken != 0) return;
        try
        {
            var modules = _breakpoints.GetModules();
            foreach (var (name, path) in modules)
            {
                if (!string.IsNullOrEmpty(bp.ModuleName) && !BreakpointManager.ModuleMatches(bp.ModuleName, name)
                    && !BreakpointManager.ModuleMatches(bp.ModuleName, path)) continue;
                if (_breakpoints.TryBindSourceLine(bp, path)) return; // 绑上即止
            }
        }
        catch { /* 解析失败保持 pending */ }
    }

    /// <summary>当前登记断点快照（经命令泵读，与增删互斥）。</summary>
    public Task<IReadOnlyList<DebugBreakpoint>> GetBreakpointsAsync(CancellationToken ct = default)
        => PostAsyncResult(() => (IReadOnlyList<DebugBreakpoint>)_breakpoints.Breakpoints.ToList(), ct);

    /// <summary>模块短名/全路径 → 模块全路径（磁盘文件定位；未登记返回 null）。</summary>
    public Task<string?> GetModulePathAsync(string moduleName, CancellationToken ct = default)
        => PostAsyncResult(() => _breakpoints.GetModulePath(moduleName), ct);

    /// <summary>已加载模块快照（短名 → 磁盘路径；行断点跨模块解析用）。</summary>
    public Task<IReadOnlyList<(string Name, string Path)>> GetModulesAsync(CancellationToken ct = default)
        => PostAsyncResult(() => (IReadOnlyList<(string Name, string Path)>)_breakpoints.GetModules(), ct);

    public Task<bool> RemoveBreakpointAsync(int id, CancellationToken ct = default)
        => PostAsyncResult(() =>
        {
            var removed = _breakpoints.Remove(id);
            if (removed) PublishBreakpointsChanged();
            return removed;
        }, ct);

    public Task ClearBreakpointsAsync(CancellationToken ct = default)
        => PostAsync(() =>
        {
            _breakpoints.Clear();
            PublishBreakpointsChanged();
            return Task.CompletedTask;
        }, ct);

    /// <summary>设置 first-chance 异常过滤器（null=全部放行）。</summary>
    public Task SetExceptionFilterAsync(ExceptionBreakpointFilter? filter, CancellationToken ct = default)
        => PostAsync(() => { _handler?.SetExceptionFilter(filter); return Task.CompletedTask; }, ct);

    /// <summary>开关异常观察捕获（Phase 04：按阶段记录证据、不暂停；重新开启重置 500 条预算）。</summary>
    public Task SetExceptionCaptureAsync(bool enabled, CancellationToken ct = default)
        => PostAsync(() => { _handler?.SetExceptionCapture(enabled); return Task.CompletedTask; }, ct);

    /// <summary>异常调试配置快照（debug_exceptions status 的「当前状态」；命令泵内读取，与已发生事件分离）。</summary>
    public Task<ExceptionDebugConfig> GetExceptionConfigAsync(CancellationToken ct = default)
        => PostAsyncResult(() => _handler?.GetExceptionConfig() ?? ExceptionDebugConfig.Empty, ct);

    /// <summary>单步：stepIn=true into / false over / null = out。</summary>
    public Task StepAsync(bool? stepIn, CancellationToken ct = default)
        => PostAsync(() =>
        {
            var thread = GetStoppedThread()
                ?? throw new InvalidOperationException("无停住的线程（先让进程停在断点/异常/步完成再单步）");
            if (thread.ActiveFrame is not CorDebugILFrame ilf)
                throw new InvalidOperationException("当前帧非 IL 帧，无法单步");
            // 清停点挂起 + 停住线程标记：步进命令本身要恢复执行
            _handler?.ReleaseInitialHold();
            LeaveStop();

            // 帧级 stepper + 掩码 + 语句 IL 区间（PDB 序列点）——参考 sharpdbg。
            // 坑：线程级裸 CreateStepper().Step() 会立即完成、StepCompleted 落回同一 IP（实测原地 +0x0 不推进）。
            var stepper = ilf.CreateStepper();
            stepper.SetInterceptMask(CorDebugIntercept.INTERCEPT_ALL
                & ~(CorDebugIntercept.INTERCEPT_SECURITY | CorDebugIntercept.INTERCEPT_CLASS_INIT));
            stepper.SetUnmappedStopMask(CorDebugUnmappedStop.STOP_NONE);
            if (stepIn is null)
            {
                stepper.StepOut();
            }
            else
            {
                var range = TryGetStatementRange(ilf);
                if (range is { } r)
                    stepper.StepRange(stepIn.Value, new[] { new COR_DEBUG_STEP_RANGE { startOffset = r.Start, endOffset = r.End } }, 1);
                else
                {
                    // 无 PDB 回退：单条 IL 指令区间 [ip, ip+1)（dnSpy 无符号时同款）。
                    // 坑：裸 Step(bStepIn) 无序列点会在原地完成（实测 +0x0 不推进），必须用 StepRange。
                    var ip = ilf.IP.pnOffset;
                    stepper.StepRange(stepIn.Value, new[] { new COR_DEBUG_STEP_RANGE { startOffset = ip, endOffset = ip + 1 } }, 1);
                }
            }
            SafeContinue(_process);
            PublishState(DebugSessionState.Running, stepIn is null ? "step out" : stepIn.Value ? "step into" : "step over");
            return Task.CompletedTask;
        }, ct);

    /// <summary>当前 IP 所在语句的 IL 区间（模块旁 PDB 序列点；无 PDB/未命中返回 null → 回退裸 Step）。命令泵内调用。</summary>
    private (int Start, int End)? TryGetStatementRange(CorDebugILFrame ilf)
    {
        try
        {
            var modulePath = ilf.Function?.Module?.Name;
            var ilSize = ilf.Function?.ILCode?.Size;
            if (string.IsNullOrEmpty(modulePath) || ilSize is not int size || size <= 0) return null;
            return SymbolNameResolver.GetStatementIlRange(modulePath, (int)ilf.FunctionToken.Value, ilf.IP.pnOffset, size);
        }
        catch { return null; }
    }

    // ---- 状态读取（停顿时） ----

    /// <summary>线程列表。</summary>
    public Task<IReadOnlyList<DebugThreadInfo>> GetThreadsAsync(CancellationToken ct = default)
        => PostAsyncResult(() =>
        {
            var list = new List<DebugThreadInfo>();
            if (_process is not null)
            {
                foreach (var t in _process.Threads)
                {
                    list.Add(new DebugThreadInfo(t.Id, t.Id, null, 0));
                }
            }
            return (IReadOnlyList<DebugThreadInfo>)list;
        }, ct);

    /// <summary>指定线程的调用栈。</summary>
    public Task<IReadOnlyList<DebugStackFrame>> GetStackFramesAsync(int threadId, CancellationToken ct = default)
        => PostAsyncResult(() =>
        {
            var frames = new List<DebugStackFrame>();
            if (_process is null) return (IReadOnlyList<DebugStackFrame>)frames;
            CorDebugThread? thread = null;
            foreach (var t in _process.Threads) { if (t.Id == threadId) { thread = t; break; } }
            if (thread is null) return (IReadOnlyList<DebugStackFrame>)frames;

            var walk = thread.CreateStackWalk();
            var idx = 0;
            while (true)
            {
                // S_FALSE = 当前位置无框架、但栈走仍有效（叶帧常见）——必须继续 TryNext，
                // 当终止会得到 0 帧（冻结态 attach 后读栈全空，2026-10-15 审查实证）。
                var hr = walk.TryGetFrame(out var frame);
                if (hr != HRESULT.S_OK && hr != HRESULT.S_FALSE) break;
                if (hr == HRESULT.S_OK && frame is CorDebugILFrame ilf)
                {
                    try
                    {
                        var rawModule = ilf.Function?.Module?.Name ?? "<unknown>";
                        var moduleName = Path.GetFileName(rawModule); // CorDebugModule.Name 返回全路径，归一化为文件名
                        var token = ilf.FunctionToken.Value;
                        var ip = ilf.IP.pnOffset;
                        frames.Add(new DebugStackFrame(new FrameLocation(moduleName, (int)token, ip), idx++)
                        {
                            // rawModule 为 "<unknown>"（模块不可达）时 resolver 读文件失败返回 null → 展示端降级位置文本
                            TypeName = TryGetTypeName(ilf, rawModule),
                            MethodName = TryGetMethodName(ilf, rawModule),
                        });
                    }
                    catch { /* 帧读取失败跳过 */ }
                }
                if (walk.TryNext() != HRESULT.S_OK) break;
            }
            return (IReadOnlyList<DebugStackFrame>)frames;
        }, ct);

    /// <summary>
    /// 读取指定线程栈顶 IL 帧的局部变量与参数（停顿时调用）。v1：标量/字符串直接渲染；
    /// 对象降级为摘要；名字为空用 slotN。返回 { "exception": [...], "locals": [...], "arguments": [...] }——
    /// exception 节仅在当前线程有在抛异常（first-chance 停点）时存在，合成 $exception 伪变量。
    /// </summary>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<DebugVariable>>> GetVariablesAsync(int threadId, CancellationToken ct = default)
        => PostAsyncResult(() => (IReadOnlyDictionary<string, IReadOnlyList<DebugVariable>>)ReadVariablesForThread(threadId), ct);

    /// <summary>
    /// 按路径读值（P6 表达式读值子集的引擎底座，纯读、无 FuncEval）：rootName 为栈顶帧局部/参数名
    /// （+$exception 伪根，与 GetVariablesAsync 同一来源），segments 逐段字段/索引解引用——
    /// 引擎按段直读绕开 MaxChildren 截断（数组任意下标、深层链都可靠）。失败抛中文提示异常（附段号/类型/可用字段）。
    /// </summary>
    public Task<DebugEvalResult> EvaluatePathAsync(int threadId, string rootName, IReadOnlyList<PathSegment> segments, CancellationToken ct = default)
        => PostAsyncResult(() => ReadPathValue(threadId, rootName, segments), ct);

    /// <summary>
    /// 单次投泵的纯读求值入口（外部 debug_evaluate 底座）：把整个求值（可能多次路径解析）压进**一条**泵命令，
    /// 全部读取落在同一停点快照内——逐段投泵时排在其间的命令（continue/单步等）会改变停点帧。
    /// <paramref name="read"/> 在命令泵 MTA 线程内同步执行，红线同条件求值：只做纯计算 + pathResolver 直读，
    /// 不得再入命令泵/会话（再入=死锁），不得阻塞等待。异常原样冒泡（中文诊断由路径读取给出）。
    /// </summary>
    public Task<DebugEvalResult> EvaluateOnPumpAsync(Func<PathValueResolver, DebugEvalResult> read, CancellationToken ct = default)
        => PostAsyncResult(() => read(ReadPathValue), ct);

    /// <summary>
    /// 按路径写值（W1 debug_set 引擎底座，停顿时有效，命令泵内同步执行）：与 EvaluatePathAsync 同款路径解析，
    /// 定位到末段值对象后按 DebugWriteValue 分派——Null=引用置空 / Scalar=值类型目标按目标元素类型转换写 /
    /// CopyPath=引用重定向到源路径对象。返回写前/写后回显；失败抛中文提示异常（含 readonly/类型/降级）。
    /// 写目标进程内存有崩目标风险（宿主工具面明示），只写读链路已证明可定位的目标。
    /// <para><paramref name="expectedStopSerial"/> 非 null 时校验停点身份：命令排队期间进程已继续/重新停住
    /// （纪元不一致）则拒绝写入并抛 <see cref="DebugPathWriteNotExecutedException"/>，绝不把旧停点的写
    /// 落到新停点的同名目标上。</para>
    /// </summary>
    public Task<DebugWriteResult> SetPathValueAsync(int threadId, string rootName, IReadOnlyList<PathSegment> segments, DebugWriteValue value,
        CancellationToken ct = default, long? expectedStopSerial = null)
        => PostAsyncResult(() =>
        {
            if (expectedStopSerial is { } expected) RequireSameStop(expected, rootName, segments);
            return WritePathValue(threadId, rootName, segments, value);
        }, ct);

    /// <summary>
    /// 停点身份校验（写值命令入口，泵内）：当前纪元与采集时不一致即拒绝——命令与 continue/单步同时排队时，
    /// 泵会先执行那边、再处理新停点事件，写命令此处的比对是唯一的拦截点（宿主侧投递前检查只是乐观快照）。
    /// </summary>
    private void RequireSameStop(long expectedStopSerial, string rootName, IReadOnlyList<PathSegment> segments)
    {
        var current = StopSerial;
        if (current != expectedStopSerial)
            throw new DebugPathWriteNotExecutedException(Describe(rootName, segments), expectedStopSerial, current);
    }

    /// <summary>GetVariablesAsync 的同步实现（命令泵 MTA 线程内调用；P5 trace 快照路径复用）。</summary>
    private IReadOnlyDictionary<string, IReadOnlyList<DebugVariable>> ReadVariablesForThread(int threadId)
    {
        var result = new Dictionary<string, IReadOnlyList<DebugVariable>>();
        if (_process is null) return result;

        CorDebugThread? thread = null;
        foreach (var t in _process.Threads) { if (t.Id == threadId) { thread = t; break; } }
        if (thread is null) return result;

            // 异常停点：合成 $exception 首节（类型全名+Message 展示；children 走现有一级展开，读不出的成员诚实标注）
            var exceptionSection = TryReadExceptionVariable(thread);
            if (exceptionSection is not null)
                result["exception"] = exceptionSection;

            result["locals"] = new List<DebugVariable>();
            result["arguments"] = new List<DebugVariable>();

            if (thread.ActiveFrame is not CorDebugILFrame ilf) return result;

            // 符号名解析：参数名取 DLL 元数据 Param 表，局部名取模块旁 PDB（缺失则保持 slot 展示）
            string?[] argNames = [], localNames = [];
            var top = ReadTopFrame(thread);
            if (top is not null)
            {
                var modulePath = _breakpoints.GetModulePath(top.ModuleName);
                if (modulePath is not null)
                {
                    var names = SymbolNameResolver.Resolve(modulePath, top.MethodToken);
                    argNames = names.ArgNames;
                    localNames = names.LocalNames;
                }
            }

            try
            {
                var locals = new List<DebugVariable>();
                var localValues = ilf.LocalVariables;
                for (var i = 0; i < localValues.Length; i++)
                {
                    try
                    {
                        var name = i < localNames.Length ? localNames[i] : null;
                        locals.Add(new DebugVariable(name, i, ReadValue(localValues[i], expand: true), IsArgument: false));
                    }
                    catch { /* 单变量读取失败跳过 */ }
                }
                result["locals"] = locals;
            }
            catch { /* 局部变量读取失败 */ }

            try
            {
                var args = new List<DebugVariable>();
                var argValues = ilf.Arguments;
                for (var i = 0; i < argValues.Length; i++)
                {
                    try
                    {
                        var name = i < argNames.Length ? argNames[i] : null;
                        args.Add(new DebugVariable(name, i, ReadValue(argValues[i], expand: true), IsArgument: true));
                    }
                    catch { /* 单参数读取失败跳过 */ }
                }
                result["arguments"] = args;
            }
            catch { /* 参数读取失败 */ }

        return result;
    }

    /// <summary>停点变量上限条数（对象/数组展开 children 的截断阈值）。</summary>
    private const int MaxChildren = 32;

    /// <summary>
    /// 合成 $exception 伪变量（异常停点专有）：展示「类型全名: Message」（Message 读不出则只给类型名，诚实降级），
    /// children 走现有一级字段展开。当前线程无在抛异常（CurrentException 为空）返回 null。
    /// </summary>
    private List<DebugVariable>? TryReadExceptionVariable(CorDebugThread thread)
    {
        try
        {
            var excValue = thread.CurrentException;
            if (excValue is null) return null;
            var info = ReadCurrentExceptionInfo(excValue);
            var expanded = ReadValue(excValue, expand: true);
            var display = info?.TypeName ?? "<unknown>";
            var message = info?.Message;
            if (!string.IsNullOrEmpty(message)) display += $": {message}";
            return [new DebugVariable("$exception", -1, expanded with { Display = display }, IsArgument: false)];
        }
        catch { return null; }
    }

    /// <summary>
    /// 读在抛异常的概况（类型全名 + Message，展示路径）。类型名经 TypeNameResolver（解析失败降级 token 文本）；
    /// Message 复用严格读取（读不出返回 null——展示端按无消息降级）。
    /// 进程同步态调用。
    /// </summary>
    internal (string TypeName, string? Message)? ReadCurrentExceptionInfo(CorDebugValue excValue)
    {
        try
        {
            var typeName = "<unknown>";
            try
            {
                var cls = excValue.ExactType?.Class;
                if (cls is not null && cls.Module?.Name is { } modulePath)
                    typeName = TypeNameResolver.Resolve(modulePath, (int)cls.Token.Value) ?? $"token 0x{cls.Token.Value:x8}";
            }
            catch { /* 类型名解析失败保持 <unknown> */ }
            return (typeName, ReadExceptionMessageDetailed(excValue).Message);
        }
        catch { return null; }
    }

    /// <summary>
    /// 读异常回调证据（Phase 04，回调停点内命令泵线程调用）：类型全名 + _message 字段消息 + 显式错误。
    /// 与展示路径分离的**唯一严格读取源**：CurrentException/类型/消息任一步失败都以 Error 如实上报，
    /// 不吞错、不伪称 empty（消费方按 EvidenceError 判定证据可用性）。
    /// </summary>
    internal ExceptionEvidence ReadExceptionEvidence(CorDebugThread thread)
    {
        CorDebugValue excValue;
        try
        {
            excValue = thread.CurrentException;
        }
        catch (Exception ex)
        {
            return new ExceptionEvidence(ExceptionEvidence.UnavailableType, null,
                $"当前阶段读取 CurrentException 失败：{ex.GetType().Name}: {ex.Message}");
        }
        if (excValue is null)
            return new ExceptionEvidence(ExceptionEvidence.UnavailableType, null,
                "当前阶段未返回异常对象（CurrentException 为 null）");

        var typeName = "<unknown>";
        string? typeError = null;
        try
        {
            var cls = excValue.ExactType?.Class;
            if (cls is not null && cls.Module?.Name is { } modulePath)
                typeName = TypeNameResolver.Resolve(modulePath, (int)cls.Token.Value) ?? $"token 0x{cls.Token.Value:x8}";
            else
                typeError = "异常对象类型元数据不可用（ExactType/Class/Module 缺失）";
        }
        catch (Exception ex) { typeError = $"类型名解析失败：{ex.GetType().Name}: {ex.Message}"; }

        var (message, messageError) = ReadExceptionMessageDetailed(excValue);
        var error = typeError is null ? messageError : messageError is null ? typeError : $"{typeError}；{messageError}";
        return new ExceptionEvidence(typeName, message, error);
    }

    /// <summary>
    /// 观察/事件证据的 _message 读取上限（字符）：证据只供事件 payload/展示，超限不搬运任意大字符串，
    /// 显式报因交消费方按 EvidenceError 降级。显式变量读取（debug_variables/evaluate）不受此限。
    /// </summary>
    internal const int MaxEvidenceMessageChars = 8192;

    /// <summary>
    /// 读异常对象的 _message 字段字符串（严格版：区分「真实无消息」与「读取失败」）。
    /// _message 声明在 System.Exception，派生异常类自身通常无此字段——沿运行时基类链（CorDebugType.Base）
    /// 逐层找声明类再 GetFieldValue；字段值是字符串引用，解引用读内容；引用地址为 0 = 字段本身为 null（真实无消息）。
    /// 消息长度超过 <see cref="MaxEvidenceMessageChars"/> 时不读内容、以 Error 报因（防任意大字符串进事件）。
    /// </summary>
    private static (string? Message, string? Error) ReadExceptionMessageDetailed(CorDebugValue excValue)
    {
        try
        {
            if (excValue is not CorDebugReferenceValue r)
                return (null, "异常对象不是引用值，无法读取 _message");
            CorDebugObjectValue? obj;
            try { obj = r.Dereference() as CorDebugObjectValue; }
            catch (Exception ex) { return (null, $"异常对象解引用失败：{ex.GetType().Name}: {ex.Message}"); }
            if (obj is null) return (null, "异常对象解引用后不是对象值，无法读取 _message");

            string? lastLevelError = null;
            for (var t = obj.ExactType; t is not null; t = t.Base)
            {
                try
                {
                    var cls = t.Class;
                    var modulePath = cls.Module?.Name;
                    if (string.IsNullOrEmpty(modulePath)) continue;
                    var field = ReadFieldTokens(modulePath!, (int)cls.Token.Value).FirstOrDefault(f => f.Name == "_message");
                    if (field.Name is null) continue; // 本层未声明 _message：向基类继续
                    // 字段值是 string 引用（CorDebugReferenceValue），解引用才是 CorDebugStringValue
                    if (obj.GetFieldValue(cls.Raw, new mdFieldDef((uint)field.Token)) is not CorDebugReferenceValue fr)
                        return (null, "_message 字段不是引用值，无法读取");
                    if (fr.Value == IntPtr.Zero) return (null, null); // 字段为 null：真实无消息（非读取失败）
                    if (fr.Dereference() is CorDebugStringValue s)
                    {
                        if (s.Length > MaxEvidenceMessageChars)
                            return (null, $"_message 长度 {s.Length} 字符，超过证据读取上限 {MaxEvidenceMessageChars} 字符，未读取内容");
                        return (s.GetString(s.Length), null);
                    }
                    return (null, "_message 字段不是字符串，无法读取");
                }
                catch (Exception ex) { lastLevelError = $"读取 _message 失败（{ex.GetType().Name}: {ex.Message}）"; } // 向基类继续
            }
            return (null, lastLevelError ?? "_message 字段未在基类链中找到");
        }
        catch (Exception ex) { return (null, $"读取异常消息时出错：{ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>CorDebugValue → DebugValue（顶层变量：展开对象/数组一级成员）。进程同步态调用。</summary>
    private static DebugValue ReadValue(CorDebugValue value)
        => ReadValue(value, expand: false);

    /// <summary>CorDebugValue → DebugValue。expand=true 时对象/数组展开一级 children（不再递归，天然防环）。</summary>
    private static DebugValue ReadValue(CorDebugValue value, bool expand)
    {
        try
        {
            switch (value)
            {
                case CorDebugStringValue s:
                    return DebugValue.Scalar($"\"{s.GetString(s.Length)}\"");
                case CorDebugGenericValue g:
                    return DebugValue.Scalar(ReadGeneric(g));
                case CorDebugReferenceValue r when r.IsNull:
                    return DebugValue.Scalar("null");
                case CorDebugArrayValue a when expand:
                    return ReadArrayValue(a);
                case CorDebugReferenceValue r when expand:
                    return ReadReferenceExpanded(r);
                case CorDebugReferenceValue r:
                    return ReadReferenceShallow(r);
                default:
                    return DebugValue.Summary("value", value.Type.ToString());
            }
        }
        catch (Exception ex)
        {
            return DebugValue.Summary("error", $"<读取失败:{ex.Message}>");
        }
    }

    /// <summary>引用浅读（children 内不再展开）：指向字符串则读出内容（字符串便宜且无递归风险），其余引用给摘要。</summary>
    private static DebugValue ReadReferenceShallow(CorDebugReferenceValue r)
    {
        try
        {
            if (r.Dereference() is CorDebugStringValue s)
                return DebugValue.Scalar($"\"{s.GetString(s.Length)}\"");
        }
        catch { /* 解引用失败走摘要 */ }
        return DebugValue.Summary("reference", $"0x{r.Value.Value:x} → <object>");
    }

    /// <summary>引用展开一级：解引用后按 数组/对象 呈现成员（children 不再递归）。</summary>
    private static DebugValue ReadReferenceExpanded(CorDebugReferenceValue r)
    {
        var deref = r.Dereference();
        if (deref is null) return DebugValue.Scalar("null");
        if (deref is CorDebugArrayValue arr) return ReadArrayValue(arr);
        if (deref is CorDebugObjectValue obj) return ReadObjectValue(obj);
        return ReadValue(deref); // 装箱标量等
    }

    /// <summary>对象展开：字段清单取自模块元数据（同名一级），字段值经 GetFieldValue；静态字段跳过。</summary>
    private static DebugValue ReadObjectValue(CorDebugObjectValue obj)
    {
        var cls = obj.Class;
        var modulePath = cls.Module?.Name;
        if (string.IsNullOrEmpty(modulePath))
            return DebugValue.Summary("object", "<unknown>");
        var fields = ReadFieldTokens(modulePath!, (int)cls.Token.Value);
        var children = new List<DebugVariable>();
        foreach (var (name, fieldToken) in fields.Take(MaxChildren))
        {
            try
            {
                var fv = obj.GetFieldValue(cls.Raw, new mdFieldDef((uint)fieldToken));
                children.Add(new DebugVariable(name, -1, ReadValue(fv), IsArgument: false));
            }
            catch (Exception ex)
            {
                children.Add(new DebugVariable(name, -1, DebugValue.Summary("error", $"<读取失败:{ex.Message}>"), IsArgument: false));
            }
        }
        var display = fields.Count > MaxChildren
            ? $"字段 {fields.Count} 个（前 {MaxChildren}）"
            : $"{fields.Count} 字段";
        return DebugValue.Object(display, children);
    }

    /// <summary>数组展开：按线性位置取前 N 个元素。</summary>
    private static DebugValue ReadArrayValue(CorDebugArrayValue arr)
    {
        var total = arr.Count;
        var n = Math.Min(total, MaxChildren);
        var children = new List<DebugVariable>();
        for (var i = 0; i < n; i++)
        {
            try
            {
                children.Add(new DebugVariable($"[{i}]", -1, ReadValue(arr.GetElementAtPosition(i)), IsArgument: false));
            }
            catch (Exception ex)
            {
                children.Add(new DebugVariable($"[{i}]", -1, DebugValue.Summary("error", $"<读取失败:{ex.Message}>"), IsArgument: false));
            }
        }
        var display = $"长度 {total}" + (total > n ? $"（前 {n}）" : "");
        return DebugValue.Object(display, children);
    }

    /// <summary>实例字段清单（名字 + mdFieldDef token）：模块元数据 TypeDefinition → Fields（静态字段跳过）。</summary>
    private static List<(string Name, int Token)> ReadFieldTokens(string modulePath, int classToken)
    {
        using var fs = File.OpenRead(modulePath);
        using var pe = new System.Reflection.PortableExecutable.PEReader(fs);
        var mr = pe.GetMetadataReader();
        var td = mr.GetTypeDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.TypeDefinitionHandle(classToken));
        var list = new List<(string Name, int Token)>();
        foreach (var fh in td.GetFields())
        {
            var f = mr.GetFieldDefinition(fh);
            if (!f.Attributes.HasFlag(System.Reflection.FieldAttributes.Static))
                list.Add((mr.GetString(f.Name), System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(fh)));
        }
        return list;
    }

    private static string ReadGeneric(CorDebugGenericValue g)
    {
        var size = g.Size;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            g.GetValue(buf);
            var bytes = new byte[size];
            Marshal.Copy(buf, bytes, 0, size);
            return g.Type switch
            {
                CorElementType.I1 => ((sbyte)bytes[0]).ToString(),
                CorElementType.U1 or CorElementType.Boolean => bytes[0].ToString(),
                CorElementType.I2 => BitConverter.ToInt16(bytes).ToString(),
                CorElementType.U2 or CorElementType.Char => BitConverter.ToUInt16(bytes).ToString(),
                CorElementType.I4 => BitConverter.ToInt32(bytes).ToString(),
                CorElementType.U4 => BitConverter.ToUInt32(bytes).ToString(),
                CorElementType.I8 => BitConverter.ToInt64(bytes).ToString(),
                CorElementType.U8 => BitConverter.ToUInt64(bytes).ToString(),
                CorElementType.R4 => BitConverter.ToSingle(bytes).ToString(),
                CorElementType.R8 => BitConverter.ToDouble(bytes).ToString(),
                _ => $"<{size}字节>",
            };
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // ---- 表达式路径求值（P6；命令泵内纯读，全部异常带中文可诊断提示） ----

    /// <summary>求值中间态：进程内原始值，或引擎合成的标量（如字符串索引出的单字符字符串）。</summary>
    private abstract record EvalValue
    {
        public sealed record Raw(CorDebugValue Value) : EvalValue;
        public sealed record ScalarObj(object Value, string Display, string TypeName) : EvalValue;
    }

    /// <summary>路径求值主体：线程查找 + 解析到末段 + 转结果。</summary>
    private DebugEvalResult ReadPathValue(int threadId, string rootName, IReadOnlyList<PathSegment> segments)
    {
        if (_process is null) throw new InvalidOperationException("无被调试进程。");
        var thread = FindThread(threadId) ?? throw new InvalidOperationException($"找不到线程 threadId={threadId}。");
        return ToEvalResult(ResolvePathValue(thread, rootName, segments));
    }

    /// <summary>按线程 id 找线程（命令泵/回调线程共用；读/写路径复用的线程定位）。</summary>
    private CorDebugThread? FindThread(int threadId)
    {
        if (_process is null) return null;
        foreach (var t in _process.Threads) { if (t.Id == threadId) return t; }
        return null;
    }

    /// <summary>
    /// 路径解析到末段求值中间态（读/写共用底座，不含 ToEvalResult 转换）：根解析 + 逐段解引用
    /// （段号从 1 计，报错定位到段）。进程须已停住（调用方保证：停点态 / 泵内同一停住现场）。
    /// </summary>
    private EvalValue ResolvePathValue(CorDebugThread thread, string rootName, IReadOnlyList<PathSegment> segments)
    {
        if (segments.Count > PathSegment.MaxSegments)
            throw new InvalidOperationException($"路径段数 {segments.Count} 超上限 {PathSegment.MaxSegments}（防失控长链）。");
        EvalValue current = new EvalValue.Raw(FindRootValue(thread, rootName));
        for (var i = 0; i < segments.Count; i++)
        {
            current = segments[i] switch
            {
                PathSegment.Field f => ReadFieldSegment(current, i + 1, f.Name),
                PathSegment.Index idx => ReadIndexSegment(current, i + 1, idx.Position),
                _ => throw new InvalidOperationException("不支持的路径段类型。"),
            };
        }
        return current;
    }

    /// <summary>根解析：$exception 伪根 → locals/arguments 按名匹配（与 GetVariablesAsync 同源）→ slotN 回退。</summary>
    private CorDebugValue FindRootValue(CorDebugThread thread, string rootName)
    {
        if (rootName.Equals("$exception", StringComparison.OrdinalIgnoreCase))
        {
            // CurrentException 无在抛异常时返回 S_FALSE（ClrDebug 抛 DebugException），与 P2 TryReadExceptionVariable 同款兜住
            CorDebugValue? exc = null;
            try { exc = thread.CurrentException; } catch { /* 无在抛异常 */ }
            if (exc is null) throw new InvalidOperationException("当前线程无在抛异常，$exception 不可用（仅在异常停点有效）。");
            return exc;
        }
        if (thread.ActiveFrame is not CorDebugILFrame ilf)
            throw new InvalidOperationException($"栈顶非 IL 帧，无法解析变量「{rootName}」。");

        // 名字来源与 ReadVariablesForThread 同一管线：参数名取元数据、局部名取 PDB（缺失时 debug_frame 以 slotN 展示）
        string?[] argNames = [], localNames = [];
        var top = ReadTopFrame(thread);
        if (top is not null)
        {
            var modulePath = _breakpoints.GetModulePath(top.ModuleName);
            if (modulePath is not null)
            {
                var names = SymbolNameResolver.Resolve(modulePath, top.MethodToken);
                argNames = names.ArgNames;
                localNames = names.LocalNames;
            }
        }

        var args = ilf.Arguments;
        var locals = ilf.LocalVariables;
        var hit = MatchNamed(args, argNames, rootName) ?? MatchNamed(locals, localNames, rootName);
        if (hit is null && rootName.StartsWith("slot", StringComparison.OrdinalIgnoreCase) && int.TryParse(rootName[4..], out var slot))
        {
            if (slot >= 0 && slot < locals.Length) hit = locals[slot];
            else if (slot >= 0 && slot < args.Length) hit = args[slot];
        }
        if (hit is not null) return hit;

        var available = new List<string>();
        for (var i = 0; i < argNames.Length; i++) available.Add(argNames[i] ?? $"slot{i}");
        for (var i = 0; i < localNames.Length; i++) available.Add(localNames[i] ?? $"slot{i}");
        available.Add("$exception");
        throw new InvalidOperationException($"栈顶帧无变量「{rootName}」（可用：{string.Join(", ", available)}）。");
    }

    /// <summary>按名匹配槽位值：先精确后忽略大小写（两轮），防错名大小写抢命中。</summary>
    private static CorDebugValue? MatchNamed(CorDebugValue[] values, string?[] names, string rootName)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < values.Length && i < names.Length; i++)
            {
                var name = names[i];
                if (name is null) continue;
                var equals = pass == 0
                    ? string.Equals(name, rootName, StringComparison.Ordinal)
                    : string.Equals(name, rootName, StringComparison.OrdinalIgnoreCase);
                if (equals) return values[i];
            }
        }
        return null;
    }

    /// <summary>字段段：解引用定位对象 → 全基类链实例字段中按 约定降级候选 找名 → GetFieldValue。</summary>
    private static EvalValue ReadFieldSegment(EvalValue current, int segNo, string fieldName)
    {
        var segText = $".{fieldName}";
        var raw = current switch
        {
            EvalValue.Raw r => r.Value,
            _ => throw new InvalidOperationException($"第 {segNo} 段 {segText}：标量值无字段可取。"),
        };
        var obj = DerefToObject(raw, segNo, segText);
        var fields = EnumerateInstanceFields(obj);
        foreach (var candidate in FieldCandidateNames(fieldName))
        {
            var hit = fields.FirstOrDefault(f => string.Equals(f.Name, candidate, StringComparison.Ordinal));
            if (hit.Name is not null)
                return new EvalValue.Raw(obj.GetFieldValue(hit.DeclaringClass.Raw, new mdFieldDef((uint)hit.Token)));
        }
        var names = string.Join(", ", fields.Select(f => f.Name).Distinct());
        throw new InvalidOperationException(
            $"第 {segNo} 段 {segText}：{TypeNameOfObject(obj)} 无此字段（属性不可直接读；可用字段：{names}）。");
    }

    /// <summary>属性约定降级候选：X → _x → _X → &lt;X&gt;k__BackingField（spec §4，顺序固定）。</summary>
    private static IEnumerable<string> FieldCandidateNames(string name)
    {
        yield return name;
        if (name.Length > 0)
        {
            yield return "_" + char.ToLowerInvariant(name[0]) + name[1..];
            yield return "_" + name;
        }
        yield return $"<{name}>k__BackingField";
    }

    /// <summary>实例字段全链清单（ExactType → Base 逐层，同名以最派生为准；静态字段 ReadFieldTokens 已排除）。</summary>
    private static List<(CorDebugClass DeclaringClass, string Name, int Token)> EnumerateInstanceFields(CorDebugObjectValue obj)
    {
        var list = new List<(CorDebugClass, string, int)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var t = obj.ExactType; t is not null; t = t.Base)
        {
            try
            {
                var cls = t.Class;
                var modulePath = cls.Module?.Name;
                if (string.IsNullOrEmpty(modulePath)) continue;
                foreach (var f in ReadFieldTokens(modulePath!, (int)cls.Token.Value))
                    if (seen.Add(f.Name))
                        list.Add((cls, f.Name, f.Token));
            }
            catch { /* 本层元数据读取失败：向基类继续 */ }
        }
        return list;
    }

    /// <summary>索引段：数组任意下标（GetElementAtPosition，绕开 MaxChildren 截断）；字符串索引得单字符字符串。</summary>
    private static EvalValue ReadIndexSegment(EvalValue current, int segNo, int index)
    {
        // 引擎合成的标量（单字符字符串）也可继续索引
        if (current is EvalValue.ScalarObj s)
        {
            if (s.Value is string text)
            {
                if (index < 0 || index >= text.Length)
                    throw new InvalidOperationException($"第 {segNo} 段 [{index}]：字符串索引越界（长度 {text.Length}，有效 0-{text.Length - 1}）。");
                var next = text[index].ToString();
                return new EvalValue.ScalarObj(next, $"\"{next}\"", "System.String");
            }
            throw new InvalidOperationException($"第 {segNo} 段 [{index}]：仅数组/字符串支持索引。");
        }

        var v = ((EvalValue.Raw)current).Value;
        if (v is CorDebugReferenceValue r)
        {
            if (r.IsNull) throw new InvalidOperationException($"第 {segNo} 段 [{index}]：对象为 null，无法索引。");
            v = r.Dereference() ?? throw new InvalidOperationException($"第 {segNo} 段 [{index}]：解引用失败。");
        }
        switch (v)
        {
            case CorDebugArrayValue arr:
            {
                if (arr.Rank != 1)
                    throw new InvalidOperationException($"第 {segNo} 段 [{index}]：多维数组 v1 不支持（Rank={arr.Rank}），建议取一维数组或对象字段。");
                var total = arr.Count;
                if (index < 0 || index >= total)
                    throw new InvalidOperationException($"第 {segNo} 段 [{index}]：索引越界（长度 {total}，有效 0-{total - 1}）。");
                return new EvalValue.Raw(arr.GetElementAtPosition(index));
            }
            case CorDebugStringValue str:
            {
                var text = str.GetString(str.Length);
                if (index < 0 || index >= text.Length)
                    throw new InvalidOperationException($"第 {segNo} 段 [{index}]：字符串索引越界（长度 {text.Length}，有效 0-{text.Length - 1}）。");
                var ch = text[index].ToString();
                return new EvalValue.ScalarObj(ch, $"\"{ch}\"", "System.String");
            }
            default:
                throw new InvalidOperationException(
                    $"第 {segNo} 段 [{index}]：仅数组/字符串支持索引（当前 {ResolveValueTypeName(v) ?? "<未知类型>"}）；List 等集合请取内部字段再索引（如 _items[0]）。");
        }
    }

    /// <summary>取字段前定位对象值：解引用 + null/数组/字符串/标量的诚实诊断（segNo/segText 供报错定位到段）。</summary>
    private static CorDebugObjectValue DerefToObject(CorDebugValue current, int segNo, string segText)
    {
        var v = current;
        if (v is CorDebugReferenceValue r)
        {
            if (r.IsNull) throw new InvalidOperationException($"第 {segNo} 段 {segText}：对象为 null，无法取成员。");
            v = r.Dereference() ?? throw new InvalidOperationException($"第 {segNo} 段 {segText}：解引用失败。");
        }
        switch (v)
        {
            case CorDebugObjectValue obj:
                return obj;
            case CorDebugArrayValue:
                throw new InvalidOperationException($"第 {segNo} 段 {segText}：数组无字段，取元素请用 [n] 索引。");
            case CorDebugStringValue:
                throw new InvalidOperationException(
                    $"第 {segNo} 段 {segText}：字符串不支持成员访问（Length 亦不支持），可用 [n] 取单字符或经 debug_frame 查看整体。");
            default:
                throw new InvalidOperationException($"第 {segNo} 段 {segText}：{ResolveValueTypeName(v) ?? "<未知类型>"} 为标量值，无字段可取。");
        }
    }

    /// <summary>终值 → DebugEvalResult：Display/Children 复用 ReadValue(expand:true)（与 debug_frame 同款），Kind/ScalarValue 供比较与布尔判定。</summary>
    private static DebugEvalResult ToEvalResult(EvalValue value)
        => value switch
        {
            EvalValue.ScalarObj s => new DebugEvalResult(s.Display, s.TypeName, DebugEvalKind.Scalar, null, s.Value),
            EvalValue.Raw raw => RawToResult(raw.Value),
            _ => new DebugEvalResult("<未知>", null, DebugEvalKind.Object, null, null),
        };

    private static DebugEvalResult RawToResult(CorDebugValue value)
    {
        var rendered = ReadValue(value, expand: true);
        switch (value)
        {
            case CorDebugStringValue s:
                return new DebugEvalResult(rendered.Display, "System.String", DebugEvalKind.Scalar, null, s.GetString(s.Length));
            case CorDebugGenericValue g:
                return new DebugEvalResult(rendered.Display, ResolveValueTypeName(value) ?? MapElementTypeName(g.Type), DebugEvalKind.Scalar, null, ReadScalarRaw(g));
            case CorDebugReferenceValue r when r.IsNull:
                return new DebugEvalResult("null", ResolveValueTypeName(value), DebugEvalKind.Null, null, null);
            case CorDebugReferenceValue r:
                return DerefToResult(r);
            case CorDebugArrayValue:
                return new DebugEvalResult(rendered.Display, null, DebugEvalKind.Array, rendered.Children, null);
            default: // 对象/结构体终值
                return new DebugEvalResult(rendered.Display, ResolveValueTypeName(value), DebugEvalKind.Object, rendered.Children, null);
        }
    }

    private static DebugEvalResult DerefToResult(CorDebugReferenceValue r)
    {
        var rendered = ReadValue(r, expand: true); // 引用展开：字符串引号内容 / 数组 长度+children / 对象 字段+children
        var deref = r.Dereference();
        if (deref is CorDebugStringValue s)
            return new DebugEvalResult(rendered.Display, "System.String", DebugEvalKind.Scalar, null, s.GetString(s.Length));
        if (deref is CorDebugArrayValue)
            return new DebugEvalResult(rendered.Display, null, DebugEvalKind.Array, rendered.Children, null);
        if (deref is CorDebugGenericValue boxed) // 装箱标量
            return new DebugEvalResult(rendered.Display, ResolveValueTypeName(deref) ?? MapElementTypeName(boxed.Type), DebugEvalKind.Scalar, null, ReadScalarRaw(boxed));
        return new DebugEvalResult(rendered.Display, ResolveValueTypeName(r) ?? ResolveValueTypeName(deref), DebugEvalKind.Object, rendered.Children, null);
    }

    /// <summary>泛型值的标量原始值（bool/char/整型/浮点；非基元类型返回 null）。</summary>
    private static object? ReadScalarRaw(CorDebugGenericValue g)
    {
        var size = g.Size;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            g.GetValue(buf);
            var bytes = new byte[size];
            Marshal.Copy(buf, bytes, 0, size);
            return g.Type switch
            {
                CorElementType.Boolean => bytes[0] != 0,
                CorElementType.Char => (char)BitConverter.ToUInt16(bytes),
                CorElementType.I1 => (sbyte)bytes[0],
                CorElementType.U1 => bytes[0],
                CorElementType.I2 => BitConverter.ToInt16(bytes),
                CorElementType.U2 => BitConverter.ToUInt16(bytes),
                CorElementType.I4 => BitConverter.ToInt32(bytes),
                CorElementType.U4 => BitConverter.ToUInt32(bytes),
                CorElementType.I8 => BitConverter.ToInt64(bytes),
                CorElementType.U8 => BitConverter.ToUInt64(bytes),
                CorElementType.R4 => BitConverter.ToSingle(bytes),
                CorElementType.R8 => BitConverter.ToDouble(bytes),
                _ => null,
            };
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>值 → 类型全名（ExactType 经 TypeNameResolver；失败返回 null 由调用方降级）。</summary>
    private static string? ResolveValueTypeName(CorDebugValue value)
    {
        try
        {
            var cls = value.ExactType?.Class;
            if (cls is null) return null;
            var modulePath = cls.Module?.Name;
            if (string.IsNullOrEmpty(modulePath)) return null;
            return TypeNameResolver.Resolve(modulePath!, (int)cls.Token.Value);
        }
        catch { return null; }
    }

    private static string TypeNameOfObject(CorDebugObjectValue obj) => ResolveValueTypeName(obj) ?? "<未知类型>";

    /// <summary>CorElementType → BCL 类型名（TypeNameResolver 失败时的降级映射）。</summary>
    private static string? MapElementTypeName(CorElementType t) => t switch
    {
        CorElementType.Boolean => "System.Boolean",
        CorElementType.Char => "System.Char",
        CorElementType.I1 => "System.SByte",
        CorElementType.U1 => "System.Byte",
        CorElementType.I2 => "System.Int16",
        CorElementType.U2 => "System.UInt16",
        CorElementType.I4 => "System.Int32",
        CorElementType.U4 => "System.UInt32",
        CorElementType.I8 => "System.Int64",
        CorElementType.U8 => "System.UInt64",
        CorElementType.R4 => "System.Single",
        CorElementType.R8 => "System.Double",
        _ => null,
    };

    // ---- 对象树深读（D1 debug_object；命令泵内纯读。路径定位复用 P6 链，递归受 depth 预算 + 沿路径地址防环 + 每层 limit） ----

    /// <summary>debug_object 展开深度上限（防失控长链；同 DebugMCP maxDepth）。</summary>
    public const int MaxDrillDepth = 6;

    /// <summary>
    /// 按路径定位对象/数组并做受控递归展开（D1 debug_object 引擎底座，停顿时有效，命令泵内同步执行）：
    /// 路径复用 P6 文法（rootName 为栈顶帧局部/参数名 + $exception 伪根，segments 逐段字段/索引），
    /// 终值必须是对象/数组——null 引用/标量/字符串抛中文「不是对象/数组」提示；children 沿引用递归展开到
    /// depth 层（1-MaxDrillDepth 钳制），每层字段/元素上限 limit（1-128 钳制），同路径环输出 &lt;cyclic&gt; 占位。
    /// </summary>
    public Task<DebugValue> ReadObjectAtPathAsync(int threadId, string rootName, IReadOnlyList<PathSegment> segments,
        int depth, int limit = 32, CancellationToken ct = default)
        => PostAsyncResult(() => ReadObjectAtPath(threadId, rootName, segments, depth, limit), ct);

    private DebugValue ReadObjectAtPath(int threadId, string rootName, IReadOnlyList<PathSegment> segments, int depth, int limit)
    {
        if (_process is null) throw new InvalidOperationException("无被调试进程。");
        var d = Math.Clamp(depth, 1, MaxDrillDepth);
        var lim = Math.Clamp(limit, 1, 128);
        var thread = FindThread(threadId) ?? throw new InvalidOperationException($"找不到线程 threadId={threadId}。");
        var raw = ResolvePathValue(thread, rootName, segments);   // P6 定位（含 $exception/字段/下标）
        if (raw is not EvalValue.Raw r)
            throw new InvalidOperationException("路径终值不可展开（字符串索引单字符等合成标量）。");
        var value = ValidateExpandable(r.Value, rootName, segments);  // 终值必须是对象/数组（2026-09-09 审查修正）
        var visited = new HashSet<ulong>();                       // 引用地址集合：防环（沿路径，finally remove）
        return value is CorDebugObjectValue obj ? ExpandObject(obj, d, visited, lim)
             : value is CorDebugArrayValue arr ? ExpandArray(arr, d, visited, lim)
             : throw new InvalidOperationException("该路径不是对象/数组（当前为标量/字符串/null），请给对象或数组路径。");
    }

    /// <summary>解引用并校验：null 引用 / 标量 / 字符串 → 中文报错；返回可展开对象/数组。</summary>
    private static CorDebugValue ValidateExpandable(CorDebugValue target, string rootName, IReadOnlyList<PathSegment> segments)
    {
        if (target is CorDebugReferenceValue rr && rr.IsNull)
            throw new InvalidOperationException($"路径 {Describe(rootName, segments)} 为 null（不是对象/数组）——请给对象或数组路径。");
        var deref = target is CorDebugReferenceValue r2 ? r2.Dereference() : target;
        return deref switch
        {
            CorDebugObjectValue or CorDebugArrayValue => deref!,
            CorDebugStringValue => throw new InvalidOperationException(
                $"路径 {Describe(rootName, segments)} 是字符串（不是对象/数组）——请给对象或数组路径（或取其字段/索引）。"),
            _ => throw new InvalidOperationException(
                $"路径 {Describe(rootName, segments)} 不是对象/数组（当前为标量）——请给对象或数组路径。"),
        };
    }

    private static DebugValue ExpandObject(CorDebugObjectValue obj, int depth, HashSet<ulong> visited, int limit)
    {
        var fields = EnumerateInstanceFields(obj);
        var shown = fields.Take(limit).ToList();
        var children = new List<DebugVariable>();
        foreach (var (cls, name, token) in shown)
        {
            try
            {
                var fv = obj.GetFieldValue(cls.Raw, new mdFieldDef((uint)token));
                children.Add(new DebugVariable(name, -1,
                    depth <= 1 ? ReadValue(fv) : ExpandNode(fv, depth - 1, visited, limit), IsArgument: false));
            }
            catch (Exception ex) { children.Add(new DebugVariable(name, -1, DebugValue.Summary("error", $"<读取失败:{ex.Message}>"), IsArgument: false)); }
        }
        var display = fields.Count > shown.Count ? $"字段 {fields.Count} 个（前 {shown.Count}）" : $"{children.Count} 字段";
        return DebugValue.Object(display, children);
    }

    private static DebugValue ExpandArray(CorDebugArrayValue arr, int depth, HashSet<ulong> visited, int limit)
    {
        // rank=1 线性取前 limit 元素；元素为引用/对象时沿 ExpandNode 继续（depth-1）；标量元素浅读
        if (arr.Rank != 1)
            return DebugValue.Summary("array", $"多维数组 Rank={arr.Rank} v1 不展开（可用 debug_evaluate [i] 直读）");
        var children = new List<DebugVariable>();
        var total = arr.Count;
        for (var i = 0; i < total && children.Count < limit; i++)
        {
            try
            {
                var el = arr.GetElementAtPosition(i);
                children.Add(new DebugVariable($"[{i}]", -1,
                    depth <= 1 ? ReadValue(el) : ExpandNode(el, depth - 1, visited, limit), IsArgument: false));
            }
            catch (Exception ex) { children.Add(new DebugVariable($"[{i}]", -1, DebugValue.Summary("error", $"<读取失败:{ex.Message}>"), IsArgument: false)); }
        }
        var display = total > children.Count ? $"数组 {total} 项（前 {children.Count}）" : $"数组 {total} 项";
        return DebugValue.Array(display, children);
    }

    private static DebugValue ExpandNode(CorDebugValue value, int depth, HashSet<ulong> visited, int limit)
    {
        // 不再无条件先浅读（避免每层重复展开）；default 叶（标量/字符串）按需浅读
        switch (value)
        {
            case CorDebugReferenceValue r when r.IsNull:
                return DebugValue.Summary("null", "null");
            case CorDebugReferenceValue r:
            {
                var address = r.Value.Value;                       // 被引用对象地址（CORDB_ADDRESS.Value，ClrDebug 0.4.2）
                if (!visited.Add(address)) return DebugValue.Summary("cyclic", "<cyclic>"); // 环：占位不再下钻
                try
                {
                    var deref = r.Dereference() ?? throw new InvalidOperationException("解引用失败。");
                    return deref switch
                    {
                        CorDebugObjectValue obj => ExpandObject(obj, depth, visited, limit),
                        CorDebugArrayValue a => ExpandArray(a, depth, visited, limit),
                        CorDebugStringValue s => DebugValue.Scalar($"\"{s.GetString(s.Length)}\""), // 字符串不再下钻
                        _ => ReadValue(deref),
                    };
                }
                finally { visited.Remove(address); }   // 沿路径集合：兄弟分支同地址不算环
            }
            case CorDebugObjectValue obj: return ExpandObject(obj, depth, visited, limit);  // 装箱结构对象
            case CorDebugArrayValue arr: return ExpandArray(arr, depth, visited, limit);
            default: return ReadValue(value);          // 标量叶：不展开
        }
    }

    // ---- 路径写值（W1 debug_set；命令泵内同步写，进程停住态。写进程内存有崩目标风险——调用方明示，只写读链路已证明可定位的目标） ----

    /// <summary>写路径主体：线程查找 → readonly 前置拒绝 → 解析到末段（读语义）→ 写前原值回显 → 分派写 → 写后重读回显。</summary>
    private DebugWriteResult WritePathValue(int threadId, string rootName, IReadOnlyList<PathSegment> segments, DebugWriteValue value)
    {
        if (_process is null) throw new InvalidOperationException("无被调试进程。");
        if (segments.Count > PathSegment.MaxSegments)
            throw new InvalidOperationException($"路径段数 {segments.Count} 超上限 {PathSegment.MaxSegments}（防失控长链）。");
        var thread = FindThread(threadId) ?? throw new InvalidOperationException($"找不到线程 threadId={threadId}。");

        // 字段段末段先查 readonly/const（局部/参数/数组元素无 readonly 概念，不查）
        EnforceFieldWritable(thread, rootName, segments);

        var target = ResolvePathValue(thread, rootName, segments); // 定位到末段（读语义）
        var old = ToEvalResult(target);                            // 写前原值回显
        var path = Describe(rootName, segments);
        var raw = target switch
        {
            EvalValue.Raw r => r.Value,
            EvalValue.ScalarObj s => throw new InvalidOperationException(
                $"路径 {path} 末段是引擎合成标量（字符串索引单字符），不可写；请改写到数组元素或字段目标。"),
            _ => throw new InvalidOperationException("不支持的写目标。"),
        };
        WriteTerminal(thread, raw, value, rootName, segments);     // 末段分派（抛错 = 未写入）
        // 写已执行：此后的任何失败都是「已写入但回读失败」，不得伪装成未写入。
        try
        {
            AfterWriteCommittedForTest?.Invoke();
            var after = ToEvalResult(ResolvePathValue(thread, rootName, segments)); // 写后重读（校验 + 新值回显）
            return new DebugWriteResult(old.Display, after.Display, old.TypeName);
        }
        catch (Exception ex) when (ex is not DebugPathWriteCommittedException)
        {
            throw new DebugPathWriteCommittedException(path, old.Display, old.TypeName, ex);
        }
    }

    /// <summary>
    /// 单测专用故障注入：写已执行、写后回读之前的钩子（生产为 null）。用于验证
    /// 「写后失败」必须报 <see cref="DebugPathWriteCommittedException"/> 而不是伪装未写入。
    /// </summary>
    internal Action? AfterWriteCommittedForTest { get; set; }

    /// <summary>路径展示（报错/回显用）：root.field[0]…</summary>
    private static string Describe(string root, IReadOnlyList<PathSegment> segments)
        => root + string.Concat(segments.Select(s => s switch
        {
            PathSegment.Field f => "." + f.Name,
            PathSegment.Index i => $"[{i.Position}]",
            _ => "",
        }));

    /// <summary>
    /// readonly/const 拒绝：末段为字段时，重解析字段声明者并从模块元数据读 FieldAttributes.InitOnly。
    /// 命中 → 抛中文拒绝（v1 不做 EnC 式忽略只读写）。
    /// </summary>
    private void EnforceFieldWritable(CorDebugThread thread, string rootName, IReadOnlyList<PathSegment> segments)
    {
        if (segments.Count == 0 || segments[^1] is not PathSegment.Field f) return;
        var segNo = segments.Count;
        var segText = $".{f.Name}";
        EvalValue current = new EvalValue.Raw(FindRootValue(thread, rootName));
        for (var i = 0; i < segments.Count - 1; i++)
        {
            current = segments[i] switch
            {
                PathSegment.Field p => ReadFieldSegment(current, i + 1, p.Name),
                PathSegment.Index idx => ReadIndexSegment(current, i + 1, idx.Position),
                _ => throw new InvalidOperationException("不支持的路径段类型。"),
            };
        }
        var obj = DerefToObject(current is EvalValue.Raw r ? r.Value
            : throw new InvalidOperationException($"第 {segNo} 段 {segText}：标量值无字段可取。"), segNo, segText);
        // 与 ReadFieldSegment 同款候选匹配（属性约定降级），命中同一字段即查其声明模块
        foreach (var candidate in FieldCandidateNames(f.Name))
        {
            var hit = EnumerateInstanceFields(obj).FirstOrDefault(x => string.Equals(x.Name, candidate, StringComparison.Ordinal));
            if (hit.Name is null) continue;
            var modulePath = hit.DeclaringClass.Module?.Name;
            if (!string.IsNullOrEmpty(modulePath) && IsFieldInitOnly(modulePath, hit.Token))
                throw new InvalidOperationException($"字段 {Describe(rootName, segments)} 是 readonly/const，不可改写（v1 拒绝）。");
            return;
        }
        // 未命中：不重复报「无此字段」——ResolvePathValue 会给出带可用字段清单的错误
    }

    /// <summary>模块元数据 FieldAttributes.InitOnly（readonly 实例字段 / const）；读失败按可写处理（不误伤）。</summary>
    private static bool IsFieldInitOnly(string modulePath, int fieldToken)
    {
        try
        {
            using var fs = File.OpenRead(modulePath);
            using var pe = new System.Reflection.PortableExecutable.PEReader(fs);
            var mr = pe.GetMetadataReader();
            var fh = System.Reflection.Metadata.Ecma335.MetadataTokens.FieldDefinitionHandle(fieldToken);
            var f = mr.GetFieldDefinition(fh);
            return f.Attributes.HasFlag(System.Reflection.FieldAttributes.InitOnly);
        }
        catch { return false; }
    }

    /// <summary>末段分派（支持矩阵 = spec §7 spike 定案）。线程经参数传入（重定向源须在同一停点/线程解析）。</summary>
    private void WriteTerminal(CorDebugThread thread, CorDebugValue target, DebugWriteValue value, string rootName, IReadOnlyList<PathSegment> segments)
    {
        switch (target)
        {
            case CorDebugReferenceValue r:                              // 引用目标（对象字段/局部/数组引用槽）
                switch (value)
                {
                    case DebugWriteValue.Null:
                        r.Value = 0;                                    // 置 null（CORDB_ADDRESS 0）
                        break;
                    case DebugWriteValue.CopyPath p:
                        WriteReferenceRedirect(thread, r, p, rootName, segments);
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"目标 {Describe(rootName, segments)} 是引用类型，不能写标量字面量——请置 null 或给同帧对象路径（重定向）。");
                }
                break;
            case CorDebugGenericValue g:                                // 值类型目标（局部/参数/字段/数组元素/enum 底层）
                if (value is not DebugWriteValue.Scalar s)
                    throw new InvalidOperationException(
                        $"目标 {Describe(rootName, segments)} 是值类型，请给字面量数字/bool（枚举给底层整数值）。");
                WriteScalarToGeneric(g, s.Text, Describe(rootName, segments));
                break;
            case CorDebugStringValue:
                throw new InvalidOperationException(
                    "字符串内容不可改（构造新字符串需 func-eval，已关）；请置 null 或重定向到已有字符串对象。");
            default:
                // spike 定案：enum 等带元数据类型的值字段终端为对象值（非 GenericValue）→ v1 降级提示
                throw new InvalidOperationException($"目标类型暂不支持写（{ResolveValueTypeName(target) ?? "<未知>"}）。");
        }
    }

    /// <summary>
    /// 引用重定向：源路径在「同一停点、同一线程」解析为引用值，取源引用地址回写（spec 拍板：重定向进 v1）。
    /// 类型兼容保守校验：两端 deref 后 ExactType 全名一致才放行；**目标当前为 null 时无法 deref 比对——
    /// v1 未实现「声明字段类型」解码校验，仅校验源为非 null**（边界见 spec §7/README 风险：目标为 null 的重定向由 agent 保证同型）。
    /// </summary>
    private void WriteReferenceRedirect(CorDebugThread thread, CorDebugReferenceValue target, DebugWriteValue.CopyPath p, string rootName, IReadOnlyList<PathSegment> segments)
    {
        var srcDesc = Describe(p.Root, p.Segments);
        var src = ResolvePathValue(thread, p.Root, p.Segments);
        if (src is not EvalValue.Raw { Value: CorDebugReferenceValue srcRef })
            throw new InvalidOperationException($"重定向源 {srcDesc} 不是指向对象的引用（目标仍在原值，未改动）。");
        if (srcRef.IsNull)
            throw new InvalidOperationException($"重定向源 {srcDesc} 是 null 引用（目标仍在原值，未改动）；置空请用 value=null。");

        // 类型兼容保守校验：两端 deref 对象全名一致才放行（v1 宁缺毋滥）；解析失败按放行（诚实降级为不校验）
        try
        {
            var targetDeref = target.IsNull ? null : target.Dereference();
            var srcDeref = srcRef.Dereference();
            if (targetDeref is not null && srcDeref is not null)
            {
                var targetType = ResolveValueTypeName(targetDeref);
                var srcType = ResolveValueTypeName(srcDeref);
                if (targetType is not null && srcType is not null
                    && !string.Equals(targetType, srcType, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"重定向源 {srcDesc} 类型 {srcType} 与目标 {Describe(rootName, segments)} 类型 {targetType} 不一致（v1 要求同型）；目标仍在原值，未改动。");
            }
        }
        catch (InvalidOperationException) { throw; }
        catch { /* deref/类型解析失败：诚实降级为不校验 */ }

        target.Value = srcRef.Value; // CorDebugReferenceValue.Value = 被引用对象地址
    }

    /// <summary>
    /// 标量文本 → 目标元素类型字节（写回 GenericValue）。数值允许 0x 前缀/负号/小数/科学计数；m/f/d 后缀在转换前剥离，
    /// 是否接受由目标类型决定（整型拒后缀、浮点接受）。**decimal 无 GenericValue 形态**（字段/栈值以对象值呈现，实测
    /// System.Decimal 终端为 CorDebugObjectValue，见 spec §7）——故此处不设 Decimal case，整值写走末段对象值降级口。
    /// </summary>
    private static void WriteScalarToGeneric(CorDebugGenericValue g, string text, string targetDesc)
    {
        byte[] bytes;
        var kind = g.Type;
        try
        {
            bytes = kind switch
            {
                CorElementType.Boolean => text.Trim().ToLowerInvariant() switch
                {
                    "true" or "1" => [1],
                    "false" or "0" => [0],
                    _ => throw new InvalidOperationException($"目标 {targetDesc} 是 bool，新值须 true/false/1/0（当前「{text}」）。"),
                },
                CorElementType.Char => ParseCharBytes(text, targetDesc),
                CorElementType.I1 => ScalarIntBytes(text, targetDesc, "SByte", sbyte.MinValue, sbyte.MaxValue, v => new[] { (byte)checked((sbyte)v) }),
                CorElementType.U1 => ScalarIntBytes(text, targetDesc, "Byte", byte.MinValue, byte.MaxValue, v => [(byte)v]),
                CorElementType.I2 => ScalarIntBytes(text, targetDesc, "Int16", short.MinValue, short.MaxValue, v => BitConverter.GetBytes(checked((short)v))),
                CorElementType.U2 => ScalarIntBytes(text, targetDesc, "UInt16", ushort.MinValue, ushort.MaxValue, v => BitConverter.GetBytes(checked((ushort)v))),
                CorElementType.I4 => ScalarIntBytes(text, targetDesc, "Int32", int.MinValue, int.MaxValue, v => BitConverter.GetBytes(checked((int)v))),
                CorElementType.U4 => ScalarIntBytes(text, targetDesc, "UInt32", uint.MinValue, uint.MaxValue, v => BitConverter.GetBytes(checked((uint)v))),
                CorElementType.I8 => ScalarIntBytes(text, targetDesc, "Int64", long.MinValue, long.MaxValue, v => BitConverter.GetBytes(checked((long)v))),
                CorElementType.U8 => ScalarIntBytes(text, targetDesc, "UInt64", ulong.MinValue, ulong.MaxValue, v => BitConverter.GetBytes(checked((ulong)v))),
                CorElementType.R4 or CorElementType.R8 => ParseFloatBytes(text, targetDesc, kind),
                _ => throw new InvalidOperationException($"目标 {targetDesc} 类型 {MapElementTypeName(kind) ?? kind.ToString()} v1 不支持写（该目标为非标量值类型，请改写到其标量字段或对象外层字段）。"),
            };
        }
        catch (InvalidOperationException) { throw; }
        catch (FormatException) { throw new InvalidOperationException($"目标 {targetDesc}：文本「{text}」不是合法的 {MapElementTypeName(kind) ?? kind.ToString()} 值。"); }
        catch (OverflowException) { throw new InvalidOperationException($"目标 {targetDesc}：文本「{text}」超出 {MapElementTypeName(kind) ?? kind.ToString()} 取值范围。"); }

        var buf = Marshal.AllocHGlobal(bytes.Length);
        try { Marshal.Copy(bytes, 0, buf, bytes.Length); g.SetValue(buf); }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>char：单引号字符 'x' 或 0-65535 码点。单引号形态经 debug_set 工具面不可达——
    /// WriteValueParser 拒绝单引号文本（char 只收整数码点），此分支仅引擎内部/直调 API 防御性保留。</summary>
    private static byte[] ParseCharBytes(string text, string targetDesc)
    {
        var t = text.Trim();
        if (t.Length == 3 && t[0] == '\'' && t[2] == '\'')
            return BitConverter.GetBytes((ushort)t[1]);
        if (TryParseIntegral(t, out var v) && v >= 0 && v <= ushort.MaxValue)
            return BitConverter.GetBytes((ushort)v);
        throw new InvalidOperationException($"目标 {targetDesc} 是 char，新值须单引号字符（'x'）或 0-65535 整数码点（当前「{text}」）。");
    }

    /// <summary>整型目标：拒绝小数/科学计数/带后缀文本（拍板：是否接受后缀由目标类型决定——整型不收；0x 十六进制不受此限）。</summary>
    private static byte[] ScalarIntBytes(string text, string targetDesc, string typeName, BigInteger min, BigInteger max, Func<BigInteger, byte[]> toBytes)
    {
        var t = text.Trim();
        // 0x 判定剥掉可选符号位（parser 文法只产无符号 0x，引擎防御性接受带符号；hex 数字位 a-f 永不当作 m/f/d 后缀）
        var body = t.Length > 0 && (t[0] == '-' || t[0] == '+') ? t[1..] : t;
        var isHex = body.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!isHex)
        {
            if (t.Length > 0 && "mMfFdD".Contains(t[^1]))
                throw new InvalidOperationException($"目标 {targetDesc} 是整型 {typeName}，不能写带 {t[^1]} 后缀的文本「{text}」；请给整数。");
            if (t.Contains('.') || t.Contains('e') || t.Contains('E'))
                throw new InvalidOperationException($"目标 {targetDesc} 是整型 {typeName}，不能写小数/科学计数文本「{text}」；请给整数。");
        }
        if (!TryParseIntegral(t, out var v))
            throw new InvalidOperationException($"目标 {targetDesc}：文本「{text}」不是合法的 {typeName} 整数值。");
        if (v < min || v > max)
            throw new InvalidOperationException($"目标 {targetDesc}：文本「{text}」超出 {typeName} 取值范围（{min}~{max}）。");
        return toBytes(v);
    }

    /// <summary>浮点目标：允许 m/f/d 后缀剥离；m 后缀文本虽是 decimal 标记，按浮点解析其数字部分。</summary>
    private static byte[] ParseFloatBytes(string text, string targetDesc, CorElementType kind)
    {
        var t = text.Trim();
        if (t.Length > 0 && "fFdDmM".Contains(t[^1])) t = t[..^1];
        var isDouble = kind == CorElementType.R8;
        if (isDouble)
        {
            var d = double.Parse(t, System.Globalization.CultureInfo.InvariantCulture);
            return BitConverter.GetBytes(d);
        }
        var f = float.Parse(t, System.Globalization.CultureInfo.InvariantCulture);
        return BitConverter.GetBytes(f);
    }

    /// <summary>整型文本 → BigInteger：十进制（可带 +/-）或无符号/带符号 0x 十六进制；非整型文本返回 false。</summary>
    private static bool TryParseIntegral(string t, out BigInteger value)
    {
        value = default;
        t = t.Trim();
        if (t.Length == 0) return false;
        var negative = t[0] == '-';
        var body = negative || t[0] == '+' ? t[1..] : t;
        if (body.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = body[2..];
            if (hex.Length == 0) return false;
            foreach (var c in hex) if (!Uri.IsHexDigit(c)) return false;
            if (!BigInteger.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out var abs)) return false;
            value = negative ? -abs : abs;
            return true;
        }
        var digits = body;
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return false;
        if (!BigInteger.TryParse(digits, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var absD)) return false;
        value = negative ? -absD : absD;
        return true;
    }

    // ---- 事件发布（CallbackHandler 调，回调线程） ----

    internal void PublishBreakpointHit(int bpId, int threadId, FrameLocation? top)
    {
        EnterStop(threadId);
        Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.BreakpointHit,
            new BreakpointHitPayload(bpId, threadId, top, StopSerial)));
    }

    internal void PublishStepCompleted(int threadId, FrameLocation? top, string reason)
    {
        EnterStop(threadId);
        Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.StepCompleted,
            new StepCompletedPayload(threadId, top, reason, StopSerial)));
    }

    internal void PublishExceptionHit(int threadId, string type, string? message, FrameLocation? top,
        ExceptionPhase phase = ExceptionPhase.FirstChance, string? evidenceError = null)
    {
        EnterStop(threadId);
        Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.ExceptionHit,
            new ExceptionHitPayload(threadId, type, message, top, phase, evidenceError, StopSerial)));
    }

    /// <summary>异常被过滤器跳过（不停进程、不改状态；Session 计数给 debug_wait 不命中反馈）。</summary>
    internal void PublishExceptionSkipped(int threadId, string type, string? message,
        ExceptionPhase phase = ExceptionPhase.FirstChance, string? evidenceError = null)
        => Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.ExceptionSkipped,
            new ExceptionSkippedPayload(threadId, type, message, phase, evidenceError)));

    /// <summary>异常观察记录（Phase 04 显式捕获：不停进程、不改状态；Session 折叠进有界历史）。</summary>
    internal void PublishExceptionObserved(int threadId, string type, string? message, FrameLocation? top,
        ExceptionPhase phase, string? evidenceError = null)
        => Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.ExceptionObserved,
            new ExceptionObservedPayload(threadId, type, message, top, phase, evidenceError)));

    /// <summary>trace 断点命中（不停进程；快照已在此前于命令泵内同步读取）。</summary>
    internal void PublishTraceHit(int breakpointId, int threadId, FrameLocation? top, IReadOnlyList<TraceVariable> variables)
        => Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.TraceHit,
            new TraceHitPayload(breakpointId, threadId, DateTimeOffset.UtcNow, top, variables)));

    /// <summary>断点条件求值失败（P7：不停进程；Session consume 式计数，debug_wait 反馈防静默空等）。</summary>
    internal void PublishConditionFailed(int breakpointId, int threadId, string error)
        => Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.BreakpointConditionFailed,
            new BreakpointConditionFailedPayload(breakpointId, threadId, error)));

    /// <summary>
    /// 断点条件求值（P7，命令泵线程内、进程停住态）：求值器由 Session 注入，pathResolver 直通
    /// ReadPathValue（同步直读）。true=条件为真（继续命中流程）；false/异常=放行——异常发
    /// BreakpointConditionFailed 事件供 Session 计数反馈（防「条件写错永不命中」静默空等）。
    /// </summary>
    internal bool EvaluateBreakpointCondition(DebugBreakpoint breakpoint, CorDebugThread thread)
    {
        var evaluator = _conditionEvaluator;
        if (evaluator is null)
        {
            // set 时已拦截；兜底放行不卡进程
            PublishConditionFailed(breakpoint.Id, thread.Id, "会话无条件求值器");
            return false;
        }
        try
        {
            return evaluator.Evaluate(thread.Id, breakpoint.Condition!, ReadPathValue);
        }
        catch (Exception ex)
        {
            PublishConditionFailed(breakpoint.Id, thread.Id, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// trace 快照（P5）：命令泵内读取栈顶帧 locals/arguments，展平为单行摘要（scope/name/display）。
    /// 不展开 children（token 可控）；异常停点的 $exception 节若存在亦纳入。仅供 trace 路径调用（进程同步态）。
    /// </summary>
    internal IReadOnlyList<TraceVariable> CaptureTraceVariables(int threadId)
    {
        var list = new List<TraceVariable>();
        try
        {
            foreach (var (scope, vars) in ReadVariablesForThread(threadId))
            foreach (var v in vars)
                list.Add(new TraceVariable(scope, v.Name, v.Slot, v.Value.Display));
        }
        catch { /* 快照失败：返回已读部分（可能为空），不阻塞 trace 继续 */ }
        return list;
    }

    internal void PublishState(DebugSessionState state, string? reason)
        => Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.SessionStateChanged,
            new SessionStateChangedPayload(state, reason)));

    internal void Log(string level, string message)
        => Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.EngineLog,
            new EngineLogPayload(level, message)));

    /// <summary>断点集合变更事件（设/删/清/重绑后发布；快照全量，UI 推送替代轮询）。</summary>
    internal void PublishBreakpointsChanged()
        => Publish(new DebugEvent(_sessionId, NextSeq(), DateTimeOffset.UtcNow, DebugEventKind.BreakpointsChanged,
            new BreakpointsChangedPayload(_breakpoints.Breakpoints
                .Select(b => new BreakpointSnapshot(b.Id, b.ModuleName, b.MethodToken, b.IlOffset, b.SourcePath, b.SourceLine)).ToList())));

    /// <summary>读线程栈顶 IL 帧位置（供断点/步/异常事件附 top frame）。回调线程调用。</summary>
    internal FrameLocation? ReadTopFrame(CorDebugThread thread)
    {
        try
        {
            if (thread.ActiveFrame is not CorDebugILFrame ilf) return null;
            var rawModule = ilf.Function?.Module?.Name ?? "<unknown>";
            var module = Path.GetFileName(rawModule); // 归一化为文件名
            var token = ilf.FunctionToken.Value;
            return new FrameLocation(module, (int)token, ilf.IP.pnOffset);
        }
        catch { return null; }
    }

    /// <summary>
    /// 发布事件（与事件汇接入共用同一 gate，二选一）：未接入 sink → 写无界 Channel 供回放；
    /// 接入后 → 只走 sink、不再写 Channel——否则无 Channel 消费者时所有后续 payload 被永久持有。
    /// </summary>
    private void Publish(DebugEvent e)
    {
        lock (_gate)
        {
            if (_sink is not null) _sink.Invoke(e);
            else _outbound.Writer.TryWrite(e);
        }
    }

    /// <summary>
    /// DebugSession 构造后接入事件汇：同一 gate 内先设 sink 再排空回放引导事件（只回放一次），
    /// 回放与新事件不重不漏、顺序一致；接入后事件只走既有 sink。
    /// </summary>
    internal void AttachEventSink(Action<DebugEvent> sink)
    {
        lock (_gate)
        {
            _sink = sink;
            while (_outbound.Reader.TryRead(out var e)) sink(e);
        }
    }

    /// <summary>事件流（Channel 读端，供 IAsyncEnumerable 消费）；接入事件汇后新事件不再写入本 Channel。</summary>
    public ChannelReader<DebugEvent> Events => _outbound.Reader;

    private CorDebugThread? GetStoppedThread()
    {
        if (_process is null || _stoppedThreadId < 0) return null;
        foreach (var t in _process.Threads) if (t.Id == _stoppedThreadId) return t;
        return null;
    }

    private void EnsureNotStarted()
    {
        if (_disposeStarted != 0)
            throw new ObjectDisposedException(nameof(DebugEngineCore), "调试引擎已释放，不能再次启动。");
        if (_started || _thread is not null)
            throw new InvalidOperationException("会话已在运行");
    }

    private Task<T> PostAsyncResult<T>(Func<T> body, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = PostAsync(() =>
        {
            try { completion.TrySetResult(body()); }
            catch (Exception ex) { completion.TrySetException(ex); }
            return Task.CompletedTask;
        }, ct);
        return AwaitResultAsync(posted, completion.Task);
    }

    /// <summary>
    /// 等待「投递 + 结果」两段：投递被拒/未开始即取消必须直接冒泡（命令根本没进泵）；
    /// 已开始执行则等真实结果，不把取消伪报成「未执行」。
    /// </summary>
    private static async Task<T> AwaitResultAsync<T>(Task posted, Task<T> result)
    {
        await posted.ConfigureAwait(false);
        return await result.ConfigureAwait(false);
    }

    /// <summary>栈帧类名真名化：TypeDef/TypeRef token 经 TypeNameResolver 解全名（失败返回 null → 展示端降级 token）。</summary>
    private static string? TryGetTypeName(CorDebugILFrame ilf, string modulePath)
    {
        try
        {
            var cls = ilf.Function?.Class;
            return cls is null ? null : TypeNameResolver.Resolve(modulePath, (int)cls.Token.Value);
        }
        catch { return null; }
    }

    /// <summary>栈帧方法名真名化：MethodDef token 经 SymbolNameResolver 解名（失败返回 null → 展示端降级 token）。</summary>
    private static string? TryGetMethodName(CorDebugILFrame ilf, string modulePath)
    {
        try
        {
            var token = ilf.FunctionToken;
            return token.IsNil ? null : SymbolNameResolver.ReadMethodName(modulePath, (int)token.Value);
        }
        catch { return null; }
    }

    private long NextSeq() => Interlocked.Increment(ref _seq);

    /// <summary>
    /// 外部调用共享泵退出和断开确认。泵内重入只请求停止，不能等待自身退出。
    /// </summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        bool owner;
        lock (_disposeGate)
        {
            if (_disposeCompletion is null)
            {
                _disposeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                owner = true;
            }
            else owner = false;
            completion = _disposeCompletion;
        }
        Interlocked.Exchange(ref _disposeStarted, 1);
        var onPumpThread = _pumpThreadId != 0 && Environment.CurrentManagedThreadId == _pumpThreadId;
        if (onPumpThread) RequestPumpStop();
        if (owner) _ = DisposeCoreAsync(completion);
        return onPumpThread ? ValueTask.CompletedTask : new ValueTask(completion.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            // 1) 仍在运行/附加：先走泵内 detach（命令经泵串行执行，保持 ICorDebug 单线程纪律）。
            if (_pumpRunning && !_pumpStopRequested && !_processExited && !_detached && !_terminateRequested)
            {
                using var disconnectCts = new CancellationTokenSource(DisconnectTimeout);
                try
                {
                    await DisconnectAsync(disconnectCts.Token).WaitAsync(DisconnectTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    SafeLog("warn", $"释放时断开超时（{DisconnectTimeout.TotalSeconds:0}s）：断开命令可能仍在执行，未确认 detach。");
                }
                catch (Exception ex) { SafeLog("warn", $"释放时断开失败：{ex.Message}"); }
            }

            // 2) 请求停止并关闭命令入口：此后的投递立即失败；已排队的由泵线程退出时显式失败。
            RequestPumpStop();
            if (_thread is null)
            {
                // 从未启动（只构造未 Launch/Attach 或启动前失败）：无泵线程可等，直接收口。
                FailPendingCommands();
                _releaseConfirmed = _corDebug is null || _process is null;
                _outbound.Writer.TryComplete();
                _pumpExited.TrySetResult();
            }
            else
            {
                // 3) 异步等待泵线程退出（MTA 线程在其中完成 detach 兜底）。
                try { await _pumpExited.Task.WaitAsync(PumpExitTimeout).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    SafeLog("warn", $"等待调试线程退出超时（{PumpExitTimeout.TotalSeconds:0}s）：目标可能仍被附加，后续 attach 可能失败。");
                    failure = new DebugDisposeException(
                        $"释放未确认：等待调试线程退出超时（{PumpExitTimeout.TotalSeconds:0}s），detach/目标退出未确认；目标可能仍被附加。重复 DisposeAsync 将如实再报同一未确认结果。");
                }
                _outbound.Writer.TryComplete();
                if (failure is null && !_releaseConfirmed)
                {
                    failure = new DebugDisposeException(
                        "释放未确认：泵线程收口未取得 detach 成功或目标已退出证据（可能停在停点被跳过 detach）；目标可能仍被附加。");
                }
                else if (failure is null && _interfaceCleanupFailure is not null)
                {
                    // 目标已断开/退出 ≠ 接口已收尾：分开回报，不得报全部成功。
                    failure = new DebugDisposeException(
                        $"目标已断开/退出，但 ICorDebug 接口收尾失败：{_interfaceCleanupFailure}");
                }
            }
        }
        catch (Exception ex)
        {
            failure ??= new DebugDisposeException($"释放失败：{ex.Message}", ex);
        }
        finally
        {
            if (failure is null) completion.TrySetResult();
            else completion.TrySetException(failure);
        }
    }

    /// <summary>停止命令泵：拒绝新命令并关闭队列写入端（幂等）。</summary>
    private void RequestPumpStop()
    {
        _pumpStopRequested = true;
        _commandChannel.Writer.TryComplete();
    }

    /// <summary>单测专用：走与 DisposeAsync 相同的停止入口（不先执行 disconnect），返回泵退出信号。</summary>
    internal Task RequestPumpStopForTestAsync()
    {
        RequestPumpStop();
        return _pumpExited.Task;
    }

    /// <summary>释放路径断开等待上限（正常 detach 为毫秒级；只为引导/泵异常时避免无限等待）。</summary>
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>释放路径等待 MTA 线程退出的上限（不阻塞调用线程，超时如实记日志）。</summary>
    private static readonly TimeSpan PumpExitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 泵线程 final 收口（仅 MTA 线程）：未 detach 的进程在**运行态**按已验证顺序兜底
    /// 「清断点 → Stop → Detach」——coreclr <c>CordbProcess::Detach</c> 有
    /// <c>ATT_REQUIRE_SYNCED_OR_NONINIT_MAY_FAIL</c>，运行态直接 detach 必失败；<c>Stop</c> 提供 synchronized，
    /// 清断点满足 <c>IsReadyForDetach</c>（有未决断点/步进器/求值会拒绝 detach）。
    /// 进程若停在断点/首次停点则**跳过**：直接 detach 该停点会 fail-fast 打死目标，而安全恢复需泵的事件循环
    /// （此时已退出）——如实记日志，不冒险、不谎报。满足「已 detach/已收到 ExitProcess」后才调用
    /// <c>ICorDebug::Terminate</c>（coreclr 对仍有存活 process 的 Terminate 返回 CORDBG_E_ILLEGAL_SHUTDOWN_ORDER
    /// 并泄漏事件线程，故不满足时**不调用**）。
    /// </summary>
    private bool ReleaseDebugObjectsOnPumpThread()
    {
        var process = _process;
        var confirmed = _detached || _processExited;
        if (process is not null && !confirmed && !_terminateRequested)
        {
            // 单次 TryIsRunning 定状态；运行态与初始冻结（未发布停点）同走 DetachFromPump
            // （其内已含停点拒绝/Stop→Detach/已退出确证），不再重复分支。
            var stateHr = process.TryIsRunning(out _);
            if (IsProcessGone(stateHr))
            {
                MarkProcessExited();
                confirmed = true;
            }
            else if (!IsTargetProcessAlive())
            {
                MarkProcessExited();
                confirmed = true;
                SafeLog("info", "释放：目标进程已退出（OS 确认），无需 detach。");
            }
            else if (stateHr == HRESULT.S_OK)
            {
                try
                {
                    _breakpoints.Clear();
                    var r = DetachFromPump();
                    confirmed = r == DetachAttemptResult.Detached || r == DetachAttemptResult.ProcessGone;
                }
                catch (Exception ex)
                {
                    SafeLog("warn", $"释放时 detach 失败（目标可能仍被附加）：{ex.Message}");
                }
            }
            else
            {
                SafeLog("warn", $"释放：无法判定进程状态（{stateHr}），跳过 detach。");
            }
        }
        else if (process is null)
        {
            confirmed = true; // 从未附加到目标进程：无 detach 对象，接口收尾即可
        }

        if (process is not null && !_detached && (_processExited || _terminateRequested))
        {
            // OS 退出可早于 CLR 从调试列表移除进程。只有 ExitProcess 回调到达后，
            // 专用 MTA 线程才可调用 ICorDebug.Terminate，不能在回调线程上清理。
            lock (_exitGate)
            {
                if (!_exitCallbackReceived) Monitor.Wait(_exitGate, PumpExitTimeout);
                if (!_exitCallbackReceived)
                {
                    _interfaceCleanupFailure = "未收到 CLR ExitProcess 回调，已跳过 ICorDebug.Terminate。";
                    SafeLog("warn", _interfaceCleanupFailure);
                    return _processExited;
                }
            }
            PublishProcessExit();
            confirmed = true;
        }

        if (confirmed)
        {
            // 目标已断开/已退出（或从未附加）才调 ICorDebug.Terminate；接口收尾失败须与目标
            // 确认分开回报（_interfaceCleanupFailure），释放不得据此报「全部成功」。
            try { _corDebug?.Terminate(); }
            catch (Exception ex)
            {
                _interfaceCleanupFailure = ex.Message;
                SafeLog("warn", $"目标已断开/退出，但 ICorDebug 接口收尾失败：{ex.Message}");
            }
        }
        else if (_corDebug is not null)
        {
            SafeLog("warn", "释放未确认：既未 detach 也未收到 ExitProcess，跳过 ICorDebug.Terminate（避免未定义状态；目标可能仍被附加）。");
        }
        return confirmed;
    }

    /// <summary>释放路径日志：事件汇由消费方实现，异常/已停止都不应让 Dispose 抛出。</summary>
    private void SafeLog(string level, string message)
    {
        try { Log(level, message); } catch { /* 释放路径不抛 */ }
    }
}

