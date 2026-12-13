using DotNetDebugger.Engine.Models;

namespace DotNetDebugger.Session.Models;

/// <summary>停点现场：进程停在何处/为何停（供 debug_wait/debug_frame 等查询）。</summary>
/// <param name="StopSerial">引擎停点序号（与事件负载同一值）：写值等有副作用操作据此把请求绑定到该停点，
/// 引擎拒绝在别的停点上执行旧请求。</param>
public sealed record StopContext(
    DateTimeOffset UtcTimestamp,
    DebugEventKind Kind,          // BreakpointHit/StepCompleted/ExceptionHit
    int ThreadId,
    FrameLocation? TopFrame,
    string? Reason,               // 断点描述 / step reason / 异常类型
    int? BreakpointId = null,
    string? Message = null,       // 异常停点的异常 Message（其它停点为 null）
    long StopSerial = 0);         // 引擎停点序号（0 = 未知/老口径事件）

/// <summary>会话摘要（供 debug_wait 返回与轨迹关联）。</summary>
public sealed record DebugSessionInfo(
    string SessionId,
    string TargetDescription,
    DebugSessionState State,
    DateTimeOffset StartedAt,
    StopContext? LastStop,
    int BreakpointCount);
