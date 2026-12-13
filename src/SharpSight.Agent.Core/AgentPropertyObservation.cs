namespace SharpSight.Agent.Core;

public sealed class AgentPropertyObservation(int nodeId, string property, AgentDiagnosticValue initial)
{
    private readonly object _gate = new();
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Change> _changes = [];
    private readonly AgentDiagnosticValue _initial = initial;
    private AgentDiagnosticValue _current = initial;
    private DateTimeOffset _endedAt;
    private int _total;
    private Action? _cleanup;
    private bool _released;

    /// <summary>最近一次退订失败的异常类型名，供诊断日志记录；只留类型名，不把异常对象挂到保留的观察上。</summary>
    internal string? CleanupFailureName { get; private set; }

    public Task<string> Completion => _ended.Task;

    public void SetCleanup(Action cleanup) => _cleanup = cleanup;

    /// <summary>框架证据变化：旧/新值由事件真实携带，时间与线程在调用线程就地采集。</summary>
    public void Record(AgentDiagnosticValue oldValue, AgentDiagnosticValue newValue, string? propertyName = null)
    {
        lock (_gate)
        {
            if (Completion.IsCompleted) return;
            _current = newValue;
            _total++;
            if (_changes.Count < AgentProtocol.MaxPropertyChangeSamples)
                _changes.Add(NewChange(propertyName, oldValue, newValue, null, null, null));
        }
    }

    /// <summary>业务属性变化：事件不携带旧/新值，按无证据记录；属性名为空表示全部变化。</summary>
    internal void RecordPropertyChange(string propertyName)
    {
        lock (_gate)
        {
            if (Completion.IsCompleted) return;
            _total++;
            if (_changes.Count < AgentProtocol.MaxPropertyChangeSamples)
                _changes.Add(NewChange(propertyName, null, null, null, null, null));
        }
    }

    /// <summary>业务集合变化：只记录事件自带的动作、条数与索引，不触碰集合条目。</summary>
    internal void RecordCollectionChange(string action, int? count, int? index)
    {
        lock (_gate)
        {
            if (Completion.IsCompleted) return;
            _total++;
            if (_changes.Count < AgentProtocol.MaxPropertyChangeSamples)
                _changes.Add(NewChange(null, null, null, action, count, index));
        }
    }

    public void End(string reason)
    {
        lock (_gate)
        {
            if (Completion.IsCompleted) return;
            _endedAt = DateTimeOffset.UtcNow;
            _ended.SetResult(reason);
        }
    }

    internal AgentPropertyWatchResult Result(string reason)
    {
        lock (_gate)
        {
            var changes = new AgentPropertyChange[_changes.Count];
            for (var i = 0; i < _changes.Count; i++)
            {
                var change = _changes[i];
                changes[i] = new(change.At, change.OldValue ?? AgentDiagnosticValues.Unknown,
                    change.NewValue ?? AgentDiagnosticValues.Unknown);
            }
            return new(nodeId, property, _started, _endedAt, reason, _initial, _current, _total, changes);
        }
    }

    internal AgentObjectWatchResult ObjectResult(AgentObjectWatchRequest request, string reason, string cleanup)
    {
        lock (_gate)
        {
            var changes = new AgentObjectWatchChange[_changes.Count];
            for (var i = 0; i < _changes.Count; i++)
            {
                var change = _changes[i];
                changes[i] = new(change.At, change.ThreadId, change.ThreadName, change.Property ?? "",
                    change.OldValue, change.NewValue, change.CollectionAction, change.CollectionCount,
                    change.CollectionIndex);
            }
            return new(request.Kind, request.Reference, request.NodeId, request.Property ?? "",
                _started, _endedAt, reason, _initial, _current, _total, changes, cleanup);
        }
    }

    /// <summary>
    /// 执行退订并返回是否确认完成。成功后释放所有权，重复调用不再执行；
    /// 失败保留清理所有权返回 false 供重试——名额只能在确认退订后归还，否则重复观察会在同一目标上叠加订阅。
    /// </summary>
    internal bool Release()
    {
        lock (_gate)
        {
            if (_released) return true;
            // 未登记清理 = 没有需要解除的订阅，视为确认完成。
            if (_cleanup is null) return true;
            try { _cleanup(); }
            catch (Exception ex)
            {
                CleanupFailureName = ex.GetType().Name;
                return false;
            }
            _released = true;
            _cleanup = null;
            CleanupFailureName = null;
            return true;
        }
    }

    private static Change NewChange(string? property, AgentDiagnosticValue? oldValue, AgentDiagnosticValue? newValue,
        string? collectionAction, int? collectionCount, int? collectionIndex)
        => new(DateTimeOffset.UtcNow, Environment.CurrentManagedThreadId, Thread.CurrentThread.Name,
            property, oldValue, newValue, collectionAction, collectionCount, collectionIndex);

    /// <summary>一次变化的完整证据：时间与线程在通知线程就地采集。</summary>
    private sealed record Change(DateTimeOffset At, int ThreadId, string? ThreadName, string? Property,
        AgentDiagnosticValue? OldValue, AgentDiagnosticValue? NewValue,
        string? CollectionAction, int? CollectionCount, int? CollectionIndex);
}
