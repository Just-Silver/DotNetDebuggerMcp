using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

/// <summary>
/// 显式接入与 Startup Hook 共用的单次初始化核心：
/// 只在 UI 线程创建目标并同步捕获框架状态，IPC 就绪在后台完成；停止时释放退出订阅，旧代次回调不触碰新实例。
/// </summary>
internal static class WpfAgentLifecycle
{
    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<Application, ExplicitStartup> ExplicitStarts = new();
    private static Session? _current;
    private static DispatcherOperation<Task<Exception?>>? _queuedHookStart;
    private sealed record ExplicitStartup(Task<Exception?> Receipt);

    public static Task? TryStartFromStartupHookAsync(Action<string> updateStage, CancellationToken cancellationToken)
    {
        if (Application.Current is not { } application) return null;
        var dispatcher = application.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return Task.FromCanceled(new CancellationToken(canceled: true));

        lock (Gate)
        {
            if (ExplicitStarts.TryGetValue(application, out var explicitStartup))
            {
                updateStage("observing-explicit-startup");
                return ObserveStartupAsync(explicitStartup.Receipt);
            }
            if (_queuedHookStart is { } pending) return ObserveHookStartAsync(pending);

            DispatcherOperation<Task<Exception?>>? operation = null;
            operation = dispatcher.InvokeAsync(() =>
            {
                lock (Gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(_queuedHookStart, operation) || dispatcher.HasShutdownStarted)
                        throw new OperationCanceledException();
                    _queuedHookStart = null;
                    if (ExplicitStarts.TryGetValue(application, out var explicitDuringQueue))
                    {
                        updateStage("observing-explicit-startup");
                        return explicitDuringQueue.Receipt;
                    }
                    updateStage("initializing");
                    return StartOnUi(application, hookOwnsDiagnostics: true);
                }
            }, DispatcherPriority.Normal, cancellationToken);
            _queuedHookStart = operation;
            if (operation.Status != DispatcherOperationStatus.Aborted) updateStage("dispatcher-queued");
            return ObserveHookStartAsync(operation);
        }
    }

    private static async Task ObserveHookStartAsync(DispatcherOperation<Task<Exception?>> operation)
    {
        try
        {
            await ObserveStartupAsync(operation.Task.Unwrap()).ConfigureAwait(false);
        }
        finally
        {
            lock (Gate)
            {
                if (ReferenceEquals(_queuedHookStart, operation)) _queuedHookStart = null;
            }
        }
    }

    private static async Task ObserveStartupAsync(Task<Exception?> startup)
    {
        if (await startup.ConfigureAwait(false) is { } error)
            ExceptionDispatchInfo.Throw(error);
    }

    /// <summary>后台线程探测：只投递到已存在 Application 的 Dispatcher，未就绪返回 false。</summary>
    public static bool TryStartFromStartupHook()
    {
        var application = Application.Current;
        if (application is null) return false;

        var dispatcher = application.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return false;

        try
        {
            if (dispatcher.CheckAccess())
                Start(application);
            else
                dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => Start(application)));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void Start(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        var dispatcher = application.Dispatcher;
        if (!dispatcher.CheckAccess())
        {
            // 越线程调用只投递，绝不在错误线程读取 MainWindow/创建目标。
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
            dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => Start(application)));
            return;
        }

        lock (Gate)
        {
            var startup = StartOnUi(application, hookOwnsDiagnostics: false);
            ExplicitStarts.Remove(application);
            ExplicitStarts.Add(application, new ExplicitStartup(startup));
        }
    }

    private static Task<Exception?> StartOnUi(Application application, bool hookOwnsDiagnostics)
    {
        lock (Gate)
        {
            if (_current is { IsActive: true } active) return active.Startup;
            var session = new Session(application, hookOwnsDiagnostics);
            _current = session;
            // 发布与启动同步前缀必须在同一临界区：Begin 会在 UI 线程订阅退出并记录启动任务，
            // 若先解锁，Stop 可在这之间清理并释放取消源，随后 Begin 再订阅/创建目标就无人回收。
            session.Begin();
            return session.Startup;
        }
    }

    public static void Stop()
    {
        Session? session;
        DispatcherOperation? pending;
        lock (Gate)
        {
            pending = _queuedHookStart;
            _queuedHookStart = null;
            session = _current;
            _current = null;
            if (session is not null && Application.Current is { } application && ExplicitStarts.Remove(application))
                ExplicitStarts.Add(application, new ExplicitStartup(Task.FromResult<Exception?>(new OperationCanceledException())));
        }

        // 默认不在调用线程（通常是 UI 线程）等待服务端/连接收尾，避免阻塞业务 UI。
        pending?.Abort();
        session?.Stop(waitForShutdown: false);
    }

    private static void Detach(Session session)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_current, session)) _current = null;
        }
    }

    private static void DetachForShutdown(Session session, Application application)
    {
        DispatcherOperation? pending;
        lock (Gate)
        {
            if (!ReferenceEquals(_current, session)) return;
            _current = null;
            pending = _queuedHookStart;
            _queuedHookStart = null;
            ExplicitStarts.Remove(application);
            ExplicitStarts.Add(application, new ExplicitStartup(Task.FromResult<Exception?>(new OperationCanceledException())));
        }
        pending?.Abort();
    }

    private sealed class Session
    {
        private readonly Application _application;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly ExitEventHandler _exitHandler;
        private readonly EventHandler _processExitHandler;
        private readonly bool _hookOwnsDiagnostics;
        private AgentServer? _server;
        private Task<Exception?>? _startTask;
        private int _stopRequested;
        private int _cleaned;

        public Session(Application application, bool hookOwnsDiagnostics)
        {
            _application = application;
            _hookOwnsDiagnostics = hookOwnsDiagnostics;
            _exitHandler = (_, _) => StopForShutdown();
            _processExitHandler = (_, _) => StopForShutdown();
        }

        public bool IsActive => Volatile.Read(ref _stopRequested) == 0;
        public Task<Exception?> Startup => _startTask!;

        public void Begin()
        {
            _application.Exit += _exitHandler;
            AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
            _startTask = StartCoreAsync();
        }

        public void Stop(bool waitForShutdown)
        {
            if (Interlocked.Exchange(ref _stopRequested, 1) != 0)
            {
                if (waitForShutdown) WaitForCleanup();
                return;
            }

            Detach(this);
            try { _cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            if (waitForShutdown) WaitForCleanup();
            else _ = CompleteStopAsync();
        }

        private void StopForShutdown()
        {
            Interlocked.Exchange(ref _stopRequested, 1);
            DetachForShutdown(this, _application);
            try { _cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            WaitForCleanup();
        }

        private void WaitForCleanup()
        {
            var startTask = _startTask;
            if (startTask is not null && !startTask.IsCompleted)
            {
                try { startTask.Wait(TimeSpan.FromSeconds(2)); }
                catch (Exception) { }
            }

            var server = TakeServer();
            if (server is not null)
            {
                try { server.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); }
                catch (Exception) { }
            }
            Cleanup();
        }

        private async Task CompleteStopAsync()
        {
            try
            {
                var startTask = _startTask;
                if (startTask is not null)
                {
                    try { await startTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                    catch (Exception) { }
                }

                var server = TakeServer();
                if (server is not null) await DisposeServerAsync(server).ConfigureAwait(false);
            }
            finally
            {
                Cleanup();
            }
        }

        private AgentServer? TakeServer()
        {
            lock (Gate)
            {
                var server = _server;
                _server = null;
                return server;
            }
        }

        private async Task<Exception?> StartCoreAsync()
        {
            var diagnostics = _hookOwnsDiagnostics ? default : AgentInitializationDiagnostics.Begin("WPF");
            AgentInitializationDiagnostics.UpdateStage(diagnostics, "initializing");
            try
            {
                // 必须在 UI 线程构造：目标在构造函数中读取框架状态。
                var target = new WpfAgentTarget(_application);

                var server = await AgentServer.StartAsync(target, cancellationToken: _cancellation.Token)
                    .ConfigureAwait(false);
                bool adopted;
                lock (Gate)
                {
                    adopted = IsActive && ReferenceEquals(_current, this);
                    if (adopted) _server = server;
                }
                if (!adopted)
                {
                    // 已停止或被新代次替代：本次结果回收完成后再结束启动任务，避免留下迟到发现记录。
                    await DisposeServerAsync(server).ConfigureAwait(false);
                    AgentInitializationDiagnostics.Canceled(diagnostics, "initialization-canceled");
                    return new OperationCanceledException();
                }

                AgentInitializationDiagnostics.Succeeded(diagnostics);
                QueueTitleRefresh(server, target);
                return null;
            }
            catch (OperationCanceledException ex) when (Volatile.Read(ref _stopRequested) != 0)
            {
                AgentInitializationDiagnostics.Canceled(diagnostics, "initialization-canceled");
                Cleanup();
                return ex;
            }
            catch (Exception ex)
            {
                // 只记录异常类型；失败不得影响目标应用主流程。
                AgentInitializationDiagnostics.Failed(diagnostics, ex);
                System.Diagnostics.Debug.WriteLine("[sharpsight-agent] start failed: " + ex);
                Cleanup();
                return ex;
            }
        }

        private void QueueTitleRefresh(AgentServer server, WpfAgentTarget target)
        {
            try
            {
                _application.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    // OnStartup 阶段 MainWindow 往往还没创建；延后一次刷新。
                    // 与停止共用 Gate：旧代次不得在服务端释放后又写回发现文件。
                    lock (Gate)
                    {
                        if (!ReferenceEquals(_current, this) || !IsActive) return;
                        if (ReferenceEquals(_server, server)) server.RefreshMainWindowTitle(target.MainWindowTitle);
                    }
                }));
            }
            catch (Exception)
            {
                // 应用正在退出时排队失败不影响应用。
            }
        }

        private void Cleanup()
        {
            if (Interlocked.Exchange(ref _cleaned, 1) != 0) return;
            Detach(this);

            // Application.Exit 的增删都要求 UI 线程；收尾常在后台线程执行，必须投回 UI 线程移除。
            AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
            RunOnUiThread(() => _application.Exit -= _exitHandler);

            DisposeCancellation();
        }

        private void RunOnUiThread(Action action)
        {
            var dispatcher = _application.Dispatcher;
            if (dispatcher.CheckAccess())
            {
                action();
                return;
            }
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
            try
            {
                dispatcher.InvokeAsync(action, DispatcherPriority.Normal).Task.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception) { }
        }

        private void DisposeCancellation()
        {
            // 启动任务可能仍在收尾；CTS 要等它结束再释放，避免迟到的取消检查碰到已释放的源。
            var startTask = _startTask;
            if (startTask is null || startTask.IsCompleted)
            {
                _cancellation.Dispose();
                return;
            }
            _ = startTask.ContinueWith(
                _ => _cancellation.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static async Task DisposeServerAsync(AgentServer server)
        {
            try { await server.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { }
        }
    }
}
