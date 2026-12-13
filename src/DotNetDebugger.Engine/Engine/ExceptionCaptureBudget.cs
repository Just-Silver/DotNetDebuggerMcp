namespace DotNetDebugger.Engine.Engine;

/// <summary>
/// 异常观察捕获的会话内预算（有界保护）：上限 <see cref="Limit"/> 条，最后一档额度用尽时该条仍记录、
/// 并随之报告达上限（调用方据此自动停止捕获并显式告知 agent）；重新开启时 <see cref="Reset"/> 恢复预算。
/// 单线程使用（命令泵线程内读写）。
/// </summary>
internal sealed class ExceptionCaptureBudget
{
    /// <summary>捕获上限（条）：与 Session 事件历史同款保守有界语义。</summary>
    public const int Limit = 500;

    private int _count;
    private bool _limitReported;

    /// <summary>
    /// 申请一次捕获额度。true=可捕获（<paramref name="limitJustReached"/> 在最后一档额度用尽时为 true，
    /// 调用方须记录该条后随之自动停止捕获并报告）；false=已超限（<paramref name="limitJustReached"/>
    /// 仅在首次超限时为 true，作为防御性报告，正常流在最后一档已停止）。
    /// </summary>
    public bool TryConsume(out bool limitJustReached)
    {
        limitJustReached = false;
        if (_count >= Limit)
        {
            if (!_limitReported)
            {
                _limitReported = true;
                limitJustReached = true;
            }
            return false;
        }
        _count++;
        if (_count >= Limit && !_limitReported)
        {
            // 最后一档额度：本条仍记录，达上限随之报告——不等下一条异常才切换停止
            _limitReported = true;
            limitJustReached = true;
        }
        return true;
    }

    /// <summary>重置预算（重新开启捕获时调用）。</summary>
    public void Reset()
    {
        _count = 0;
        _limitReported = false;
    }

    /// <summary>快照：已捕获条数（封顶 Limit）+ 是否已触达上限并停止。</summary>
    public (int Count, bool LimitReached) Snapshot() => (_count, _limitReported);
}
