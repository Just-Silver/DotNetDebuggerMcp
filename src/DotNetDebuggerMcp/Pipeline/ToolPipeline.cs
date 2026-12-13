using DotNetDebuggerMcp.Caching;
using DotNetDebuggerMcp.Configuration;
using DotNetDebugger.Decompiler.Decompiler;
using DotNetDebuggerMcp.Formatting;

using System.Collections.Concurrent;

namespace DotNetDebuggerMcp.Pipeline;

/// <summary>
/// 管道执行结果：反编译/格式化文本或错误提示。
/// </summary>
/// <param name="Text">格式化后的反编译文本或错误提示。</param>
public readonly record struct ToolPipelineResult(string Text);

/// <summary>
/// 反编译请求类型：决定进程内反编译入口。
/// </summary>
public enum DecompileKind
{
    /// <summary>
    /// 反编译指定类型：Target 为类型全名（如 System.String）。
    /// </summary>
    Type,

    /// <summary>
    /// 反编译指定成员：Target 为元数据 token（如 0x06000005）。
    /// </summary>
    Member,

    /// <summary>
    /// 反汇编指定方法的方法体为 IL 文本：Target 为方法定义 token（0x06 开头，如 0x06000005）。
    /// </summary>
    Il,

    /// <summary>
    /// 反编译整个程序集：Target 忽略。
    /// </summary>
    WholeModule,
}

/// <summary>
/// 一次进程内反编译请求：Kind 决定反编译入口，Target 为类型全名或成员 token。 同一成员不同子串查询得到的 token 相同 → 请求相同 → 缓存签名相同 → 共享缓存（原
/// decompile_member 语义保留）。
/// </summary>
public sealed record DecompileRequest(DecompileKind Kind, string Target);

/// <summary>
/// 一次反编译调用描述：程序集路径 + 反编译请求；缓存签名由 Kind+Target 统一派生（以 \u001F 拼接）， 杜绝调用方手写签名导致缓存 key
/// 错配。DisplayName/MemberName/MemberToken 仅影响合并展示，不参与缓存签名。
/// </summary>
public sealed class ToolCommand
{
    /// <summary>
    /// 构造一次反编译调用：程序集路径 + 反编译请求（Kind 决定入口，Target 为类型全名或成员 token）。
    /// </summary>
    /// <param name="assembly">程序集路径（绝对路径）。</param>
    /// <param name="request">反编译请求描述。</param>
    public ToolCommand(string assembly, DecompileRequest request)
    {
        Assembly = assembly;
        Request = request;
        Signature = BuildSignature(request);
    }

    /// <summary>
    /// 程序集路径（缓存 key 的唯一数据源，与反编译目标分离）。
    /// </summary>
    public string Assembly { get; }

    /// <summary>
    /// 反编译请求描述（Kind + Target）。
    /// </summary>
    public DecompileRequest Request { get; }

    /// <summary>
    /// 缓存签名：由 Kind+Target 派生，参与缓存 key 计算；同一成员不同子串查询 token 相同 → 签名相同 → 共享缓存。
    /// </summary>
    public string Signature { get; }

    /// <summary>
    /// 可选展示名：ExecuteMergedAsync 合并输出时在每条命令结果前插入 `=== {DisplayName} ===` 分隔行（供 agent 分辨成员体归属）。
    /// 为空/null 时合并行为不变（不插分隔行）；仅影响合并展示，不参与缓存签名。
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// 可选成员名：与 <see cref="MemberToken"/> 同时提供时，合并输出前插入 `#MEMBER {"name","token"}` JSON 分隔行 （agent
    /// 免解析分隔线直接取 token）；仅影响合并展示，不参与缓存签名。优先级高于 <see cref="DisplayName"/>。
    /// </summary>
    public string? MemberName { get; set; }

    /// <summary>
    /// 可选成员 token（如 0x060004b2）：与 <see cref="MemberName"/> 同时提供时输出 JSON 分隔行；仅影响合并展示，不参与缓存签名。
    /// </summary>
    public string? MemberToken { get; set; }

