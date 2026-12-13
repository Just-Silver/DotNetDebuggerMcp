using DotNetDebuggerMcp.Tools.Debugger;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// P2：附加失败的中文化（把裸 COM/HRESULT 错误转成对 agent 可操作的中文提示）。纯函数，恒跑。
/// </summary>
public sealed class DescribeAttachFailureTests
{
    [Fact]
    public void 已附加的错误码给出恢复路径而不依赖异常语言()
    {
        var text = DebugSessionTool.DescribeAttachFailure(new ClrDebug.DebugException("原生错误", ClrDebug.HRESULT.CORDBG_E_DEBUGGER_ALREADY_ATTACHED));
        Assert.Contains("已被", text);
        Assert.Contains("debug_session(action=disconnect)", text);
    }

    [Fact]
    public void 已有会话的中文提示_原样返回()
    {
        const string msg = "已有活动调试会话（pid=123）。同一时刻仅支持一个调试会话，请先 debug_session(action=disconnect) 或 debug_session(action=terminate) 后再附加。";
        var text = DebugSessionTool.DescribeAttachFailure(new InvalidOperationException(msg));
        Assert.Contains(msg, text);
    }

    [Fact]
    public void 未识别错误_保留原文()
    {
        var text = DebugSessionTool.DescribeAttachFailure(new InvalidOperationException("CORDBG_E_PROCESS_NOT_SYNCHRONIZED"));
        Assert.Contains("CORDBG_E_PROCESS_NOT_SYNCHRONIZED", text);
        Assert.DoesNotContain("已被", text);
        Assert.Contains("附加调试失败", text);
    }
}
