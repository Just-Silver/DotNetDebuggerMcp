namespace SharpSight.Agent.Core;

/// <summary>实例内采集通道。停止和状态读取可在 Dispatcher 关闭后由任意线程调用。</summary>
public interface IAgentBindingErrorCollector
{
    AgentBindingErrorHistory History { get; }
    AgentBindingErrorState GetState();
    void Start();
    void Stop();
}

public sealed record AgentBindingErrorState(
    string Status, string Channel, string Coverage, DateTimeOffset? StartedAtUtc = null);

public sealed record AgentBindingErrorRequest(
    string Action = "query", int? NodeId = null, string? TargetType = null, string? Property = null,
    DateTimeOffset? SinceUtc = null, long After = 0, int Limit = AgentProtocol.DefaultBindingErrorResults);

/// <summary>适配器提供的结构化证据。TargetIdentity 仅作为实例内聚合键，不进入 IPC。</summary>
public sealed record AgentBindingErrorSignal(
    string Level, string Reason, string? TargetType = null, string? Property = null, string? Path = null,
    string? FailurePoint = null, int? NodeId = null, long? TargetIdentity = null,
    int? EventId = null);

public sealed record AgentBindingErrorRecord(
    long Id, long Cursor, long Count, DateTimeOffset FirstOccurredUtc, DateTimeOffset LastOccurredUtc,
    string Level, string Reason, string? TargetType, string? Property, string? Path, string? FailurePoint,
    int? NodeId, int? EventId);

public sealed record AgentBindingErrorResult(
    string Framework, string InstanceId, AgentBindingErrorState State, IReadOnlyList<AgentBindingErrorRecord> Records,
    long NextCursor, long CurrentCursor, long EvictedThrough, long EvictedRecords, bool HasMore,
    bool HistoryIncomplete, int Capacity, int RetainedRecords, DateTimeOffset? FirstRetainedUtc,
    DateTimeOffset? LastRetainedUtc);

/// <summary>线程安全的实例内历史，按最近一次发生顺序保存有界的结构化错误。</summary>
public sealed class AgentBindingErrorHistory
{
    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly TimeProvider _clock;
    private readonly Dictionary<AgentBindingErrorSignal, LinkedListNode<Entry>> _records = [];
    private readonly LinkedList<Entry> _order = [];
    private long _cursor;
    private long _evictedThrough;
    private long _evictedRecords;

