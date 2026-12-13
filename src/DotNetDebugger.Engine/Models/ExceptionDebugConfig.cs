namespace DotNetDebugger.Engine.Models;

/// <summary>
/// 异常调试配置快照（debug_exceptions(action=status) 的「当前状态」数据源，与「已发生事件」分离）。
/// 全部经命令泵内读取，反映引擎侧真实开关状态。
/// </summary>
public sealed record ExceptionDebugConfig(
    bool FilterSet,
    string? FilterTypeName,
    bool CaptureEnabled,
    int CapturedCount,
    bool CaptureLimitReached,
    int CaptureLimit = 500)
{
    /// <summary>无会话/引擎未就绪时的空配置。</summary>
    public static readonly ExceptionDebugConfig Empty = new(false, null, false, 0, false);
}
