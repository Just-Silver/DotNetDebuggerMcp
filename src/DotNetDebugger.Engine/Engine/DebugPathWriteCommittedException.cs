namespace DotNetDebugger.Engine.Engine;

/// <summary>
/// 路径写值**已经执行**（目标内存已写入），但写后回读/校验失败：命令不是「未写入」，宿主不得按未写处理
/// 或盲目重试。典型原因：写后目标引用解析/元数据读取/COM 回读失败——实际新值未知，须重新读取确认。
/// <para>继承 <see cref="InvalidOperationException"/>，既有通用失败处理仍能捕获；需要区分「写后失败」时
/// 优先捕获本类型。写前校验/类型/转换失败的普通 <see cref="InvalidOperationException"/> 表示**未写入**，
/// 不会包装成本类型。</para>
/// </summary>
public sealed class DebugPathWriteCommittedException : InvalidOperationException
{
    public DebugPathWriteCommittedException(string path, string oldDisplay, string? typeName, Exception inner)
        : base($"路径 {path} 的写入已执行，但写后回读失败：{inner.Message}"
               + "（目标可能已是新值；请重新读取确认后再决定是否重试，勿按「未写入」处理）。", inner)
    {
        Path = path;
        OldDisplay = oldDisplay;
        TypeName = typeName;
    }

    /// <summary>写入路径（root.field[0]…）。</summary>
    public string Path { get; }

    /// <summary>写前原值回显（写已确认执行，旧值供对照）。</summary>
    public string OldDisplay { get; }

    /// <summary>写前目标类型名（可用时）。</summary>
    public string? TypeName { get; }
}