    public AgentBindingErrorHistory(int capacity = AgentProtocol.BindingErrorCapacity, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, AgentProtocol.BindingErrorCapacity);
        _capacity = capacity;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public void Record(AgentBindingErrorSignal signal)
    {
        var safe = Protect(signal);
        // 已发现节点与同一对象先前的未发现事件使用一个历史条目。
        var key = safe.TargetIdentity is null ? safe : safe with { NodeId = null };
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var cursor = ++_cursor;
            if (_records.TryGetValue(key, out var repeated))
            {
                var entry = repeated.Value.Record;
                repeated.Value = new(key, entry with
                {
                    Cursor = cursor,
                    Count = entry.Count + 1,
                    LastOccurredUtc = now,
                    NodeId = safe.NodeId ?? entry.NodeId,
                });
                _order.Remove(repeated);
                _order.AddLast(repeated);
                return;
            }

            var record = new AgentBindingErrorRecord(cursor, cursor, 1, now, now, safe.Level, safe.Reason,
                safe.TargetType, safe.Property, safe.Path, safe.FailurePoint, safe.NodeId, safe.EventId);
            _records.Add(key, _order.AddLast(new Entry(key, record)));
            if (_order.Count <= _capacity) return;
            var evicted = _order.First!.Value;
            _order.RemoveFirst();
            _records.Remove(evicted.Key);
            _evictedThrough = evicted.Record.Cursor;
            _evictedRecords++;
        }
    }

    public AgentBindingErrorResult Query(
        AgentBindingErrorRequest request, string framework, string instanceId, AgentBindingErrorState state)
    {
        ValidateSelection(request);
        lock (_gate)
        {
            if (request.After > _cursor)
                throw new AgentOperationException(AgentOutcome.Rejected,
                    "after 超出当前实例的历史游标范围。");

            var page = _order.Select(entry => entry.Record).Where(record => Matches(record, request))
                .Take(request.Limit + 1).ToArray();
            var hasMore = page.Length > request.Limit;
            if (hasMore) Array.Resize(ref page, request.Limit);
            return new(framework, instanceId, state, page, hasMore ? page[^1].Cursor : _cursor, _cursor,
                _evictedThrough, _evictedRecords, hasMore, request.After < _evictedThrough, _capacity, _order.Count,
                _order.Count == 0 ? null : _order.Min(entry => entry.Record.FirstOccurredUtc),
                _order.Count == 0 ? null : _order.Max(entry => entry.Record.LastOccurredUtc));
        }
    }

    private static void ValidateSelection(AgentBindingErrorRequest request)
    {
        if (request.Limit is < 1 or > AgentProtocol.MaxBindingErrorResults)
            throw new AgentOperationException(AgentOutcome.Rejected, $"limit 必须为 1–{AgentProtocol.MaxBindingErrorResults}。");
        if (request.NodeId is <= 0 || request.After < 0)
            throw new AgentOperationException(AgentOutcome.Rejected, "节点编号必须为正数，after 必须为非负数。");
        if ((!string.IsNullOrEmpty(request.Property) && SafeIdentifierChain(request.Property) is null)
            || (!string.IsNullOrEmpty(request.TargetType) && SafeIdentifierChain(request.TargetType) is null))
            throw new AgentOperationException(AgentOutcome.Rejected, "property 和 targetType 仅接受可显示的标识符或点分名称。");
    }

    private static bool Matches(AgentBindingErrorRecord record, AgentBindingErrorRequest request)
        => record.Cursor > request.After
            && (request.NodeId is null || record.NodeId == request.NodeId)
            && (request.SinceUtc is null || record.LastOccurredUtc >= request.SinceUtc)
            && (string.IsNullOrEmpty(request.TargetType) || string.Equals(record.TargetType, request.TargetType, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(request.Property) || string.Equals(record.Property, request.Property, StringComparison.OrdinalIgnoreCase));

    private static AgentBindingErrorSignal Protect(AgentBindingErrorSignal signal)
    {
        return signal with
        {
            Level = signal.Level is "Warning" or "Error" or "Critical" or "Fatal" ? signal.Level : AgentDiagnosticLabels.Unknown,
            Reason = signal.Reason is "BindingError" or "PathError" or "SourceUpdateFailed" or "TargetUpdateFailed"
                or "ConverterFailed" or "ValidationFailed" or "SourceUnavailable" or "ConversionFailed"
                ? signal.Reason : AgentDiagnosticLabels.Unknown,
            TargetType = SafeIdentifierChain(signal.TargetType),
            Property = SafeIdentifierChain(signal.Property),
            Path = SafePathText(signal.Path),
            FailurePoint = SafePathText(signal.FailurePoint),
        };
    }

    /// <summary>
    /// 路径与失败位置来自框架公开日志模板参数（含索引器/选择器文本）：按原样保留，只施加长度上限。
    /// TargetType/Property 仍按标识符链校验。
    /// </summary>
    private static string? SafePathText(string? text)
        => text is null || text.Length is 0 or > AgentProtocol.MaxDiagnosticPathChars ? null : text;

    private static string? SafeIdentifierChain(string? text)
    {
        if (text is null || text.Length is 0 or > AgentProtocol.MaxDiagnosticPathChars) return null;

        var segmentStart = true;
        foreach (var character in text)
        {
            if (character == '.' && !segmentStart)
            {
                segmentStart = true;
                continue;
            }
            if (character != '_' && !char.IsLetter(character) && (segmentStart || !char.IsDigit(character))) return null;
            segmentStart = false;
        }
        return segmentStart ? null : text;
    }

    private sealed record Entry(AgentBindingErrorSignal Key, AgentBindingErrorRecord Record);
}
