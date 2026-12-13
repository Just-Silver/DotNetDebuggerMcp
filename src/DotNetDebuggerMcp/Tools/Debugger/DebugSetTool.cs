using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using DotNetDebugger.Session;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.RuntimeHistory;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 停点现场改写工具（W1 debug_set）：把停点现场的值改成给定新值后继续观察行为——二分定位实验的闭环工具。
/// path 与 debug_evaluate 同款（根=栈顶帧局部/参数名 + 字段/下标链）；value 由 Session WriteValueParser 判定文法
/// （null/bool/数字=字面量 → 按目标类型转换；同帧对象路径=引用重定向）。写进程内存有崩目标风险——明示并只写可定位目标。
/// </summary>
[McpServerToolType]
public static class DebugSetTool
{
    /// <summary>
    /// 单测专用故障/时序注入：在「采集停点 + 通过投递前乐观检查」之后、真正投递写命令之前触发（生产为 null）。
    /// 用于确定性地构造「写命令与 continue 竞争」的窗口（真实 SDK 并发无法精确到泵内顺序）。
    /// </summary>
    internal static Func<CancellationToken, Task>? BeforeWriteForTest { get; set; }

    /// <summary>
    /// 改写停点现场的值后继续（进程需停在断点/异常）：把局部变量/参数/对象字段/数组元素改成给定值，
    /// 返回「原值 → 新值」回显（防误判改写是否触及原因）。
    /// path 为目标路径（根=栈顶帧局部/参数名，支持字段 .a 与数组下标 [n]，同 debug_evaluate）。
    /// value 支持：null（引用置空）/ true|false / 数字（无符号 0x 十六进制，或带符号十进制整数/小数/科学计数，
    /// 可带 m/f/d 后缀——浮点目标接受小数/后缀，整型拒后缀；枚举仅底层 GenericValue 形态可写整数值，enum 对象字段 v1 降级）/
    /// 或同帧另一条对象路径（引用重定向，如 cfg.Backup）。
    /// 不支持：改 readonly/const/静态字段、构造新对象、改字符串内容（双引号/单引号文本不在文法内，char 用整数码点）、表达式/方法调用；
    /// decimal 字段目标 v1 不支持整值写（中文降级提示）。
    /// 注意风险：写目标进程内存可能使其崩溃，只改你确认的变量；目标引用为 null 时的重定向无类型校验，请保证源与目标同型；改完用 debug_continue 观察行为是否变化。
    /// </summary>
    /// <param name="path">目标路径（必填），如 scores[2]、b.A、i、cfg.Current（根为栈顶帧局部/参数名）。</param>
    /// <param name="value">新值（必填）：null / true|false / 数字（无符号 0x 或带符号十进制，可带小数/m/f/d 后缀）/ 同帧对象路径（引用重定向）。</param>
    /// <param name="threadId">线程 id；缺省 0 = 用最近停点线程。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果（含原值→新值回显）或中文提示。</returns>
    [McpServerTool]
    [Description("改写停点现场的值（进程需停在断点/异常）：局部变量/参数/对象字段/数组元素，返回「原值 → 新值」回显。path 同 debug_evaluate。value 为字符串，支持 null / true|false / 数字（0x 或十进制，可带 m/f/d 后缀，整型拒后缀）/ 同帧另一对象路径（引用重定向）。不支持 readonly/const/静态字段、构造对象、改字符串内容、表达式；decimal 与 enum 对象字段 v1 降级。风险：写内存可能崩目标；重定向无类型校验。OutcomeUnknown 时先核对原会话及现场值，勿直接重试。")]
    public static async Task<string> DebugSet(
        [Description("目标路径（必填），如 scores[2]、b.A、i、cfg.Current（根为栈顶帧局部/参数名）。")] string path,
        [Description("新值（必填）：null / true|false / 数字（无符号 0x 十六进制，或带符号十进制整数/小数/科学计数，可带 m/f/d 后缀）/ 同帧对象路径（引用重定向）。")] string value,
        [Description("线程 id；缺省 0 = 用最近停点线程。")] int threadId = 0,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "缺少 path（必填）。目标路径如 b.A、scores[2]、i（根为栈顶帧局部/参数名，支持字段与数组下标）。";
        if (string.IsNullOrWhiteSpace(value))
            return "缺少 value（必填）。支持 null / true|false / 数字 / 同帧对象路径（引用重定向）。";
        if (!DebugInspectTool.TryRequireStopped(out var active, out var error)) return error;

        var stop = active.Buffer.LastStop;
        var tid = threadId > 0 ? threadId : active.Buffer.StoppedThreadId;
        if (tid <= 0) return "无停点线程可写（先 debug_continue 运行至断点停下）。";

        // 写必须绑定到「采集时的停点」：用本次从缓冲读到的停点序号（即我们据其解析 path 的那个停点），
        // 引擎在泵内比对——continue/单步/新停点之后序号已变，旧写被拒绝，不会落到新停点的同名变量上。
        // 快照无序号（老口径事件）时退回引擎当前序号：这是尽力而为，只会导致「拒绝更宽松」而非误写别处。
        var expectedStopSerial = stop?.StopSerial is > 0 ? stop.StopSerial : active.Session.StopSerial;

        try
        {
            // path 与 debug_evaluate 同款文法：变量名/字段链/数组下标（字面量/comparison 等非路径形态拒绝）
            if (ExpressionParser.Parse(path) is not PathNode target)
                return $"path「{path}」不是有效路径（应为变量名/字段/下标链，如 b.A、scores[2]、i）。";
            var write = WriteValueParser.Parse(value);
            if (!StillAtStop()) return "NotExecuted：调试会话或停点已变化，请用 debug_wait 重新核对。";
            if (BeforeWriteForTest is { } gate) await gate(cancellationToken);
            var result = await active.Session.SetPathValueAsync(tid, target.Root, target.Segments, write, cancellationToken, expectedStopSerial);
            RuntimeEvidence.RecordClr(active, "clr-set", path, new { ThreadId = tid, Result = result });
            DebugSessionService.Manager.Actions.Log("debug_set", $"{path} = {value}", "ok");

            var echo = $"路径 {path} 已改：原值 {result.OldDisplay} → 新值 {result.NewDisplay}" +
                       (result.TypeName is null ? "" : $"（{result.TypeName}）");
            if (!StillAtStop()) return $"原会话 {active.Session.SessionId} {echo}。停点或会话已变化，请用 debug_wait 核对当前状态。";
            return echo +
                   "。进程仍在停点——可用 debug_evaluate 复核；debug_continue 运行观察行为变化。" +
                   "提示：若断点设在方法入口，局部变量尚未初始化，单步后可能被重新赋值覆盖。";
        }
        catch (ExpressionEvaluationException ex)
        {
            return ex.Message; // value 文法/路径错误：本身即面向 agent 的中文提示
        }
        catch (DebugCommandCanceledException)
        {
            return "NotExecuted：写入开始前已取消。";
        }
        catch (DebugPathWriteNotExecutedException ex)
        {
            // 引擎在泵内判定「停点身份已变」：目标内存确定未改动，可安全重新采集后重试。
            RuntimeEvidence.RecordClr(active, "clr-set", path, new { ThreadId = tid, Outcome = "NotExecuted", Reason = ex.Message });
            return $"NotExecuted：{ex.Message}";
        }
        catch (DebugPathWriteCommittedException ex)
        {
            RuntimeEvidence.RecordClr(active, "clr-set", path, new
            {
                ThreadId = tid, WriteCommitted = true, Outcome = "OutcomeUnknown", ex.OldDisplay, ex.TypeName,
                ReadbackError = ex.InnerException?.Message
            });
            return $"OutcomeUnknown：会话 {active.Session.SessionId}，原值 {ex.OldDisplay}。{ex.Message} 先用 debug_wait 确认停点，再用 debug_evaluate 核对。";
        }
        catch (ObjectDisposedException ex)
        {
            // 引擎已停止/未入队：命令确定未执行（不是 OutcomeUnknown），可安全重新建会话后再写。
            // 必须排在 InvalidOperationException 之前（ObjectDisposedException 派生自它）。
            return $"NotExecuted：调试引擎已停止，改写未执行。{ex.Message}";
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message; // 引擎路径写错误（段/类型/readonly/降级提示）
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return $"OutcomeUnknown：无法确认会话 {active.Session.SessionId} 的改写结果。{ex.Message} 请用 debug_wait 和 debug_evaluate 复核，勿直接重试。";
        }

        bool StillAtStop() => ReferenceEquals(DebugSessionService.Manager.Active, active)
            && active.Buffer.CurrentState == DebugSessionState.Stopped && ReferenceEquals(stop, active.Buffer.LastStop);
    }
}
