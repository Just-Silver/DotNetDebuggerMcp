namespace SharpSight.Agent.Core;

/// <summary>runtime-logs IPC 的方法名与有界历史参数（本通道自有常量，不改动 AgentProtocol 既有清单）。</summary>
public static class AgentRuntimeLogProtocol
{
    public const string Method = "runtime-logs";

    public const int Capacity = 512;
    public const int DefaultResults = 25;
    public const int MaxResults = 100;
    public const int MaxTextChars = 512;
    public const int MaxCategoryChars = 64;
    public const int MaxSourceChars = 128;

    /// <summary>单条记录捕获的参数槽位上限；超出部分不保留，模板中的对应占位符按缺失参数显示。</summary>
    public const int MaxArguments = 32;

    /// <summary>级别词汇表（升序）；WPF 的 Critical 归入 Fatal，Start/Stop 等生命周期事件归 Information。</summary>
    public static readonly IReadOnlyList<string> Levels = ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];
}

/// <summary>实例内采集通道。停止和状态读取可在任意线程幂等执行。</summary>
public interface IAgentRuntimeLogCollector
{
    AgentRuntimeLogHistory History { get; }
    AgentRuntimeLogState GetState();
    void Start();
    void Stop();
}

public sealed record AgentRuntimeLogState(
    string Status, string Channel, string Coverage, DateTimeOffset? StartedAtUtc = null);

public sealed record AgentRuntimeLogRequest(
    string Action = "query", DateTimeOffset? SinceUtc = null, long After = 0,
    int Limit = AgentRuntimeLogProtocol.DefaultResults,
    string? Level = null, string? Category = null, string? Source = null, string? Text = null);

/// <summary>
/// 适配器提供的原始日志证据：框架给出的原始模板与参数数组。入库时立即捕获为有界类型化标量，
/// 不保留对象引用；不得预先合成展示文本（展示文本由历史查询时从原始模板按需渲染）。
/// </summary>
public sealed record AgentRuntimeLogSignal(
    string Level, string? Category, string Template, IReadOnlyList<object?>? Values = null,
    string? Source = null, int? EventId = null);

/// <summary>
/// 模板参数槽位（原始证据）。Kind：<see cref="AgentDiagnosticLabels.Scalar"/> 时有 invariant 文本 Value；
/// <see cref="AgentDiagnosticLabels.Null"/> 表示实际 null；<see cref="AgentDiagnosticLabels.Object"/>
/// 表示不可观察对象（仅 Type 元数据，绝不 ToString）。Truncated 表示 Value 已按上限截断。
/// </summary>
public sealed record AgentRuntimeLogArgument(
    string Kind, string? Type = null, string? Value = null, bool Truncated = false);

/// <summary>
/// 一条聚合后的日志证据。Template/Arguments 是原始证据（历史长期保存这些字段），
/// Text 是按需合成的展示文本（查询时渲染，不参与聚合；历史层不应复制保存）。
/// </summary>
public sealed record AgentRuntimeLogRecord(
    long Id, long Cursor, long Count, DateTimeOffset FirstOccurredUtc, DateTimeOffset LastOccurredUtc,
    string Level, string? Category, string? Source, int? EventId,
    string Template, bool TemplateTruncated, IReadOnlyList<AgentRuntimeLogArgument> Arguments, string Text);

public sealed record AgentRuntimeLogResult(
    string Framework, string InstanceId, AgentRuntimeLogState State, IReadOnlyList<AgentRuntimeLogRecord> Records,
    long NextCursor, long CurrentCursor, long EvictedThrough, long EvictedRecords, bool HasMore,
    bool HistoryIncomplete, int Capacity, int RetainedRecords, DateTimeOffset? FirstRetainedUtc,
    DateTimeOffset? LastRetainedUtc);

/// <summary>
/// 线程安全的实例内历史：按最近一次发生顺序保存有界的日志证据，同一
/// （级别、类别、来源、原始模板、类型化参数、事件号）聚合为一条并累计次数。
/// 入库只做结构与长度收敛：白名单外级别归 Unknown、类别/来源结构校验、模板按上限截断并标记；
/// 不描摹应用数据语义（不自动脱敏、不改写参数），展示文本在查询时从原始模板渲染。
/// </summary>
public sealed class AgentRuntimeLogHistory
{
    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly TimeProvider _clock;
    private readonly Dictionary<CapturedSignal, LinkedListNode<Entry>> _records = [];
    private readonly LinkedList<Entry> _order = [];
    private long _cursor;
    private long _evictedThrough;
    private long _evictedRecords;

