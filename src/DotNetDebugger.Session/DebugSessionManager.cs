using System.Collections.Concurrent;
using System.Reflection.PortableExecutable;
using ClrDebug;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using DotNetDebugger.Session.Models;

namespace DotNetDebugger.Session;

/// <summary>
/// 启动目标解析结果：调试启动与普通（非调试）启动共用同一套命令行/CWD/环境/输出重定向配置。
/// <para><see cref="TargetAssemblyPath"/>：apphost 为目标 exe，<c>dotnet &lt;dll&gt;</c> 为目标 dll，
/// 无法识别时 null（调用方不得据此假定运行时）。</para>
/// </summary>
public sealed record LaunchTargetPlan(
    System.Diagnostics.ProcessStartInfo StartInfo,
    string ExecutablePath,
    string Arguments,
    string? TargetAssemblyPath,
    string EffectiveWorkingDirectory,
    bool IsDotnetHost)
{
    /// <summary>
    /// 启动后立即向目标 stdin 写端发送 EOF（关闭父侧写句柄）。未重定向 stdin 时子进程会继承宿主的
    /// STD_INPUT 句柄（.NET Process 的 GetStdHandle 回退）——MCP server 的 stdin 承载协议帧，目标读输入
    /// 会抢占协议数据；关闭写端让目标立即读到 EOF，与「stdout/stderr 独立排空」互补。
    /// </summary>
    public void CloseStandardInput(System.Diagnostics.Process process)
    {
        try { process.StandardInput.Close(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // 未重定向（宿主改写 StartInfo）或进程已退出：没有可关闭的输入管道，不影响启动语义。
        }
    }
}

/// <summary>活动调试会话 = Engine DebugSession + 事件缓冲。</summary>
public sealed class ActiveDebugSession : IAsyncDisposable
{
    public DebugSession Session { get; }
    public SessionEventBuffer Buffer { get; }
    public AgentActionLog Actions { get; }

    /// <summary>目标进程输出捕获（仅 launch 启动的会话非 null；attach 会话无法重定向已运行进程的输出）。</summary>
    public ProcessOutputCapture? Output { get; }

    /// <summary>launch 启动的目标进程句柄（会话释放时 Dispose 停止输出读取；不杀进程，目标继续独立运行）。</summary>
    private readonly System.Diagnostics.Process? _process;

    /// <summary>挂起启动的管道读端所有权（会话释放时 Dispose，与 <see cref="_process"/> 同生命周期）。</summary>
    private readonly IDisposable? _launchResources;

    /// <summary>目标进程 pid（launch=自起进程 Id；attach=入参 pid）。供宿主显示「目标 pid」。</summary>
    public int ProcessId { get; }

    /// <summary>目标进程实际生效的工作目录（launch 会话：启动时解析的 wd，空默认=目标 exe/dll 所在目录；attach 会话无此概念=null）。供宿主报告。</summary>
    public string? WorkingDirectory { get; }

    /// <summary>是否 attach 建立（attach 会话拿不到退出码、无输出捕获）。</summary>
    public bool IsAttach { get; }

    /// <summary>launch 会话的目标退出码（进程退出后由 process.Exited 捕获）；attach 会话恒 null。</summary>
    public int? ExitCode { get; internal set; }

    /// <summary>
    /// 目标应用名（会话证据用）：launch 取启动规划的目标 dll/exe 名（<c>dotnet &lt;dll&gt;</c> 不落成 dotnet），
    /// attach 取目标进程名；无法确定时 null。整段会话稳定，不触发目标代码。
    /// </summary>
    public string? ApplicationName { get; }

    /// <summary>启动到入口阶段的停点序号（0=未停在入口/回退旧语义）：与 <see cref="Models.StopContext.StopSerial"/>
    /// 同值，供宿主识别「初始停在 Main 入口」停点（该入口断点已摘除，不能再以断点表成员判定）。</summary>
    public long InitialEntryStopSerial { get; internal init; }

    internal ActiveDebugSession(DebugSession session, SessionEventBuffer buffer, AgentActionLog actions,
        ProcessOutputCapture? output = null, System.Diagnostics.Process? process = null, int processId = 0,
        string? workingDirectory = null, bool isAttach = false, string? applicationName = null,
        IDisposable? launchResources = null)
    {
        Session = session;
        Buffer = buffer;
        Actions = actions;
        Output = output;
        _process = process;
        _launchResources = launchResources;
        ProcessId = processId > 0 ? processId : (process?.Id ?? 0);
        WorkingDirectory = workingDirectory;
        IsAttach = isAttach;
        ApplicationName = applicationName;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            try { await Buffer.DisposeAsync().ConfigureAwait(false); }
            finally { await Session.DisposeAsync().ConfigureAwait(false); }
        }
        finally
        {
            // 引擎未确认断开时也必须释放宿主自己的句柄，且不得终止附加目标。
            try { _process?.Dispose(); }
            finally { _launchResources?.Dispose(); }
        }
    }

    /// <summary>是否 launch 启动的会话（持有 OS 进程句柄 → 可绕过 ICorDebug 直接终止）。</summary>
    internal bool HasLaunchedProcess => _process is not null;

    /// <summary>launch 会话：目标 OS 进程当前是否仍存活；无句柄的 attach 会话恒 false（不可判定）。</summary>
    internal bool IsLaunchedProcessAlive()
    {
        try { return _process is { } p && !p.HasExited; }
        catch { return false; }
    }

    /// <summary>
    /// launch 会话：用 OS 句柄直接强杀目标进程（Win32 <c>TerminateProcess</c>，与进程运行/停止无关）——
    /// 作为 ICorDebug 终止的兜底（ICorDebug 的 Terminate 要求进程已停，见 Engine TerminateAsync）。
    /// 返回是否发起了强杀。
    /// </summary>
    internal bool TryKillLaunchedProcess()
    {
        try
        {
            if (_process is not { } p || p.HasExited) return false;
            p.Kill();
            return true;
        }
        catch { return false; }
    }
}

