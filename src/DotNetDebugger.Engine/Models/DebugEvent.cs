namespace DotNetDebugger.Engine.Models;

/// <summary>调试事件种类（spec §4.2）。</summary>
public enum DebugEventKind
{
    SessionStateChanged,
    BreakpointHit,
    StepCompleted,
    ExceptionHit,
    ExceptionSkipped,
    TraceHit,
    BreakpointConditionFailed,
    ThreadsChanged,
    EngineLog,
    BreakpointsChanged,
    /// <summary>异常观察记录（Phase 04 显式捕获：不停进程，按真实回调阶段带证据入有界历史）。</summary>
    ExceptionObserved,
}

/// <summary>
/// 统一调试事件（spec §4.2 契约）：SessionId/Sequence/UtcTimestamp/Kind/Payload。
/// </summary>
public sealed record DebugEvent(
    string SessionId,
    long Sequence,
    DateTimeOffset UtcTimestamp,
    DebugEventKind Kind,
    object? Payload = null);

/// <summary>会话状态（spec §4.1 状态机）。</summary>
public enum DebugSessionState
{
    None,
    Launching,
    Attaching,
    Running,
    Stopped,
    Exited,
    Detached,
}

/// <summary>会话状态变更事件载荷。</summary>
public sealed record SessionStateChangedPayload(DebugSessionState State, string? Reason);

/// <summary>断点命中事件载荷（含栈顶帧位置与引擎停点序号）。</summary>
public sealed record BreakpointHitPayload(int BreakpointId, int ThreadId, FrameLocation? TopFrame, long StopSerial = 0);

/// <summary>单步完成事件载荷（含引擎停点序号）。</summary>
public sealed record StepCompletedPayload(int ThreadId, FrameLocation? TopFrame, string Reason, long StopSerial = 0);

/// <summary>
/// 异常回调阶段（ICorDebug Exception2 的 <c>CorDebugExceptionCallbackType</c> 真实区分）：
/// 停点决策严格限定 FirstChance（其余是同一异常传播的后续阶段，重复停/重复计数只干扰），
/// 观察捕获按阶段如实记录。
/// </summary>
public enum ExceptionPhase
{
    FirstChance,
    UserFirstChance,
    CatchHandlerFound,
    Unhandled,
    Unknown,
}

/// <summary>first-chance 异常命中事件载荷（含引擎停点序号）。</summary>
public sealed record ExceptionHitPayload(int ThreadId, string ExceptionType, string? Message, FrameLocation? TopFrame,
    ExceptionPhase Phase = ExceptionPhase.FirstChance, string? EvidenceError = null, long StopSerial = 0);

/// <summary>异常被过滤器跳过事件载荷（不停进程；Session 计数后供 debug_wait 给不命中反馈）。</summary>
public sealed record ExceptionSkippedPayload(int ThreadId, string ExceptionType, string? Message,
    ExceptionPhase Phase = ExceptionPhase.FirstChance, string? EvidenceError = null);

/// <summary>
/// 异常观察记录载荷（Phase 04 显式捕获：不停进程；Session 折叠进有界历史供 debug_exceptions 查询）。
/// 证据读取失败时 EvidenceError 非空且如实带原因——不吞错、不伪称 empty。
/// </summary>
public sealed record ExceptionObservedPayload(int ThreadId, string ExceptionType, string? Message,
    FrameLocation? TopFrame, ExceptionPhase Phase, string? EvidenceError = null);

/// <summary>trace 断点单行变量摘要（P5：快照不展开 children，token 可控；Name 空时用 slotN）。</summary>
public sealed record TraceVariable(string Scope, string? Name, int Slot, string Display);

/// <summary>trace 断点命中事件载荷（不停进程；Session 折叠进环形轨迹，debug_wait 批量消费）。</summary>
public sealed record TraceHitPayload(
    int BreakpointId,
    int ThreadId,
    DateTimeOffset UtcTimestamp,
    FrameLocation? TopFrame,
    IReadOnlyList<TraceVariable> Variables);

/// <summary>断点条件求值失败事件载荷（P7：不停进程；Session consume 式计数，debug_wait 反馈防静默空等）。</summary>
public sealed record BreakpointConditionFailedPayload(int BreakpointId, int ThreadId, string Error);

/// <summary>线程列表变化事件载荷。</summary>
public sealed record ThreadsChangedPayload(IReadOnlyList<DebugThreadInfo> Threads);

/// <summary>引擎日志事件载荷。</summary>
public sealed record EngineLogPayload(string Level, string Message);

/// <summary>断点集合变更事件载荷（快照全量；设/删/清后在命令泵内发布，UI 推送替代轮询）。</summary>
public sealed record BreakpointsChangedPayload(IReadOnlyList<BreakpointSnapshot> Breakpoints);

/// <summary>断点快照（不含运行时绑定信息）。R6：源行型断点带 SourcePath/SourceLine（非空时 MethodToken/IlOffset=0）。</summary>
public sealed record BreakpointSnapshot(int Id, string ModuleName, int MethodToken, int IlOffset, string? SourcePath = null, int SourceLine = 0)
{
    /// <summary>是否源行型断点（快照展示用）。</summary>
    public bool IsSourceLine => SourcePath is not null;
}
