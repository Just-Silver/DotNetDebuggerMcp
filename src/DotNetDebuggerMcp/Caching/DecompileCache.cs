using DotNetDebuggerMcp.Configuration;
using DotNetDebuggerMcp.Formatting;

namespace DotNetDebuggerMcp.Caching;

/// <summary>
/// 缓存键：程序集绝对路径 + 文件指纹 + 参数签名。dll 更新后指纹变化，旧键自然失配。
/// </summary>
/// <param name="AssemblyPath">程序集绝对路径。</param>
/// <param name="Fingerprint">文件版本指纹。</param>
/// <param name="Signature">参数签名（typeName/member/list/languageVersion 组合）。</param>
public readonly record struct CacheKey(string AssemblyPath, string Fingerprint, string Signature);

/// <summary>
/// 单条缓存条目的状态快照：占用字节数与行数（供 cache_stats 工具展示每条占用，定位缓存大头）。
/// </summary>
/// <param name="AssemblyPath">程序集绝对路径。</param>
/// <param name="Signature">参数签名。</param>
/// <param name="Bytes">该条目占用字节数。</param>
/// <param name="LineCount">该条目的行数。</param>
/// <param name="Hits">该条目被命中的累计次数。</param>
public sealed record CacheEntryInfo(string AssemblyPath, string Signature, long Bytes, int LineCount, long Hits);

/// <summary>
/// 缓存整体状态快照：当前占用/上限（供评估缓存大小设置）、条目数、累计命中/未命中（供命中率计算）与逐条目明细。
/// </summary>
/// <param name="EntryCount">当前条目数。</param>
/// <param name="TotalBytes">当前占用总字节数。</param>
/// <param name="MaxBytes">缓存总字节上限。</param>
/// <param name="HitCount">累计命中次数。</param>
/// <param name="MissCount">累计未命中次数。</param>
/// <param name="Entries">逐条目明细（快照时点）。</param>
public sealed record CacheStats(int EntryCount, long TotalBytes, long MaxBytes, long HitCount, long MissCount, IReadOnlyList<CacheEntryInfo> Entries);

/// <summary>
/// 缓存命中快照：行列表与随条目保存的诊断（当前为降级解析计数）。诊断按条目版本保存，
/// 缓存命中时一并恢复，避免重复查询丢掉首次扫描才有的提示。
/// </summary>
/// <param name="Lines">反编译/元数据结果行列表。</param>
/// <param name="Degraded">结果生成时的降级解析方法体计数（0 表示无降级）。</param>
public sealed record CacheRecord(List<string> Lines, int Degraded);

/// <summary>
/// 反编译结果内存缓存（线程安全 LRU，总上限可配置，默认 <see cref="AppConfig.MaxCacheBytes"/>；固定 30 分钟滑动过期 + 5
/// 分钟定时清理）。键由程序集绝对路径、文件指纹及参数签名组成。程序集更新后自动清理同路径同签名的旧条目。
/// </summary>
public sealed class DecompileCache : IDisposable
{
    private readonly long _maxBytes;
    private readonly TimeSpan _slidingTtl;
    private readonly Func<DateTimeOffset> _now;
    private readonly Timer? _timer;
    private readonly Dictionary<CacheKey, CacheEntry> _map = new();
    private readonly LinkedList<CacheKey> _lru = new();
    private readonly Lock _lock = new();
    private long _totalBytes;
    private long _hitCount;
    private long _missCount;
    private bool _disposed;

    /// <param name="maxBytes">缓存总字节上限，超出后按 LRU 驱逐；测试可传小值。</param>
    /// <param name="slidingTtl">
    /// 滑动过期时长；为 null 时取 <see cref="AppConfig.CacheEntrySlidingTtl"/>（固定 30 分钟）。测试可传小值。
    /// </param>
    /// <param name="now">时间源；为 null 时取 <see cref="DateTimeOffset.UtcNow"/>。测试可注入固定时钟。</param>
    /// <param name="cleanupInterval">
    /// 定时清理间隔；为 null 时取 <see cref="AppConfig.CacheCleanupInterval"/>（固定 5 分钟）。测试可传小值。
    /// </param>
    public DecompileCache(
        long maxBytes = AppConfig.MaxCacheBytes,
        TimeSpan? slidingTtl = null,
        Func<DateTimeOffset>? now = null,
        TimeSpan? cleanupInterval = null)
    {
        _maxBytes = maxBytes;
        _slidingTtl = slidingTtl ?? AppConfig.CacheEntrySlidingTtl;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        var interval = cleanupInterval ?? AppConfig.CacheCleanupInterval;
        _timer = new Timer(OnTimer, null, interval, interval);
    }

