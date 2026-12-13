using DotNetDebugger.Decompiler.Document;
using DotNetDebuggerMcp.Caching;

namespace DotNetDebuggerMcp.Services;

/// <summary>
/// 停点上下文用的反编译文档缓存（P4）：按 模块路径+文件指纹+类型全名 缓存 DocumentService 产物，
/// 避免每次 debug_wait 重复反编译同一类型。键带文件版本证据（最后修改时间+大小）：同路径模块重建后旧文档失配、
/// 回源取新版本，跨会话复用同版本 DLL 的文档亦正确。超容量整体清空（简单诚实）。线程安全（debug 工具可能并发调用）。
/// </summary>
internal sealed class DebugDocumentCache
{
    /// <summary>缓存条目上限（类型文档）；超出整体清空。常规调试会话触及的类型数远小于此。</summary>
    public const int Capacity = 32;

    private readonly object _gate = new();
    private readonly Dictionary<(string ModulePath, string Fingerprint, string TypeFullName), SourceDocument> _map = new();

    /// <summary>当前缓存条目数（诊断用）。</summary>
    public int Count { get { lock (_gate) return _map.Count; } }

    /// <summary>取文档：命中返回缓存；未命中反编译并缓存（失败文档不入缓存，下次重试）。</summary>
    public SourceDocument GetOrLoad(string modulePath, string typeFullName)
    {
        var fingerprint = FileFingerprint.Of(modulePath);
        var key = (modulePath, fingerprint, typeFullName);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var cached)) return cached;
        }

        var doc = DocumentService.GetTypeDocument(modulePath, typeFullName);
        // 加载期间文件版本未变且指纹可取才入缓存：版本已变时缓存会与内容错配，指纹不可取时无法区分版本
        if (doc.IsSuccess && fingerprint.Length > 0 && string.Equals(FileFingerprint.Of(modulePath), fingerprint, StringComparison.Ordinal))
        {
            lock (_gate)
            {
                if (_map.Count >= Capacity) _map.Clear();
                _map[key] = doc;
            }
        }
        return doc;
    }
}
