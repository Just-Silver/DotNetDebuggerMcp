using System.Globalization;

namespace SharpSight.Agent.Core;

/// <summary>对象引用登记状态：<see cref="CapacityReached"/> 表示容量满拒绝登记。</summary>
public static class AgentObjectReferenceStatus
{
    public const string Registered = "Registered";
    public const string Existing = "Existing";
    public const string CapacityReached = "CapacityReached";
    public const string Closed = "Closed";
}

/// <summary>引用解析结果；失败原因对应中文拒绝文本（<see cref="AgentObjectRegistry.DescribeOutcome"/>）。</summary>
internal enum AgentObjectReferenceOutcome
{
    Ok,
    Malformed,
    CrossInstance,
    Expired,
    Closed,
}

/// <summary>
/// 进程内共享的 CLR 对象身份登记表。引用语法 <c>{32位十六进制实例 Id}:object:{正整数编号}</c>，
/// 与节点 id 相互独立；弱引用保存、编号单调不复用，容量压力先清理死引用再拒绝新登记。
/// 主表上限 <see cref="MaxLiveEntries"/>。登记不长期保留强引用。
/// </summary>
public sealed class AgentObjectRegistry
{
    public const int MaxLiveEntries = 1024;
    private const int MaxReferenceChars = 64;

    private readonly object _gate = new();
    private readonly string _instanceId;
    private readonly Dictionary<long, ObjectEntry> _entries = [];
    private long _lastId;
    private bool _closed;

    internal AgentObjectRegistry(string instanceId)
    {
        if (!IsHex32(instanceId))
            throw new ArgumentException("实例 Id 必须是 32 位十六进制字符串。", nameof(instanceId));
        _instanceId = instanceId;
    }

    /// <summary>当前实例 Id（32 位十六进制）。</summary>
    public string InstanceId => _instanceId;