    /// <summary>
    /// 构造缓存 key。相对路径以当前工作目录为基准解析为绝对路径； Windows 下统一小写，避免 C:\a.dll 与 c:\a.dll 生成双缓存条目。
    /// </summary>
    /// <param name="assembly">程序集路径（相对或绝对）。</param>
    /// <param name="signature">参数签名。</param>
    /// <returns>包含绝对路径、指纹与签名的缓存键。</returns>
    public CacheKey BuildKey(string assembly, string signature)
    {
        var absPath = Path.GetFullPath(assembly);
        // Windows 文件系统不区分大小写：归一化避免同文件因大小写差异产生两条缓存
        absPath = absPath.ToLowerInvariant();
        return new CacheKey(absPath, FileFingerprint.Of(absPath), signature);
    }

    /// <summary>
    /// 读取缓存条目；未命中返回 null，命中即刷新 LRU 访问时间与滑动过期时间。过期视为未命中。
    /// </summary>
    /// <param name="key">缓存键。</param>
    /// <returns>命中的行列表；未命中或已过期为 null。</returns>
    public List<string>? Get(CacheKey key) => GetRecord(key)?.Lines;

    /// <summary>
    /// 读取缓存条目快照（行列表 + 随条目保存的诊断）；未命中返回 null，命中即刷新 LRU 与滑动过期时间。
    /// 需要恢复诊断（如降级解析计数）的调用方用它，其余调用方用 <see cref="Get"/> 只取行列表。
    /// </summary>
    /// <param name="key">缓存键。</param>
    /// <returns>命中的条目快照；未命中或已过期为 null。</returns>
    public CacheRecord? GetRecord(CacheKey key)
    {
        lock (_lock)
        {
            if (!_map.TryGetValue(key, out var entry))
            {
                _missCount++;
                return null;
            }
            var now = _now();
            if (IsExpired(entry, now))
            {
                RemoveEntry(key);
                _missCount++;
                return null;
            }
            _hitCount++;
            entry.Hits++;
            entry.LastAccess = now;
            _lru.Remove(entry.Node!);
            _lru.AddFirst(entry.Node!); // 命中即移到队首，供 LRU 使用
            return new CacheRecord(entry.Lines, entry.Degraded);
        }
    }

    /// <summary>
    /// 返回缓存当前状态快照：总占用/上限、条目数、累计命中/未命中与逐条目明细（供 cache_stats 工具评估缓存大小设置）。
    /// </summary>
    /// <returns>快照时点的缓存状态。</returns>
    public CacheStats GetStats()
    {
        lock (_lock)
        {
            var entries = new List<CacheEntryInfo>(_map.Count);
            foreach (var (key, entry) in _map)
            {
                entries.Add(new CacheEntryInfo(key.AssemblyPath, key.Signature, entry.TotalBytes, entry.Lines.Count, entry.Hits));
            }
            return new CacheStats(_map.Count, _totalBytes, _maxBytes, _hitCount, _missCount, entries);
        }
    }

    /// <summary>
    /// 写入缓存条目；同 key 覆盖，程序集更新旧条目清理，过期条目清理，超限按 LRU 驱逐。
    /// </summary>
    /// <param name="key">缓存键。</param>
    /// <param name="lines">反编译/元数据结果行列表。</param>
    /// <param name="degraded">随条目保存的诊断（降级解析方法体计数），命中时可经 <see cref="GetRecord"/> 恢复。</param>
    public void Put(CacheKey key, List<string> lines, int degraded = 0)
        => TryPut(key, lines, degraded, OutputFormatter.CountBytes(lines));

