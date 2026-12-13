using System.Text.Json;
using System.Text.Json.Serialization;
using DotNetDebuggerMcp.Pagination;

namespace DotNetDebuggerMcp.RuntimeHistory;

/// <summary>运行时证据的来源身份。</summary>
/// <param name="Domain">CLR 或进程内 Agent。</param>
/// <param name="Instance">所属领域的运行实例标识。</param>
/// <param name="Pid">采集时的进程 ID。</param>
/// <param name="Application">采集时的应用名称，未知时为空。</param>
public sealed record RuntimeTarget(string Domain, string Instance, int Pid, string? Application);

/// <summary>一条运行时证据的索引。</summary>
/// <param name="Id">当前宿主分配的记录 ID。</param>
/// <param name="ObservedUtc">写入证据的 UTC 时刻。</param>
/// <param name="Target">采集实例。</param>
/// <param name="Kind">证据种类。</param>
/// <param name="Subject">节点、对象引用、线程或查询属性。</param>
/// <param name="EvidenceRetained">原件是否仍可读取。</param>
/// <param name="EvidenceUnavailableReason">原件未保存的原因。</param>
public sealed record RuntimeEvidenceIndex(long Id, DateTimeOffset ObservedUtc, RuntimeTarget Target,
    string Kind, string? Subject, bool EvidenceRetained, string? EvidenceUnavailableReason);

/// <summary>历史索引页或单条原件。</summary>
/// <param name="Entries">本页索引条目。</param>
/// <param name="ThroughId">本次索引的记录 ID 上界。</param>
/// <param name="NextAfterId">同一范围下一页的游标。</param>
/// <param name="EvictedThroughId">宿主当前的淘汰上界。</param>
/// <param name="Entry">单条查询的索引。</param>
/// <param name="Evidence">单条查询的结构化原件。</param>
public sealed record RuntimeHistoryResult(IReadOnlyList<RuntimeEvidenceIndex> Entries,
    long? ThroughId, long? NextAfterId, long? EvictedThroughId, RuntimeEvidenceIndex? Entry, JsonElement? Evidence);

internal sealed record RuntimeHistoryFilter(string? Instance, string? Application, int? Pid, string? Kind,
    string? Subject, DateTimeOffset? Since, DateTimeOffset? Until)
{
    public bool Matches(RuntimeEvidenceIndex entry)
        => (Instance is null || string.Equals(entry.Target.Instance, Instance, StringComparison.Ordinal))
        && (Application is null || string.Equals(entry.Target.Application, Application, StringComparison.OrdinalIgnoreCase))
        && (Pid is null || entry.Target.Pid == Pid)
        && (Kind is null || string.Equals(entry.Kind, Kind, StringComparison.Ordinal))
        && (Subject is null || string.Equals(entry.Subject, Subject, StringComparison.Ordinal))
        && (Since is null || entry.ObservedUtc >= Since)
        && (Until is null || entry.ObservedUtc <= Until);
}

internal sealed class RuntimeEvidenceHistory(TimeProvider clock)
{
    internal const int MaxPageSize = 100;
    private const int MaxEntries = 2_048;
    private const int MaxPayloadBytes = 512 * 1024;
    private const int MaxRetainedBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Serialization = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly Queue<StoredEvidence> _entries = new();
    private long _lastId;
    private long _evictedThroughId;
    private int _retainedBytes;

    public void Append<T>(RuntimeTarget target, string kind, string? subject, T evidence)
    {
        var observedUtc = clock.GetUtcNow();
        byte[] payload;
        string? unavailable = null;
        try
        {
            payload = JsonSerializer.SerializeToUtf8Bytes(evidence, Serialization);
            if (payload.Length > MaxPayloadBytes)
            {
                payload = [];
                unavailable = "PayloadLimit";
            }
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            payload = [];
            unavailable = "SerializationFailed";
        }

        lock (_gate)
        {
            while (_entries.Count >= MaxEntries || _retainedBytes + payload.Length > MaxRetainedBytes)
            {
                var removed = _entries.Dequeue();
                _evictedThroughId = removed.Index.Id;
                _retainedBytes -= removed.Payload.Length;
            }
            var index = new RuntimeEvidenceIndex(++_lastId, observedUtc, target, kind, subject, payload.Length > 0, unavailable);
            _entries.Enqueue(new(index, payload));
            _retainedBytes += payload.Length;
        }
    }

    public RuntimeHistoryResult List(RuntimeHistoryFilter filter, long afterId, long? throughId, int limit)
    {
        lock (_gate)
        {
            var upper = Math.Min(throughId ?? _lastId, _lastId);
            var matching = _entries.Select(e => e.Index).Where(e => e.Id > afterId && e.Id <= upper && filter.Matches(e));
            var (page, next) = CursorPage.Read(matching, limit, static entry => entry.Id);
            return new(page, upper, next, _evictedThroughId, null, null);
        }
    }

    public RuntimeHistoryResult? Get(long id, RuntimeHistoryFilter filter)
    {
        StoredEvidence? stored;
        lock (_gate)
        {
            if (id > 0 && id <= _evictedThroughId)
                return new([], null, null, _evictedThroughId, null, null);
            stored = _entries.FirstOrDefault(e => e.Index.Id == id && filter.Matches(e.Index));
        }

        if (stored is null) return null;
        var evidence = stored.Index.EvidenceRetained ? JsonSerializer.Deserialize<JsonElement>(stored.Payload) : (JsonElement?)null;
        return new([], null, null, null, stored.Index, evidence);
    }

    private sealed record StoredEvidence(RuntimeEvidenceIndex Index, byte[] Payload);
}