    /// <summary>
    /// 可选成员所属类型全名：与 <see cref="MemberName"/>/ <see cref="MemberToken"/> 同时提供时，JSON 分隔行附带 `type` 字段
    /// （跨程序集搜索时供 agent 分辨成员归属）；仅影响合并展示，不参与缓存签名。
    /// </summary>
    public string? MemberType { get; set; }

    /// <summary>
    /// 由 Kind+Target 派生缓存签名：类型/成员/整模块前缀 + \u001F + 目标（整模块目标为空，仅前缀）。
    /// </summary>
    /// <param name="request">反编译请求。</param>
    /// <returns>缓存签名文本。</returns>
    private static string BuildSignature(DecompileRequest request)
    {
        var prefix = request.Kind switch
        {
            DecompileKind.Type => CacheSignatures.Type,
            DecompileKind.Member => CacheSignatures.Member,
            DecompileKind.Il => CacheSignatures.Il,
            DecompileKind.WholeModule => CacheSignatures.WholeModule,
            _ => throw new ArgumentOutOfRangeException(nameof(request), $"未知反编译请求类型 {request.Kind}"),
        };
        return string.IsNullOrEmpty(request.Target) ? prefix : $"{prefix}{CacheSignatures.Separator}{request.Target}";
    }
}

/// <summary>
/// 共享执行管道：缓存命中 → 进程内反编译回源（同 key 并发单飞）→ lines 分页/截断格式化。 一切错误均返回提示文本，不抛异常。
/// </summary>
public sealed class ToolPipeline
{
    private readonly DecompileCache _cache;
    private readonly Func<ToolCommand, CancellationToken, string> _decompile;
    private readonly ConcurrentDictionary<CacheKey, Lazy<Task<List<string>>>> _inflight = new();

    /// <summary>
    /// 以共享缓存与反编译探针构造执行管道。
    /// </summary>
    /// <param name="cache">共享反编译缓存。</param>
    /// <param name="decompile">
    /// 反编译探针：接收调用描述与取消令牌，返回反编译文本或错误提示；缺省经 <see cref="InProcessDecompiler"/> 静态入口按 Kind 分发。
    /// </param>
    public ToolPipeline(DecompileCache cache, Func<ToolCommand, CancellationToken, string>? decompile = null)
    {
        _cache = cache;
        _decompile = decompile ?? DecompileStatic;
    }

    /// <summary>
    /// 执行一次反编译调用：缓存命中直接返回；未命中则并发单飞回源（Lazy 保证同 key 只启动一次进程内反编译）后写缓存。 指定 lines 时按行号切片，否则返回前约 8 KB；一切错误返回提示文本，不抛异常。
    /// </summary>
    /// <param name="command">调用描述（程序集路径 + 反编译请求）。</param>
    /// <param name="lines">lines 分页参数，格式 "start-end"；空字符串返回前约 8 KB。</param>
    /// <param name="timeout">本次回源超时；为 null 时用全局默认超时。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="context">头部信息块上下文；提供时结果前置程序集/目标说明。</param>
    /// <returns>管道执行结果：格式化后的反编译文本或错误提示。</returns>
    public async Task<ToolPipelineResult> ExecuteAsync(ToolCommand command, string lines, TimeSpan? timeout = null, CancellationToken cancellationToken = default, FormatContext? context = null)
    {
        List<string> source;
        bool fromCache;
        try
        {
            (source, fromCache) = await GetSourceLinesAsync(command, timeout ?? AppConfig.DefaultTimeout, cancellationToken);
        }
        catch (Exception ex)
        {
            // 错误文本已带「反编译失败：」/「反汇编失败：」前缀时不重复包装——decompile_il 的库内错误自带
            // 「反汇编失败：」（非方法/非法 token/越界），二次包装会成「反编译失败：反汇编失败：…」双前缀
            return new ToolPipelineResult(PrefixError(ex.Message));
        }
        var fmtContext = fromCache && context is not null ? context with { IsCached = true } : context;
        return new ToolPipelineResult(OutputFormatter.Format(source, lines, fmtContext));
    }