    private bool TryPut(CacheKey key, List<string> lines, int degraded, long size)
    {
        lock (_lock)
        {
            if (size > _maxBytes)
            {
                RemoveEntry(key);
                RemoveStaleSameAssembly(key);
                return false;
            }
            var now = _now();
            if (_map.TryGetValue(key, out var entry))
            {
                _totalBytes -= entry.TotalBytes;
                _lru.Remove(entry.Node!);
                entry.Lines = lines;
                entry.Degraded = degraded;
                entry.TotalBytes = size;
                entry.LastAccess = now;
                _totalBytes += entry.TotalBytes;
                _lru.AddFirst(entry.Node!);
            }
            else
            {
                var newEntry = new CacheEntry { Lines = lines, Degraded = degraded, TotalBytes = size, LastAccess = now };
                newEntry.Node = _lru.AddFirst(key);
                _map[key] = newEntry;
                _totalBytes += newEntry.TotalBytes;
            }

            // 程序集更新（指纹变化）后，主动删除同路径、同签名、但指纹不同的旧条目（dll 更新留下的孤儿）
            RemoveStaleSameAssembly(key);
            // 顺带清理所有已过期的冷数据，再做容量 LRU
            TrimExpired(now);
            EvictIfOver();
            return true;
        }
    }

    /// <summary>
    /// 写回回源结果（生产回源路径专用）：仅当 key 的文件版本身份仍然成立且指纹可取时写入。
    /// 防止两类陈旧写回：回源期间同路径文件被替换（旧版本键写进新内容）、指纹不可取（缓存无法区分版本）。
    /// </summary>
    /// <param name="key">回源开始时构造的缓存键。</param>
    /// <param name="lines">反编译/元数据结果行列表。</param>
    /// <param name="degraded">随条目保存的诊断（降级解析方法体计数）。</param>
    /// <returns>已写入返回 true；超限、版本已变化或指纹不可取返回 false。</returns>
    public bool TryPutCurrent(CacheKey key, List<string> lines, int degraded = 0)
    {
        var size = OutputFormatter.CountBytes(lines);
        var current = FileFingerprint.Of(key.AssemblyPath);
        if (current.Length == 0 || !string.Equals(current, key.Fingerprint, StringComparison.Ordinal))
        {
            return false;
        }
        return TryPut(key, lines, degraded, size);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _timer?.Dispose();
    }

    /// <summary>
    /// 清理同路径、同签名但指纹不同的旧条目（程序集已更新）。
    /// </summary>
    /// <param name="key">刚写入的新缓存键，其同路径同签名的旧指纹条目将被移除。</param>
    private void RemoveStaleSameAssembly(CacheKey key)
    {
        foreach (var k in _map.Keys.ToList())
        {
            if (k != key && k.AssemblyPath == key.AssemblyPath && k.Signature == key.Signature)
            {
                RemoveEntry(k);
            }
        }
    }

    /// <summary>
    /// 移除指定缓存条目（字典、字节计数、LRU 链表一并更新）。
    /// </summary>
    /// <param name="key">待移除的缓存键。</param>
    private void RemoveEntry(CacheKey key)
    {
        if (_map.Remove(key, out var entry))
        {
            _totalBytes -= entry.TotalBytes;
            _lru.Remove(entry.Node!);
        }
    }

    /// <summary>
    /// 总量超限时从队尾（最久未访问）逐个驱逐。
    /// </summary>
    private void EvictIfOver()
    {
        while (_totalBytes > _maxBytes && _lru.Last is { } last)
        {
            RemoveEntry(last.Value);
        }
    }

    private bool IsExpired(CacheEntry entry, DateTimeOffset now) => now - entry.LastAccess > _slidingTtl;

    private void TrimExpired(DateTimeOffset now)
    {
        foreach (var k in _map.Keys.ToList())
        {
            if (_map.TryGetValue(k, out var e) && IsExpired(e, now))
            {
                RemoveEntry(k);
            }
        }
    }

    private void OnTimer(object? _)
    {
        lock (_lock)
        {
            if (_disposed) return;
            TrimExpired(_now());
        }
    }

    private sealed class CacheEntry
    {
        public List<string> Lines = null!;
        public int Degraded;
        public long TotalBytes;
        public long Hits;
        public DateTimeOffset LastAccess;
        public LinkedListNode<CacheKey>? Node;
    }
}
