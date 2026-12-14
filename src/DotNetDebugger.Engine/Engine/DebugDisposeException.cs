namespace DotNetDebugger.Engine.Engine;

/// <summary>
/// 释放未确认：引擎/泵未在时限内完成 detach 或目标退出确认。继承 InvalidOperationException——
/// 既有按 InvalidOperationException 处理断开失败的调用方语义不变；「释放未确认」与「目标已退出、已确认收口」可区分。
/// </summary>
public sealed class DebugDisposeException : InvalidOperationException
{
    public DebugDisposeException(string message, Exception? inner = null) : base(message, inner) { }
}
