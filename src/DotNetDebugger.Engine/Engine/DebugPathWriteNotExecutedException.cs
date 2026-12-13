namespace DotNetDebugger.Engine.Engine;

/// <summary>
/// 路径写值**未执行**：命令在队列里等到执行时，会话已不在采集时的那个停点（continue/单步/新停点/断开），
/// 引擎拒绝写入，目标内存未改动。
/// <para>为什么要引擎侧判定：宿主「投递前仍在停点」只是乐观快照，写命令可能与 continue 同时排队；泵按 FIFO
/// 先跑 continue、再把新停点折叠为 Stopped，随后执行写命令——此时按旧线程 id/旧帧名解析会落到**新停点**的
/// 同名变量上且事后无法撤回。故写命令携带采集时的停点序号，泵内比对不一致即拒绝。</para>
/// <para>继承 <see cref="InvalidOperationException"/>，既有「写失败」通用处理仍能捕获；需要区分
/// 「确定未执行」时优先捕获本类型。</para>
/// </summary>
public sealed class DebugPathWriteNotExecutedException : InvalidOperationException
{
    public DebugPathWriteNotExecutedException(string path, long expectedStopSerial, long currentStopSerial)
        : base($"路径 {path} 的写入未执行：采集停点（#{expectedStopSerial}）之后进程已继续或停在别处（当前停点 #{currentStopSerial}）。"
               + "目标内存未改动；如仍需改写，请用 debug_wait 重新确认停点后再写。")
    {
        Path = path;
        ExpectedStopSerial = expectedStopSerial;
        CurrentStopSerial = currentStopSerial;
    }

    /// <summary>写入路径（root.field[0]…）。</summary>
    public string Path { get; }

    /// <summary>采集写目标时的停点序号。</summary>
    public long ExpectedStopSerial { get; }

    /// <summary>泵内执行该写命令时的停点序号。</summary>
    public long CurrentStopSerial { get; }
}