/// <summary>
/// 调试会话管理器：v1 单活动会话。Launch/Attach 建立会话并立即启动事件缓冲；
/// MCP 工具经 <see cref="Active"/> 操作当前会话（命令异步、状态查询走 Buffer，不等停）。
/// </summary>
public sealed class DebugSessionManager : IAsyncDisposable
{
    private readonly object _gate = new();
    private ActiveDebugSession? _active;

    /// <summary>
    /// 生命周期互斥：把「读取/摘除/替换活动会话 + 引擎断开/终止/释放」串行化。
    /// 这些操作跨 await（引擎命令在泵内异步执行），仅靠 <see cref="_gate"/> 无法阻止两个入口同时捕获同一会话
    /// 而后重复释放；<c>TerminateAsync</c> 又需在取消未执行时保留书签，不能再靠「先摘除」抢占。
    /// </summary>
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    /// <summary>已放弃的 CLR 启动注册：由本集合计数，回调委托另行由进程级集合保活。</summary>
    private readonly ConcurrentDictionary<AbandonedRegistration, byte> _abandonedRegistrations = new();

    /// <summary>
    /// 原生 DbgShim 只保存回调函数指针：委托必须保活到注销确认成功。只在 Register 失败或注销成功后移除，
    /// 注销失败或关停后继续持有到回调收尾，避免原生回调进入已被回收的委托导致进程终止。
    /// </summary>
    private static readonly ConcurrentDictionary<PSTARTUP_CALLBACK, byte> s_registeredStartupCallbacks = new();

    /// <summary>当前由进程级集合保活的启动回调数量（测试观察用）。</summary>
    internal static int RetainedStartupCallbackCount => s_registeredStartupCallbacks.Count;

    private static void RetainStartupCallback(PSTARTUP_CALLBACK callback) => s_registeredStartupCallbacks[callback] = 0;

    private static void ReleaseStartupCallback(PSTARTUP_CALLBACK callback) => s_registeredStartupCallbacks.TryRemove(callback, out _);

    /// <summary>当前活动会话（无则 null）。</summary>
    public ActiveDebugSession? Active { get { lock (_gate) return _active; } }

    internal int PendingAbandonedRegistrations => _abandonedRegistrations.Count;

    /// <summary>agent 轨迹日志（跨会话累积，debug_timeline 的数据源）。</summary>
    public AgentActionLog Actions { get; } = new();

    /// <summary>活动会话变更事件（新会话激活/关闭/替换后触发，参数为最新活动会话或 null）。
    /// 订阅方自行切线程。通知失败记录到动作日志，不改变已完成的会话切换。</summary>
    public event Action<ActiveDebugSession?>? ActiveSessionChanged;

    private void NotifyActiveSessionChanged(ActiveDebugSession? active)
    {
        // 此时所有权已经交换，观察者异常不得触发启动失败清理或阻断其他观察者。
        foreach (var observer in Delegate.EnumerateInvocationList(ActiveSessionChanged))
        {
            try { observer(active); }
            catch (Exception error)
            {
                try { Actions.Log(nameof(ActiveSessionChanged), "", error.GetType().Name); }
                catch { /* 日志也有外部订阅者，不能让其回滚已完成的会话交接。 */ }
            }
        }
    }

    /// <summary>启动新进程并附加（async 返回，不等停点；超时秒由调用方传）。</summary>
    public async Task<ActiveDebugSession> LaunchAsync(string commandLine, int timeoutSeconds, CancellationToken ct = default)
    {
        var session = await DebugSession.LaunchAsync(commandLine, timeoutSeconds * 1000, null,
            ExpressionConditionEvaluator.Instance, ct: ct,
            sourceLineResolver: SourceLineBreakpointResolver.Instance).ConfigureAwait(false);
        return await ActivateAsync(session, $"launch {commandLine}").ConfigureAwait(false);
    }

    /// <summary>附加到已运行进程。已有活动会话时**拒绝**（v1 单活动会话；请先 debug_session(action=disconnect/terminate)），
    /// 避免把已建立会话的目标悄悄换掉、或对已被调试的进程重复附加产生裸 COM 错误。</summary>
    public async Task<ActiveDebugSession> AttachAsync(int processId, CancellationToken ct = default)
    {
        if (Active is { } existing)
            throw new InvalidOperationException(
                $"已有活动调试会话（pid={existing.ProcessId}）。同一时刻仅支持一个调试会话，请先 debug_session(action=disconnect) 或 debug_session(action=terminate) 后再附加。");
        var session = await DebugSession.AttachAsync(processId, ExpressionConditionEvaluator.Instance, ct: ct,
            sourceLineResolver: SourceLineBreakpointResolver.Instance).ConfigureAwait(false);
        return await ActivateAsync(session, $"attach pid={processId}", processId: processId, isAttach: true,
            applicationName: TryReadProcessName(processId)).ConfigureAwait(false);
    }