    /// <summary>当前存活登记数（读取时先清理死引用）。</summary>
    public int LiveCount
    {
        get
        {
            lock (_gate)
            {
                PurgeDead();
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// 捕获值并返回证据与（需要时的）身份引用。null、标量与值类型默认不发引用；
    /// <paramref name="includeScalarReference"/> 为 true 时（DataContext 等框架已持有的实例）
    /// 也为标量/值类型登记身份，但过长值（截断/省略）仍不发引用。
    /// </summary>
    public AgentObjectValue Capture(object? value, string label, bool includeScalarReference = false)
    {
        if (value is null)
            return new(AgentDiagnosticValues.Capture(label, null), null, null);

        var captured = AgentDiagnosticValues.Capture(label, value);
        lock (_gate)
        {
            if (_closed)
                return new(captured, null, AgentObjectReferenceStatus.Closed);
            PurgeDead();
            var existingEntry = FindEntryLocked(value, out var existingId);
            if (existingEntry is not null)
                return new(captured, FormatReference(existingId), AgentObjectReferenceStatus.Existing);
            if (!IsRegistrable(captured, value, includeScalarReference))
                return new(captured, null, null);
            if (_entries.Count >= MaxLiveEntries)
                return new(captured, null, AgentObjectReferenceStatus.CapacityReached);
            var id = ++_lastId;
            _entries[id] = new ObjectEntry(value);
            return new(captured, FormatReference(id), AgentObjectReferenceStatus.Registered);
        }
    }

    /// <summary>解析引用；跨实例、格式无效、已回收或注册表关闭一律以 Rejected 拒绝。</summary>
    public object Resolve(string reference)
    {
        var outcome = TryResolve(reference, out var target);
        return outcome == AgentObjectReferenceOutcome.Ok
            ? target
            : throw new AgentOperationException(AgentOutcome.Rejected, DescribeOutcome(outcome));
    }

    /// <summary>
    /// 显式终止身份空间（宿主 Dispose 调用）：锁内标记关闭、清空全部登记，
    /// 此后 Capture 拒绝登记、Resolve/引用解析一律拒绝，不再保留任何对象关联。
    /// </summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _entries.Clear();
        }
    }

    internal AgentObjectReferenceOutcome TryResolve(string reference, out object target)
    {
        target = null!;
        if (!TryParseReference(reference, out var instanceId, out var id))
            return AgentObjectReferenceOutcome.Malformed;
        if (!string.Equals(instanceId, _instanceId, StringComparison.OrdinalIgnoreCase))
            return AgentObjectReferenceOutcome.CrossInstance;
        lock (_gate)
        {
            if (_closed)
                return AgentObjectReferenceOutcome.Closed;
            if (!_entries.TryGetValue(id, out var entry))
                return AgentObjectReferenceOutcome.Expired;
            if (entry.Weak.Target is not { } alive)
            {
                _entries.Remove(id);
                return AgentObjectReferenceOutcome.Expired;
            }
            target = alive;
            return AgentObjectReferenceOutcome.Ok;
        }
    }

    internal static string DescribeOutcome(AgentObjectReferenceOutcome outcome) => outcome switch
    {
        AgentObjectReferenceOutcome.CrossInstance => "对象引用属于其他实例，不能在当前实例解析。",
        AgentObjectReferenceOutcome.Expired => "对象引用已失效：目标对象已被回收或登记已被清理。",
        AgentObjectReferenceOutcome.Closed => "对象注册表已关闭，不再登记或解析对象引用。",
        _ => "对象引用格式无效，应为「32位十六进制实例 Id:object:正整数编号」。",
    };

    /// <summary>是否发引用：默认仅非值类型的 Object 形态；显式请求时也含标量，但屏蔽截断/省略。</summary>
    private static bool IsRegistrable(AgentDiagnosticValue captured, object value, bool includeScalarReference)
        => captured.Kind switch
        {
            AgentDiagnosticLabels.Object => includeScalarReference || !value.GetType().IsValueType,
            AgentDiagnosticLabels.Scalar => includeScalarReference,
            _ => false,
        };

    private ObjectEntry? FindEntryLocked(object value, out long id)
    {
        foreach (var pair in _entries)
        {
            if (pair.Value.Weak.Target is { } target && ReferenceEquals(target, value))
            {
                id = pair.Key;
                return pair.Value;
            }
        }
        id = 0;
        return null;
    }

    private void PurgeDead()
    {
        List<long>? dead = null;
        foreach (var pair in _entries)
        {
            if (pair.Value.Weak.Target is null)
                (dead ??= []).Add(pair.Key);
        }
        if (dead is not null)
        {
            foreach (var id in dead)
            {
                _entries.Remove(id);
            }
        }
    }

    private string FormatReference(long id)
        => string.Concat(_instanceId, ":object:", id.ToString(CultureInfo.InvariantCulture));

    private static bool TryParseReference(string? reference, out string instanceId, out long id)
    {
        instanceId = "";
        id = 0;
        if (reference is null || reference.Length > MaxReferenceChars) return false;
        var parts = reference.Split(':');
        if (parts.Length != 3 || parts[0].Length != 32 || !IsHex(parts[0])) return false;
        if (!string.Equals(parts[1], "object", StringComparison.Ordinal)) return false;
        var digits = parts[2];
        if (digits.Length is 0 or > 19) return false;
        foreach (var ch in digits)
        {
            if (ch is < '0' or > '9') return false;
        }
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out id) || id <= 0)
            return false;
        instanceId = parts[0];
        return true;
    }

    private static bool IsHex32(string text) => text.Length == 32 && IsHex(text);

    private static bool IsHex(string text)
    {
        foreach (var ch in text)
        {
            if (!char.IsAsciiHexDigit(ch)) return false;
        }
        return true;
    }

    private sealed class ObjectEntry(object target)
    {
        public WeakReference Weak { get; } = new(target);
    }
}
