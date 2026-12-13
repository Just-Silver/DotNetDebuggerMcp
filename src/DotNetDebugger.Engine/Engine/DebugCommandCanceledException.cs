namespace DotNetDebugger.Engine.Engine;

/// <summary>
/// 调试命令在**开始执行前**被取消：命令仍留在命令泵队列、未进入执行、未产生任何副作用
/// （不会设断点、不会单步、不会终止目标）。宿主的 CLR 工具捕获本类型即可如实回「已取消（未执行）」。
/// <para>继承 <see cref="OperationCanceledException"/>，既有 <c>catch (OperationCanceledException)</c> 语义不变。
/// 注意：命令**已经开始执行**时取消不再生效——引擎会等它执行完并返回真实结果/失败，不会伪报「未执行」，
/// 因此本类型永远不会表示「执行了一部分」。</para>
/// </summary>
public sealed class DebugCommandCanceledException : OperationCanceledException
{
    public DebugCommandCanceledException(CancellationToken cancellationToken)
        : base("调试命令在开始执行前已取消：未执行，无副作用。", cancellationToken)
    {
    }
}