    /// <summary>
    /// v1 启动并附加：以 CREATE_SUSPENDED 启动目标进程（管道重定向捕获输出），挂起期间蹲守 CLR 启动
    /// （RegisterForRuntimeStartup，回调进入后运行时被门控在启动点），门内完成 attach 后才放行——
    /// 附加结构性地先于 Main 执行，进程停在 Main 前的初始同步点。
    /// 目标**无需自带启动延迟**（P9 以蹲守替换旧「固定等 1s」延迟窗口）；attach 后 agent 从容设断点
    /// （模块未加载登记 pending，加载后自动绑定）再 continue。
    /// workingDirectory：目标进程工作目录（默认空=目标 exe/dll 所在目录，对齐手动启动——目标产物写自己目录、
    /// 天然隔离；Web 应用等以 CWD 作 ContentRoot 的目标仍应显式传 bin/publish 目录以防静态资源定位错乱——R1）；
    /// environment：附加环境变量（KEY=VALUE 多行或分号组合，默认=继承 server 环境）。
    /// </summary>
    public Task<ActiveDebugSession> LaunchAndAttachAsync(string commandLine, int timeoutSeconds = 30,
        string workingDirectory = "", string environment = "", CancellationToken ct = default)
        => LaunchAndAttachAsync(commandLine, null, null, timeoutSeconds, workingDirectory, environment, ct);