    /// <summary>
    /// 合并执行多条命令（decompile_member 多匹配场景）：各自走缓存/回源拿全量纯净行，按命令顺序合并为一个大行列表， 再统一做行号标注与 lines 分页/截断（总行数/当前输出均基于合并结果）。任一命令失败即返回错误提示，不抛异常。
    /// </summary>
    /// <param name="commands">多条调用描述（每个匹配成员一条，各自独立缓存）。</param>
    /// <param name="lines">lines 分页参数，格式 "start-end"；空字符串返回前约 8 KB。</param>
    /// <param name="timeout">本次回源超时；为 null 时用全局默认超时。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="context">头部信息块上下文；提供时结果前置程序集/目标说明。</param>
    /// <returns>管道执行结果：合并后格式化文本或错误提示。</returns>
    public async Task<ToolPipelineResult> ExecuteMergedAsync(IReadOnlyList<ToolCommand> commands, string lines, TimeSpan? timeout = null, CancellationToken cancellationToken = default, FormatContext? context = null)
    {
        var merged = new List<string>();
        var allCached = commands.Count > 0;
        foreach (var command in commands)
        {
            List<string> source;
            bool fromCache;
            try
            {
                (source, fromCache) = await GetSourceLinesAsync(command, timeout ?? AppConfig.DefaultTimeout, cancellationToken);
            }
            catch (Exception ex)
            {
                return new ToolPipelineResult(PrefixError(ex.Message));
            }
            allCached &= fromCache;
            if (!string.IsNullOrEmpty(command.MemberName) && !string.IsNullOrEmpty(command.MemberToken))
                merged.Add(OutputFormatter.MemberLine(command.MemberName, command.MemberToken, type: command.MemberType));
            else if (!string.IsNullOrEmpty(command.DisplayName)) merged.Add($"=== {command.DisplayName} ===");
            merged.AddRange(source);
        }
        var fmtContext = allCached && context is not null ? context with { IsCached = true } : context;
        return new ToolPipelineResult(OutputFormatter.Format(merged, lines, fmtContext));
    }