    public AgentRuntimeLogHistory(int capacity = AgentRuntimeLogProtocol.Capacity, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, AgentRuntimeLogProtocol.Capacity);
        _capacity = capacity;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public void Record(AgentRuntimeLogSignal signal)
    {
        var key = Capture(signal);
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var cursor = ++_cursor;
            if (_records.TryGetValue(key, out var repeated))
            {
                var entry = repeated.Value;
                entry.Cursor = cursor;
                entry.Count += 1;
                entry.LastOccurredUtc = now;
                _order.Remove(repeated);
                _order.AddLast(repeated);
                return;
            }

            var created = new Entry(key)
            {
                Id = cursor,
                Cursor = cursor,
                Count = 1,
                FirstOccurredUtc = now,
                LastOccurredUtc = now,
            };
            _records.Add(key, _order.AddLast(created));
            if (_order.Count <= _capacity) return;
            var evicted = _order.First!.Value;
            _order.RemoveFirst();
            _records.Remove(evicted.Key);
            _evictedThrough = evicted.Cursor;
            _evictedRecords++;
        }
    }

    public AgentRuntimeLogResult Query(
        AgentRuntimeLogRequest request, string framework, string instanceId, AgentRuntimeLogState state)
    {
        ValidateSelection(request);
        lock (_gate)
        {
            if (request.After > _cursor)
                throw new AgentOperationException(AgentOutcome.Rejected,
                    "after 超出当前实例的历史游标范围。");

            var page = new List<AgentRuntimeLogRecord>(Math.Min(request.Limit, _order.Count));
            var hasMore = false;
            foreach (var entry in _order)
            {
                if (!Matches(entry, request)) continue;
                if (page.Count == request.Limit)
                {
                    hasMore = true;
                    break;
                }
                page.Add(ToRecord(entry));
            }
            return new(framework, instanceId, state, page.ToArray(), hasMore ? page[^1].Cursor : _cursor, _cursor,
                _evictedThrough, _evictedRecords, hasMore, request.After < _evictedThrough, _capacity, _order.Count,
                _order.Count == 0 ? null : _order.Min(entry => entry.FirstOccurredUtc),
                _order.Count == 0 ? null : _order.Max(entry => entry.LastOccurredUtc));
        }
    }

    private static void ValidateSelection(AgentRuntimeLogRequest request)
    {
        if (request.Limit is < 1 or > AgentRuntimeLogProtocol.MaxResults)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"limit 必须为 1–{AgentRuntimeLogProtocol.MaxResults}。");
        if (request.After < 0)
            throw new AgentOperationException(AgentOutcome.Rejected, "after 必须为非负数。");
        if (!string.IsNullOrEmpty(request.Level) && !IsKnownLevel(request.Level))
            throw new AgentOperationException(AgentOutcome.Rejected,
                "level 必须为 Verbose、Debug、Information、Warning、Error 或 Fatal。");
        if ((!string.IsNullOrEmpty(request.Category) && SafeCategory(request.Category) is null)
            || (!string.IsNullOrEmpty(request.Source) && SafeSource(request.Source) is null))
            throw new AgentOperationException(AgentOutcome.Rejected, "category 和 source 仅接受可显示的标识符或点分名称。");
        if ((request.Text ?? "").Length > AgentRuntimeLogProtocol.MaxTextChars)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"text 筛选最多 {AgentRuntimeLogProtocol.MaxTextChars} 字符。");
    }

    private static bool Matches(Entry entry, AgentRuntimeLogRequest request)
        => entry.Cursor > request.After
            && (request.SinceUtc is null || entry.LastOccurredUtc >= request.SinceUtc)
            && (string.IsNullOrEmpty(request.Category)
                || string.Equals(entry.Key.Category, request.Category, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(request.Source)
                || string.Equals(entry.Key.Source, request.Source, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(request.Level) || LevelRank(entry.Key.Level) >= LevelRank(request.Level))
            && (string.IsNullOrEmpty(request.Text)
                || Render(entry.Key).Contains(request.Text, StringComparison.OrdinalIgnoreCase));

    private static AgentRuntimeLogRecord ToRecord(Entry entry)
        => new(entry.Id, entry.Cursor, entry.Count, entry.FirstOccurredUtc, entry.LastOccurredUtc,
            entry.Key.Level, entry.Key.Category, entry.Key.Source, entry.Key.EventId,
            entry.Key.Template, entry.Key.TemplateTruncated, entry.Key.Arguments, Render(entry.Key));

    private static string Render(CapturedSignal key)
        => AgentRuntimeLogText.Format(key.Template, key.Arguments, key.TemplateTruncated);

    private static bool IsKnownLevel(string level)
        => level is "Verbose" or "Debug" or "Information" or "Warning" or "Error" or "Fatal";

    /// <summary>级别秩：白名单外（Unknown）为 -1，不满足任何最低级别筛选。</summary>
    private static int LevelRank(string level) => level switch
    {
        "Verbose" => 0,
        "Debug" => 1,
        "Information" => 2,
        "Warning" => 3,
        "Error" => 4,
        "Fatal" => 5,
        _ => -1,
    };

    /// <summary>把适配器信号收敛为可长期保存的原始证据：结构校验、有界标量捕获，不描摹数据语义。</summary>
    private static CapturedSignal Capture(AgentRuntimeLogSignal signal)
    {
        var template = BoundTemplate(signal.Template, out var truncated);
        var count = signal.Values is null ? 0 : Math.Min(signal.Values.Count, AgentRuntimeLogProtocol.MaxArguments);
        var arguments = new AgentRuntimeLogArgument[count];
        for (var index = 0; index < count; index++)
            arguments[index] = AgentRuntimeLogText.Capture(signal.Values![index]);
        return new CapturedSignal
        {
            Level = IsKnownLevel(signal.Level) ? signal.Level : AgentDiagnosticLabels.Unknown,
            Category = SafeCategory(signal.Category),
            Source = SafeSource(signal.Source),
            Template = template,
            TemplateTruncated = truncated,
            Arguments = arguments,
            EventId = signal.EventId,
        };
    }

    /// <summary>原始模板按上限截断（不切断代理对）并记录截断标记；模板内容本身不改写。</summary>
    private static string BoundTemplate(string? template, out bool truncated)
    {
        var text = template ?? string.Empty;
        if (text.Length <= AgentRuntimeLogProtocol.MaxTextChars)
        {
            truncated = false;
            return text;
        }
        truncated = true;
        return text[..AgentRuntimeLogText.SafeCut(text, AgentRuntimeLogProtocol.MaxTextChars)];
    }

    /// <summary>类别：单纯标识符或点分名称（框架常量），否则 null（查询侧同规则校验并拒绝）。</summary>
    private static string? SafeCategory(string? text)
    {
        if (text is null || text.Length is 0 or > AgentRuntimeLogProtocol.MaxCategoryChars) return null;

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

    /// <summary>来源：日志对象类型名形态（标识符、点、嵌套与泛型记号），否则 null。</summary>
    private static string? SafeSource(string? text)
    {
        if (text is null || text.Length is 0 or > AgentRuntimeLogProtocol.MaxSourceChars) return null;
        foreach (var character in text)
            if (!char.IsLetterOrDigit(character) && character is not ('_' or '.' or '+' or '`')) return null;
        return text;
    }

    /// <summary>聚合键：原始模板与类型化参数按结构比较，展示文本不参与（同一模板不同参数不聚合）。</summary>
    private sealed class CapturedSignal : IEquatable<CapturedSignal>
    {
        public required string Level { get; init; }
        public required string? Category { get; init; }
        public required string? Source { get; init; }
        public required string Template { get; init; }
        public required bool TemplateTruncated { get; init; }
        public required AgentRuntimeLogArgument[] Arguments { get; init; }
        public required int? EventId { get; init; }

        public bool Equals(CapturedSignal? other)
            => other is not null
                && TemplateTruncated == other.TemplateTruncated
                && EventId == other.EventId
                && string.Equals(Level, other.Level, StringComparison.Ordinal)
                && string.Equals(Category, other.Category, StringComparison.Ordinal)
                && string.Equals(Source, other.Source, StringComparison.Ordinal)
                && string.Equals(Template, other.Template, StringComparison.Ordinal)
                && Arguments.AsSpan().SequenceEqual(other.Arguments);

        public override bool Equals(object? obj) => Equals(obj as CapturedSignal);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Level, StringComparer.Ordinal);
            hash.Add(Category, StringComparer.Ordinal);
            hash.Add(Source, StringComparer.Ordinal);
            hash.Add(Template, StringComparer.Ordinal);
            hash.Add(TemplateTruncated);
            hash.Add(EventId);
            foreach (var argument in Arguments) hash.Add(argument);
            return hash.ToHashCode();
        }
    }

    private sealed class Entry(CapturedSignal key)
    {
        public CapturedSignal Key { get; } = key;
        public long Id { get; init; }
        public long Cursor { get; set; }
        public long Count { get; set; }
        public DateTimeOffset FirstOccurredUtc { get; init; }
        public DateTimeOffset LastOccurredUtc { get; set; }
    }
}