    /// <summary>
    /// 启动并附加，额外允许宿主在启动前改写 <see cref="System.Diagnostics.ProcessStartInfo"/>（如 Startup Hook 注入）、
    /// 在进程创建后立即拿到同一 <see cref="System.Diagnostics.Process"/>（如绑定目标 pid）。
    /// <para>回调不等待 Agent Ready。可解析入口时由管理器推进至入口停点。</para>
    /// </summary>
    public async Task<ActiveDebugSession> LaunchAndAttachAsync(string commandLine,
        Action<System.Diagnostics.ProcessStartInfo>? configureStartInfo,
        Action<System.Diagnostics.Process>? onProcessStarted,
        int timeoutSeconds = 30, string workingDirectory = "", string environment = "",
        CancellationToken ct = default)
    {
        // 已取消的请求不创建目标进程：否则只能留下无主进程（与「取消失败保留操作事实」一致，先于副作用返回）。
        ct.ThrowIfCancellationRequested();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        var plan = CreateLaunchPlan(commandLine, workingDirectory, environment);
        var entryPoint = TryResolveEntryPoint(plan);
        var psi = plan.StartInfo;
        configureStartInfo?.Invoke(psi);
        // 挂起创建：主线程冻结期间完成管道与蹲守注册，注册前目标无法运行。
        var starter = SuspendedProcessLaunch.Start(psi);
        var process = starter.Process;

        var output = new ProcessOutputCapture();
        var transferred = false;
        System.Diagnostics.Process? exitProbe = null;
        SessionEventBuffer? entryBuffer = null;
        DebugSession? engineSession = null;
        try
        {
            onProcessStarted?.Invoke(process);

            var exited = CaptureOutputAndExit(starter, output);
            ct.ThrowIfCancellationRequested();
            // 失败时原 Process 会立即释放。趁主线程仍挂起，独立订阅同一目标的退出通知。
            exitProbe = System.Diagnostics.Process.GetProcessById(process.Id);
            var probeExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            exitProbe.Exited += (_, _) => probeExited.TrySetResult();
            exitProbe.EnableRaisingEvents = true;
            var registration = RegisterRuntimeStartup(process, plan, output);
            DebugBreakpoint? entryBreakpoint = null;
            long initialEntryStopSerial = 0;
            var resumed = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                starter.ResumeMainThread();
                resumed = true;
                await WaitForRuntimeStartedAsync(registration.RuntimeStarted, exited, process, plan, output,
                    deadline, ct).ConfigureAwait(false);
                engineSession = await DebugSession.AttachAsync(process.Id, ExpressionConditionEvaluator.Instance,
                    ct: ct, sourceLineResolver: SourceLineBreakpointResolver.Instance).ConfigureAwait(false);
                if (entryPoint is { } entry)
                {
                    entryBuffer = new SessionEventBuffer();
                    entryBuffer.Start(engineSession);
                    entryBreakpoint = await engineSession.SetBreakpointAsync(entry.ModuleName, entry.Token, 0, ct: ct).ConfigureAwait(false);
                }
            }
            finally
            {
                // 先放门再注销：原生 Unregister 会等待回调线程结束（门未放时阻塞至原生超时）。
                registration.Gate.Set();
                if (!resumed || registration.RuntimeStarted.IsCompleted || exited.IsCompleted)
                {
                    if (TryUnregisterForRuntimeStartup(registration.Shim, registration.UnregisterToken))
                    {
                        ReleaseStartupCallback(registration.Callback);
                        registration.Gate.Dispose();
                    }
                    else
                    {
                        // 注销未确认：原生侧仍可能回调，保留回调委托保活且不释放 Gate。
                        try { Actions.Log("launch", $"pid={process.Id}", "startup registration unregister failed; callback retained"); }
                        catch { /* 观察者异常不得影响启动失败清理。 */ }
                    }
                }
                else
                {
                    // Unregister 只尝试唤醒一次，继续事件尚未创建时注销会让稍后启动的 CLR 永久等待。
                    var abandoned = new AbandonedRegistration(registration.Shim, registration.UnregisterToken,
                        registration.Callback, registration.RuntimeStarted, registration.Gate, probeExited.Task, exitProbe, process.Id);
                    _abandonedRegistrations[abandoned] = 0;
                    exitProbe = null;
                    _ = CompleteAbandonedRegistrationAsync(abandoned);
                    try { Actions.Log("launch", $"pid={process.Id}", "startup registration cleanup deferred until runtime callback or target exit"); }
                    catch { /* 观察者异常只丢弃这条轨迹，不得影响已启动的收尾与回调保活 */ }
                }
            }

            if (entryBreakpoint is not null)
            {
                try
                {
                    await engineSession!.ContinueAsync(ct).ConfigureAwait(false);
                    initialEntryStopSerial = await WaitForEntryStopAsync(entryBuffer!, entryBreakpoint.Id, exited,
                        process, plan, output, deadline, ct).ConfigureAwait(false);
                    await engineSession.RemoveBreakpointAsync(entryBreakpoint.Id, ct).ConfigureAwait(false);
                }
                catch
                {
                    // 只释放本次引擎会话，绝不触碰管理器当前活动会话（可能是并发建立的另一实例）。
                    try { await ShutdownEngineSessionAsync(engineSession).ConfigureAwait(false); } catch { }
                    engineSession = null;
                    throw;
                }
            }

            var active = entryBuffer is null
                ? await ActivateAsync(engineSession!, $"launch+attach {commandLine}", output, process,
                    workingDirectory: plan.EffectiveWorkingDirectory, applicationName: ApplicationNameOf(plan),
                    launchResources: starter).ConfigureAwait(false)
                : await ActivateCoreAsync(engineSession!, entryBuffer, $"launch+attach {commandLine}", output, process,
                    0, plan.EffectiveWorkingDirectory, false, ApplicationNameOf(plan), starter, initialEntryStopSerial).ConfigureAwait(false);
            entryBuffer = null;
            transferred = true;
            return active;
        }
        catch
        {
            // 附加已成功但其后步骤失败：释放本次引擎会话（不经管理器书签），再由 finally 释放进程句柄。
            if (engineSession is not null && entryBuffer is not null)
            {
                try { await ShutdownEngineSessionAsync(engineSession).ConfigureAwait(false); } catch { }
                engineSession = null;
            }
            throw;
        }
        finally
        {
            exitProbe?.Dispose();
            if (entryBuffer is not null)
            {
                try { await entryBuffer.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (!transferred)
            {
                if (engineSession is not null)
                {
                    try { await ShutdownEngineSessionAsync(engineSession).ConfigureAwait(false); } catch { }
                }
                starter.Dispose();
                process.Dispose();
            }
        }
    }

    /// <summary>接上目标 stdout/stderr 独立排空（挂起创建的匿名管道读端），并返回「进程已退出」信号（已退出时立即完成）。</summary>
    private static Task CaptureOutputAndExit(SuspendedProcessLaunch starter, ProcessOutputCapture output)
    {
        var process = starter.Process;
        _ = CaptureLinesAsync(starter.StandardOutput, ProcessOutputStream.Stdout, output);
        _ = CaptureLinesAsync(starter.StandardError, ProcessOutputStream.Stderr, output);

        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 先订阅再开事件。
        process.Exited += (_, _) => exited.TrySetResult(true);
        process.EnableRaisingEvents = true;
        if (process.HasExited) exited.TrySetResult(true);
        return exited.Task;
    }

    private static async Task CaptureLinesAsync(StreamReader reader, ProcessOutputStream stream, ProcessOutputCapture output)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
                output.Append(stream, line);
        }
        catch
        {
            // 读端被会话释放处置（进程继续独立运行、输出捕获随会话结束）：排空任务静默终止，与旧 BeginOutputReadLine 的进程级排空同语义。
        }
    }

    /// <summary>
    /// 蹲守 CLR 启动：回调进入后阻塞在门上（dbgshim 在回调返回前不放行运行时 ContinueStartupEvent），
    /// 调用方在门内完成附加后放门。回调的 <paramref name="hr"/> 是启动结果，非 S_OK 视为失败而非「已启动」。
    /// </summary>
    private static (DbgShim Shim, IntPtr UnregisterToken, PSTARTUP_CALLBACK Callback,
        Task<(bool Started, HRESULT Hr)> RuntimeStarted, ManualResetEventSlim Gate)
        RegisterRuntimeStartup(System.Diagnostics.Process process, LaunchTargetPlan plan, ProcessOutputCapture output)
    {
        var shim = DbgShimLoader.Load();
        // 结果为值而非异常：超时/取消后无人再 await，避免未观察的异常任务。
        var runtimeStarted = new TaskCompletionSource<(bool Started, HRESULT Hr)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ManualResetEventSlim(false);
        PSTARTUP_CALLBACK onStart = (pCordb, _, hr) =>
        {
            runtimeStarted.TrySetResult((hr == HRESULT.S_OK, hr));
            try
            {
                if (hr == HRESULT.S_OK) gate.Wait();
            }
            finally
            {
                // 成功路径的 pCordb 所有权归回调，本实现不使用它（Engine 另建 ICorDebug），必须在此释放。
                if (pCordb != IntPtr.Zero) _ = System.Runtime.InteropServices.Marshal.Release(pCordb);
            }
        };
        // 原生侧只有函数指针，不构成托管引用：注册前先由进程级集合保活，注销确认成功后才释放。
        RetainStartupCallback(onStart);
        try
        {
            return (shim, shim.RegisterForRuntimeStartup(process.Id, onStart), onStart, runtimeStarted.Task, gate);
        }
        catch (Exception ex)
        {
            ReleaseStartupCallback(onStart);
            if (process.HasExited)
                throw new InvalidOperationException(DescribeEarlyExit(plan, process, output), ex);
            throw;
        }
    }

    private static bool TryUnregisterForRuntimeStartup(DbgShim? shim, IntPtr token)
    {
        if (shim is null || token == IntPtr.Zero) return false;
        try { return shim.TryUnregisterForRuntimeStartup(token) == HRESULT.S_OK; }
        catch { return false; }
    }

    /// <summary>一份已放弃的启动注册：等待运行时回调或目标退出后尝试注销；回调委托由进程级集合独立保活。</summary>
    private sealed class AbandonedRegistration(
        DbgShim shim, IntPtr token, PSTARTUP_CALLBACK callback,
        Task<(bool Started, HRESULT Hr)> runtimeStarted, ManualResetEventSlim gate,
        Task exited, System.Diagnostics.Process exitProbe, int processId)
    {
        public DbgShim Shim { get; } = shim;
        public IntPtr Token { get; } = token;
        public PSTARTUP_CALLBACK Callback { get; } = callback;
        public Task<(bool Started, HRESULT Hr)> RuntimeStarted { get; } = runtimeStarted;
        public ManualResetEventSlim Gate { get; } = gate;
        public Task Exited { get; } = exited;
        public System.Diagnostics.Process ExitProbe { get; } = exitProbe;
        public int ProcessId { get; } = processId;
    }

    private async Task CompleteAbandonedRegistrationAsync(AbandonedRegistration abandoned)
    {
        var released = false;
        try
        {
            await Task.WhenAny(abandoned.RuntimeStarted, abandoned.Exited).ConfigureAwait(false);
            if (TryUnregisterForRuntimeStartup(abandoned.Shim, abandoned.Token))
            {
                ReleaseStartupCallback(abandoned.Callback);
                released = true;
            }
            else
            {
                // 注销未确认：继续保活回调，Gate 留给可能进入的原生回调使用。
                LogAbandonedRegistration(abandoned, "放弃的 CLR 启动注册注销失败");
            }
        }
        catch (Exception ex)
        {
            LogAbandonedRegistration(abandoned, $"放弃的 CLR 启动注册收尾异常：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _abandonedRegistrations.TryRemove(abandoned, out _);
            if (released) abandoned.Gate.Dispose();
            try { abandoned.ExitProbe.Dispose(); }
            catch (Exception ex) { LogAbandonedRegistration(abandoned, $"放弃的 CLR 启动注册退出探针释放失败：{ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private void LogAbandonedRegistration(AbandonedRegistration abandoned, string message)
    {
        try { Actions.Log("launch", $"pid={abandoned.ProcessId}", $"{message}（token=0x{abandoned.Token.ToInt64():X}）"); }
        catch { /* 轨迹观察者异常不得让收尾路径逃逸为未观察故障 */ }
    }

    /// <summary>
    /// 等 CLR 启动：与进程退出、截止、取消竞速。进程先退出立即抛带退出码/输出尾行的中文诊断；
    /// 取消/超时直接透传（由调用方 finally 统一注销与释放）。
    /// </summary>
    private static async Task WaitForRuntimeStartedAsync(Task<(bool Started, HRESULT Hr)> runtimeStarted, Task exited,
        System.Diagnostics.Process process, LaunchTargetPlan plan, ProcessOutputCapture output,
        DateTimeOffset deadline, CancellationToken ct)
    {
        Task completed;
        try
        {
            completed = await Task.WhenAny(runtimeStarted, exited)
                .WaitAsync(Remaining(deadline), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"等待目标进程 CLR 启动超时（pid={process.Id}）。");
        }
        if (ReferenceEquals(completed, exited))
            throw new InvalidOperationException(DescribeEarlyExit(plan, process, output));

        var (started, hr) = await runtimeStarted.ConfigureAwait(false);
        if (!started)
        {
            // 启动通知失败与进程退出竞速：目标已退出时统一给「过早退出」事实（含退出码/输出尾行）。
            if (process.HasExited)
                throw new InvalidOperationException(DescribeEarlyExit(plan, process, output));
            throw new InvalidOperationException(
                $"目标进程运行时启动通知失败（HRESULT=0x{unchecked((uint)hr):X8}，pid={process.Id}）。");
        }
    }

    /// <summary>
    /// 解析目标托管程序集的入口点（方法 token + 模块文件名）：apphost exe 取同目录同名 dll，
    /// dotnet &lt;dll&gt; 取目标 dll 本身。无元数据/无入口点/单文件等不可解析情形返回 null——
    /// 调用方回退为「附加后直接返回」语义（冻结于启动期），不假定运行时结构。
    /// </summary>
    private static (string ModuleName, int Token)? TryResolveEntryPoint(LaunchTargetPlan plan)
    {
        try
        {
            var path = plan.TargetAssemblyPath;
            if (path is null || !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = Path.ChangeExtension(plan.ExecutablePath, ".dll");
                path = File.Exists(candidate) ? candidate : null;
            }
            if (path is null || !File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata) return null;
            var token = peReader.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;
            // 入口为方法 token（0x06xxxxxx）才可设 IL 断点；相对虚拟地址形式（原生入口）返回 null 回退。
            if (token == 0 || (token & 0xFF000000) != 0x06000000) return null;
            return (Path.GetFileName(path), token);
        }
        catch
        {
            return null;
        }
    }

    private static TimeSpan Remaining(DateTimeOffset deadline)
    {
        var remaining = deadline - DateTimeOffset.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static async Task<long> WaitForEntryStopAsync(SessionEventBuffer buffer, int entryBreakpointId, Task exited,
        System.Diagnostics.Process process, LaunchTargetPlan plan, ProcessOutputCapture output,
        DateTimeOffset deadline, CancellationToken ct)
    {
        var stopTask = buffer.WaitForStopAsync(Remaining(deadline), ct);
        var completed = await Task.WhenAny(stopTask, exited).ConfigureAwait(false);
        if (ReferenceEquals(completed, exited))
            throw new InvalidOperationException(DescribeEarlyExit(plan, process, output));
        ct.ThrowIfCancellationRequested();
        var stop = await stopTask.ConfigureAwait(false);
        if (stop is null || stop.BreakpointId != entryBreakpointId
            || buffer.CurrentState != DebugSessionState.Stopped)
        {
            throw new InvalidOperationException(
                $"目标进程未在总时限内停在入口点（状态 {buffer.CurrentState}{(process.HasExited ? $"，{DescribeEarlyExit(plan, process, output)}" : "")}）。");
        }
        return stop.StopSerial;
    }

    private async Task ShutdownEngineSessionAsync(DebugSession? session)
    {
        if (session is null) return;
        try { await session.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Actions.Log("launch", session.SessionId, ex.Message); }
    }

    private static string DescribeEarlyExit(LaunchTargetPlan plan, System.Diagnostics.Process process,
        ProcessOutputCapture output)
    {
        int? exitCode = null;
        try { if (process.HasExited) exitCode = process.ExitCode; } catch { /* 句柄已释放：无退出码可读 */ }
        var tailText = string.Join(" / ", output.Tail(5).Select(l => l.Text));
        return $"目标进程过早退出（{plan.ExecutablePath}{(exitCode is null ? "" : $"，exitCode={exitCode}")}），未等到 CLR 启动。"
            + (tailText.Length > 0 ? $" 目标输出：{tailText}" : "");
    }

    /// <summary>launch 目标应用名：优先目标 dll（<c>dotnet &lt;dll&gt;</c>），否则 apphost exe，均取文件名（不含扩展名）。</summary>
    private static string? ApplicationNameOf(LaunchTargetPlan plan)
    {
        var target = plan.TargetAssemblyPath ?? plan.ExecutablePath;
        var name = Path.GetFileNameWithoutExtension(target);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>attach 目标应用名：读目标进程名（OS 身份，不触发目标代码）；进程已退出/无权限时 null。</summary>
    private static string? TryReadProcessName(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch { return null; }
    }

    /// <summary>关闭活动会话（断开调试，进程继续独立运行）。断开成功后才置空活动会话——
    /// 断开失败时如实抛出并保留会话书签，避免「报已断开/无会话但引擎仍挂着」的不一致。</summary>
    public async Task CloseAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        var cleared = false;
        try
        {
            ActiveDebugSession? toClose;
            lock (_gate) toClose = _active;
            if (toClose is not null)
            {
                await toClose.Session.DisconnectAsync(ct).ConfigureAwait(false); // 失败抛中文（不静默）；此时 _active 保留
                lock (_gate) { if (ReferenceEquals(_active, toClose)) { _active = null; cleared = true; } }
                await toClose.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycle.Release();
            if (cleared) NotifyActiveSessionChanged(null);
        }
    }

    /// <summary>
    /// 撤销当前会话，由引擎在命令泵执行有界断开，不终止目标。释放未确认时传播错误，书签不恢复。
    /// </summary>
    public async Task<bool> ForceResetAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        ActiveDebugSession? toClose = null;
        try
        {
            lock (_gate) { toClose = _active; _active = null; }
            if (toClose is null) return false;
            // 引擎释放本身包含有界断开。额外先排一次断开会在泵被占住时无限等待。
            await toClose.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
            if (toClose is not null) NotifyActiveSessionChanged(null);
        }
        return true;
    }

    /// <summary>
    /// 终止活动会话的目标进程（强制结束，非正常退出）并关闭会话。返回是否存在被终止的活动会话。
    /// 与 <see cref="CloseAsync"/> 的区别：Close 只断开调试（目标继续运行），本方法结束目标进程——调试/验证收口用。
    /// <para>引擎终止失败时：launch 会话用 OS 句柄兜底强杀；仍存活（或 attach 会话不可判定）则**抛出**，
    /// 由宿主如实报「终止失败」——不再静默吞后误报「已终止」。</para>
    /// </summary>
    public async Task<bool> TerminateAsync(int exitCode = 0, CancellationToken ct = default)
    {
        // 互斥不等取消：取消语义必须由引擎命令判定（未执行 → DebugCommandCanceledException）。
        // 若在此处用 ct 等锁，取消会在拿到锁前抛出，混同于「已执行」路径而丢失「未执行」事实；
        // 拿锁本身很短，真正的取消仍由引擎命令完成。
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        var cleared = false;
        try
        {
            ActiveDebugSession? toClose;
            lock (_gate) toClose = _active;
            if (toClose is null) return false;

            Exception? error;
            try
            {
                await toClose.Session.TerminateAsync(exitCode, ct).ConfigureAwait(false);
                error = null;
            }
            catch (DebugCommandCanceledException)
            {
                // 取消且未执行：目标未动、会话仍有效。保留书签并如实上报取消——
                // 绝不能落入下面的「终止失败 → OS 强杀」兜底（那会把一次未执行的取消变成误杀）。
                throw;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            // 终止命令已执行（成功或真失败）：此时才摘除活动会话。
            lock (_gate) { if (ReferenceEquals(_active, toClose)) { _active = null; cleared = true; } }

            // 引擎终止未成功时，launch 会话用 OS 句柄直接强杀（ICorDebug 的「必须先停」约束对 Win32 TerminateProcess 不适用）。
            if (error is not null && toClose.HasLaunchedProcess)
                toClose.TryKillLaunchedProcess();

            // 是否仍有存活目标：launch 会话可判定；attach 会话无 OS 句柄 → 不可判定，按失败上报。
            var failed = error is not null && (!toClose.HasLaunchedProcess || toClose.IsLaunchedProcessAlive());

            await toClose.DisposeAsync().ConfigureAwait(false);

            if (failed) throw error!;
            return true;
        }
        finally
        {
            _lifecycle.Release();
            if (cleared) NotifyActiveSessionChanged(null);
        }
    }

    /// <summary>会话摘要（供 debug_wait）。无活动会话返回 null。</summary>
    public DebugSessionInfo? GetInfo()
    {
        var active = Active;
        if (active is null) return null;
        return new DebugSessionInfo(
            active.Session.SessionId,
            "active",
            active.Buffer.CurrentState,
            DateTimeOffset.UtcNow,
            active.Buffer.LastStop,
            BreakpointCount(active));
    }

    private static int BreakpointCount(ActiveDebugSession active) => 0; // v1 断点计数由工具层维护，此处占位

    private async Task<ActiveDebugSession> ActivateAsync(DebugSession session, string target,
        ProcessOutputCapture? output = null, System.Diagnostics.Process? process = null, int processId = 0,
        string? workingDirectory = null, bool isAttach = false, string? applicationName = null,
        IDisposable? launchResources = null)
    {
        var buffer = new SessionEventBuffer();
        buffer.Start(session);
        return await ActivateCoreAsync(session, buffer, target, output, process, processId, workingDirectory, isAttach, applicationName, launchResources).ConfigureAwait(false);
    }

    private async Task<ActiveDebugSession> ActivateCoreAsync(DebugSession session, SessionEventBuffer buffer, string target,
        ProcessOutputCapture? output, System.Diagnostics.Process? process, int processId,
        string? workingDirectory, bool isAttach, string? applicationName, IDisposable? launchResources, long initialEntryStopSerial = 0)
    {
        var active = new ActiveDebugSession(session, buffer, Actions, output, process, processId, workingDirectory,
            isAttach, applicationName, launchResources) { InitialEntryStopSerial = initialEntryStopSerial };
        if (process is not null && output is not null)
        {
            process.Exited += (_, _) =>
            {
                try { active.ExitCode ??= process.ExitCode; } catch { }
                try { output.AppendSystem($"[进程已退出 exitCode={process.ExitCode}]"); } catch { }
            };
        }

        ActiveDebugSession? old;
        // 与 Termination/Close/ForceReset 共用生命周期互斥：替换不能被并发的终止/关闭穿插，
        // 否则旧会话会被后台释放与终止路径各释放一次。此处只做交换，持有时间极短。
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate) { old = _active; _active = active; }
        }
        finally
        {
            _lifecycle.Release();
        }

        // 替换旧活动会话：后台断开+释放，不阻塞新会话建立。
        if (old is not null) _ = DisposeSupersededAsync(old);
        NotifyActiveSessionChanged(active);
        return active;
    }

    /// <summary>
    /// 替换后的旧会话由引擎执行有界断开，释放失败只记入原会话的诊断。
    /// </summary>
    private static async Task DisposeSupersededAsync(ActiveDebugSession old)
    {
        try { await old.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            try { old.Actions.Log("dispose", old.Session.SessionId, ex.Message); } catch { }
        }
    }

    /// <summary>宿主退出时撤销会话，未确认的引擎清理交给宿主报告。</summary>
    public async ValueTask DisposeAsync()
    {
        // 有界关停：只清零管理器侧的待处理计数，不等待原生注销。在途收尾继续等待运行时回调或目标退出后注销；
        // 回调委托由进程级集合保活，关停不会释放原生仍可能调用的委托。
        _abandonedRegistrations.Clear();
        await ForceResetAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 解析并构建启动目标：支持带引号的 apphost 路径、<c>dotnet &lt;dll&gt;</c>；参数保持原样（不重新拼接），
    /// 空工作目录默认目标所在目录（apphost=exe 目录，dotnet dll=程序集目录）。
    /// 调试启动与宿主普通启动共用此配置。
    /// </summary>
    public static LaunchTargetPlan CreateLaunchPlan(string commandLine, string workingDirectory = "", string environment = "")
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            throw new InvalidOperationException("命令行不能为空。");

        var index = 0;
        var executable = ReadToken(commandLine, ref index);
        if (executable.Length == 0)
            throw new InvalidOperationException("命令行未给出可执行文件。");
        var arguments = commandLine[index..].TrimStart();

        var executablePath = ResolveExecutable(executable);
        var isDotnetHost = IsDotnetHost(executable);
        var targetAssembly = executablePath;
        if (isDotnetHost) (targetAssembly, arguments) = ResolveDotnetTarget(arguments, workingDirectory);
        if (targetAssembly is not null && !File.Exists(targetAssembly))
            throw new InvalidOperationException(isDotnetHost
                ? $"目标程序集不存在：{targetAssembly}"
                : $"目标文件不存在：{targetAssembly}");

        var effectiveWorkingDirectory = ResolveWorkingDirectory(workingDirectory, executablePath, targetAssembly, isDotnetHost);
        var startInfo = new System.Diagnostics.ProcessStartInfo(executablePath, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 目标 stdin 也必须重定向：否则 .NET 把宿主 STD_INPUT 句柄交给子进程，MCP server 的 stdio 输入
            // 会被目标读取抢占。重定向后启动即关闭写端（LaunchTargetPlan.CloseStandardInput）给目标明确 EOF。
            RedirectStandardInput = true,
            // 调试目标后台运行：隐藏控制台窗口（避免每次启动弹命令框；输出已重定向不丢失）
            CreateNoWindow = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            WorkingDirectory = effectiveWorkingDirectory,
        };
        if (!string.IsNullOrWhiteSpace(environment))
            ApplyEnvironment(startInfo, environment);
        return new LaunchTargetPlan(startInfo, executablePath, arguments, targetAssembly, effectiveWorkingDirectory, isDotnetHost);
    }

    /// <summary>读取命令行中的一个 token（支持双引号；反斜杠转义的引号按字面量处理）。</summary>
    private static string ReadToken(string text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
        if (index >= text.Length) return "";
        if (text[index] != '"')
        {
            var start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index])) index++;
            return text[start..index];
        }

        index++;
        var token = new System.Text.StringBuilder();
        while (index < text.Length)
        {
            var ch = text[index];
            if (ch == '\\' && index + 1 < text.Length && text[index + 1] == '"')
            {
                token.Append('"');
                index += 2;
                continue;
            }
            if (ch == '"')
            {
                index++;
                return token.ToString();
            }
            token.Append(ch);
            index++;
        }
        throw new InvalidOperationException("命令行引号未闭合。");
    }

    /// <summary>把可执行文件名解析为绝对路径（含目录则按当前目录解析，否则搜索 PATH）。</summary>
    private static string ResolveExecutable(string executable)
    {
        var probe = executable.Trim();
        if (probe.Length == 0) throw new InvalidOperationException("命令行未给出可执行文件。");
        if (Path.IsPathRooted(probe)
            || probe.Contains(Path.DirectorySeparatorChar)
            || probe.Contains(Path.AltDirectorySeparatorChar))
        {
            var full = Path.GetFullPath(probe);
            if (!File.Exists(full)) throw new InvalidOperationException($"目标文件不存在：{full}");
            return full;
        }

        var local = Path.GetFullPath(probe);
        if (File.Exists(local)) return local;
        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var directory = raw.Trim('"');
            if (directory.Length == 0) continue;
            var candidate = Path.Combine(directory, probe);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            if (Path.GetExtension(probe).Length == 0 && File.Exists(candidate + ".exe"))
                return Path.GetFullPath(candidate + ".exe");
        }
        throw new InvalidOperationException($"未找到可执行文件：{probe}（相对当前工作目录或 PATH）。");
    }

    private static bool IsDotnetHost(string executable)
        => string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase);

    /// <summary>从 <c>dotnet</c> 的参数中取首个 .dll（跳过 <c>exec</c>）；无法识别返回 null（不假定支持）。</summary>
    private static (string? Target, string Arguments) ResolveDotnetTarget(string arguments, string workingDirectory)
    {
        var index = 0;
        var tokenStart = 0;
        var token = ReadToken(arguments, ref index);
        if (string.Equals(token, "exec", StringComparison.OrdinalIgnoreCase))
        {
            tokenStart = index;
            while (tokenStart < arguments.Length && char.IsWhiteSpace(arguments[tokenStart])) tokenStart++;
            token = ReadToken(arguments, ref index);
        }
        if (token.Length == 0 || token.StartsWith('-') || !token.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return (null, arguments);
        var root = string.IsNullOrWhiteSpace(workingDirectory) ? Directory.GetCurrentDirectory() : Path.GetFullPath(workingDirectory);
        var target = Path.GetFullPath(token, root);
        return (target, Path.IsPathFullyQualified(token) ? arguments : $"{arguments[..tokenStart]}\"{target}\"{arguments[index..]}");
    }

    private static string ResolveWorkingDirectory(
        string workingDirectory, string executablePath, string? targetPath, bool isDotnetHost)
    {
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var explicitDirectory = Path.GetFullPath(workingDirectory);
            if (!Directory.Exists(explicitDirectory))
                throw new InvalidOperationException($"工作目录不存在：{explicitDirectory}");
            return explicitDirectory;
        }

        var defaultDirectory = isDotnetHost
            ? (targetPath is null ? Directory.GetCurrentDirectory() : Path.GetDirectoryName(targetPath))
            : Path.GetDirectoryName(executablePath);
        return string.IsNullOrEmpty(defaultDirectory) ? Directory.GetCurrentDirectory() : defaultDirectory;
    }

    /// <summary>把 KEY=VALUE 多行/分号组合的附加环境变量写入 psi（空行/无 = 的项忽略）。</summary>
    private static void ApplyEnvironment(System.Diagnostics.ProcessStartInfo psi, string environment)
    {
        foreach (var line in environment.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = line.IndexOf('=');
            if (eq > 0 && line[..eq].Trim().Equals("DOTNET_STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment["DOTNET_STARTUP_HOOKS"] = line[(eq + 1)..].Trim();
                continue;
            }
            foreach (var raw in line.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                var key = raw[..eq].Trim();
                if (key.Length > 0) psi.Environment[key] = raw[(eq + 1)..].Trim();
            }
        }
    }
}