    /// <summary>
    /// 取指定调用的全量纯净行列表：缓存命中直接返回；未命中则并发单飞回源后写缓存。错误向上抛出，由调用方转为提示文本。 供既有执行入口与 call_sequence
    /// 组合输出等场景复用（call_sequence 需逐成员取体行后自行合并布局）。 共享回源的所有权独立于任何单个调用者：单个调用者的取消/超时只放弃它自己的等待并转为超时提示，
    /// 不中断共享回源、不影响其他并发等待者。
    /// </summary>
    /// <param name="command">调用描述（程序集路径 + 反编译请求）。</param>
    /// <param name="timeout">本次等待超时（共享回源本体另有独立预算，见 <see cref="StoreSourceAsync"/>）。</param>
    /// <param name="cancellationToken">取消令牌（只约束本调用者的等待）。</param>
    /// <returns>反编译结果纯净行列表（不含头部与行号，供渲染期统一格式化）与是否缓存命中的标志。</returns>
    public async Task<(List<string> Lines, bool FromCache)> GetSourceLinesAsync(ToolCommand command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        CacheKey key;
        try
        {
            key = _cache.BuildKey(command.Assembly, command.Signature);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
        var cached = _cache.Get(key);
        if (cached is not null) return (cached, true);

        // 并发单飞：同 key 只启动一次进程内反编译，其余等待者复用同一 Lazy 承载的 Task；
        // 回源本体不绑定首个调用者的取消令牌（见 StoreSourceAsync），等待者各自按自身 timeout/取消收敛
        var lazy = _inflight.GetOrAdd(key,
            _ => new Lazy<Task<List<string>>>(() => StartSharedSourceAsync(key, command, timeout), LazyThreadSafetyMode.ExecutionAndPublication));
        // 条目只在共享回源本体结束时移除（见 RemoveWhenCompletedAsync）：等待者退出时回源可能仍在跑，
        // 后到同 key 请求必须复用它，而不是再启一次
        cached = await AwaitSharedAsync(lazy.Value, timeout, cancellationToken);
        return (cached, false);
    }

    /// <summary>
    /// 启动共享回源并挂接收尾。<see cref="Lazy{T}"/> 的 ExecutionAndPublication 保证同一 key 至多执行一次，
    /// 因此收尾也至多挂接一次。
    /// </summary>
    /// <param name="key">缓存键。</param>
    /// <param name="command">启动回源的调用描述。</param>
    /// <param name="timeout">启动请求的显式 timeout。</param>
    /// <returns>共享回源任务。</returns>
    private Task<List<string>> StartSharedSourceAsync(CacheKey key, ToolCommand command, TimeSpan timeout)
    {
        var shared = StoreSourceAsync(key, command, timeout);
        _ = RemoveWhenCompletedAsync(key, shared);
        return shared;
    }

    /// <summary>
    /// 共享回源收尾：等回源本体结束后才移除单飞条目。等待本身也观察了回源异常，避免留下无人观察的 faulted Task；
    /// 仍在等待的调用者不受影响，各自从自己的等待处拿到同一异常。
    /// </summary>
    /// <param name="key">缓存键。</param>
    /// <param name="shared">共享回源任务。</param>
    private async Task RemoveWhenCompletedAsync(CacheKey key, Task<List<string>> shared)
    {
        try
        {
            await shared.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 有意不在此上报：异常已由仍在等待的调用者各自处理，这里只承担观察与收尾
        }
        finally
        {
            // 该 key 的条目在回源期间不会被其他路径移除或替换，故按 key 移除即精确移除本条
            _inflight.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// 共享回源本体：以独立令牌（<see cref="CancellationToken.None"/>）执行并在成功后写缓存，回源产物即使所有等待者都已放弃也保留在缓存。
    /// 引擎级预算由 <see cref="SharedSourceTimeout"/> 给出——独立于任一等待者，任一等待者的短/零超时都不能打断共享回源。
    /// </summary>
    /// <param name="key">缓存键。</param>
    /// <param name="command">启动回源的调用描述。</param>
    /// <param name="timeout">启动请求的显式 timeout（小于全局默认时按默认下限处理）。</param>
    /// <returns>反编译结果行列表。</returns>
    private async Task<List<string>> StoreSourceAsync(CacheKey key, ToolCommand command, TimeSpan timeout)
    {
        var lines = await RunSourceAsync(command, SharedSourceTimeout(timeout), CancellationToken.None);
        _cache.TryPutCurrent(key, lines);
        return lines;
    }

    /// <summary>
    /// 共享回源预算：下限取全局默认超时（<see cref="AppConfig.DefaultTimeout"/>），显式更大的启动请求保留其预算。
    /// 该预算属于共享回源本身，不取任一等待者的 timeout，避免短/零超时的调用者把同 key 其他等待者一起打垮。
    /// </summary>
    /// <param name="starterTimeout">启动该 key 回源的请求 timeout。</param>
    /// <returns>共享回源预算。</returns>
    private static TimeSpan SharedSourceTimeout(TimeSpan starterTimeout)
        => starterTimeout > AppConfig.DefaultTimeout ? starterTimeout : AppConfig.DefaultTimeout;

    /// <summary>
    /// 按本调用者自己的 timeout/取消令牌等待共享回源：超时或取消只放弃本次等待（转既有超时提示文本），共享回源继续服务其他等待者。
    /// </summary>
    /// <param name="shared">共享回源任务。</param>
    /// <param name="timeout">本调用者的等待超时。</param>
    /// <param name="cancellationToken">本调用者的取消令牌。</param>
    /// <returns>回源结果行列表。</returns>
    private static async Task<List<string>> AwaitSharedAsync(Task<List<string>> shared, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await shared.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            throw new InvalidOperationException(BuildTimeoutHint(timeout));
        }
    }

    /// <summary>
    /// 超时/取消提示文本（回源本体与各等待者的等待共用同一口径）。
    /// </summary>
    /// <param name="timeout">本次超时。</param>
    /// <returns>中文提示。</returns>
    private static string BuildTimeoutHint(TimeSpan timeout)
        => $"反编译超时（超过 {timeout.TotalSeconds:0.#} 秒），已放弃本次反编译；可调大 timeoutSeconds 或改用 decompile_to_dir";

    /// <summary>
    /// 默认反编译探针：按 <see cref="DecompileKind"/> 分发到 <see cref="InProcessDecompiler"/> 静态入口（类型/成员/整模块），
    /// 并将取消令牌透传给引擎实现协作式中断。 生产路径恒走本实现；测试可注入替代探针（计数回源次数/制造失败）验证并发单飞与错误分支。
    /// </summary>
    /// <param name="command">调用描述（程序集路径 + 反编译请求）。</param>
    /// <param name="cancellationToken">取消令牌，透传给反编译引擎。</param>
    /// <returns>反编译文本或错误提示。</returns>
    private static string DecompileStatic(ToolCommand command, CancellationToken cancellationToken)
    {
        var request = command.Request;
        return request.Kind switch
        {
            DecompileKind.Type => InProcessDecompiler.DecompileType(command.Assembly, request.Target, cancellationToken),
            DecompileKind.Member => InProcessDecompiler.DecompileMember(command.Assembly, request.Target, cancellationToken),
            DecompileKind.Il => InProcessDecompiler.DecompileIl(command.Assembly, request.Target, cancellationToken),
            DecompileKind.WholeModule => InProcessDecompiler.DecompileWholeModule(command.Assembly, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(request), $"未知反编译请求类型 {request.Kind}"),
        };
    }

    /// <summary>
    /// 回源反编译：经 <see cref="InProcessDecompiler.RunWithTimeoutAsync"/> 在后台线程执行反编译探针并拆分行列表；
    /// 超时/取消提示与探针返回的错误提示（未找到类型/超限/非法 token 等）均识别后抛异常（走「错误转提示」路径且不入缓存，同 key 后续调用仍可重试）。
    /// </summary>
    /// <param name="command">调用描述（程序集路径 + 反编译请求）。</param>
    /// <param name="timeout">本次回源超时。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>反编译结果行列表。</returns>
    private async Task<List<string>> RunSourceAsync(ToolCommand command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var timeoutHint = BuildTimeoutHint(timeout);
        // 探针返回反编译文本或错误提示（未找到类型/超限/非法 token 等）；超时/取消语义由 RunWithTimeoutAsync 处理，不在此处展开。
        // 取消令牌随调用链透传给探针：RunWithTimeoutAsync 将同一令牌注入 work，探针再转发给引擎实现协作式中断
        var text = await InProcessDecompiler.RunWithTimeoutAsync(ct => _decompile(command, ct), timeout, cancellationToken, timeoutHint);
        // 超时/取消时 RunWithTimeoutAsync 原样返回 timeoutHint：识别并抛异常走错误提示路径，避免把超时提示误当反编译结果写入缓存
        if (text == timeoutHint) throw new InvalidOperationException(timeoutHint);
        // 探针返回的错误提示（未找到类型/输出超限/非法或越界 token 等）同样不入缓存：抛异常由调用方转为提示文本，同 key 后续调用可重试
        if (InProcessDecompiler.IsErrorResult(text)) throw new InvalidOperationException(text);
        return OutputFormatter.SplitLines(text);
    }

    /// <summary>
    /// 错误文本统一加「反编译失败：」前缀（ExecuteAsync/ExecuteMergedAsync 的错误转提示路径共用）。
    /// 底层错误已带「反编译失败：」/「反汇编失败：」前缀时不重复包装——decompile_il 的库内错误自带
    /// 「反汇编失败：」（非方法/非法 token/越界），decompile 引擎兜底自带「反编译失败：」，二次包装会成
    /// 「反编译失败：反汇编失败：…」双前缀误导 agent。未带这两个前缀的错误（未找到类型/超时/元数据 IO 等）
    /// 保持既有「反编译失败：」包装行为不变（非 IL 工具输出不受影响）。
    /// </summary>
    private static string PrefixError(string message)
        => message.StartsWith(AppText.DecompileFailurePrefix, StringComparison.Ordinal)
           || message.StartsWith(AppText.IlFailurePrefix, StringComparison.Ordinal)
            ? message
            : $"{AppText.DecompileFailurePrefix}{message}";
}