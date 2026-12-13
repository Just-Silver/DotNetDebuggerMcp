namespace DotNetDebugger.Engine.Engine;

/// <summary>
/// 异常回调证据（类型全名 + _message 消息 + 显式读取错误）：读取失败必须带 Error 如实上报——
/// 不吞错、不伪称 empty；消费方按 Error 是否为 null 判定证据可用性。
/// </summary>
internal readonly record struct ExceptionEvidence(string TypeName, string? Message, string? Error)
{
    /// <summary>证据完全不可用（连异常对象都没读到）时的类型占位——此时 Error 必非空。</summary>
    public const string UnavailableType = "<不可用>";
}
