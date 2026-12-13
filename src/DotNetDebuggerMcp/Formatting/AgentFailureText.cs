using System.Text;
using DotNetDebuggerMcp.Results;
using SharpSight.Agent.Core;

namespace DotNetDebuggerMcp.Formatting;

internal static class AgentFailureText
{
    public static string Format(AgentException error,
        string unknownHint = "结果未知；请先用 ui_get/ui_wait 查询实际状态，不要直接重试。")
    {
        var failure = AgentFailure.From(error);
        var text = new StringBuilder(error.Message).Append("\n结果: ").Append(failure.Outcome);
        if (failure.RequestId is { } requestId)
            text.Append("\n请求: ").Append(requestId);
        if (failure.Stage != AgentCallStage.None)
            text.Append("\n阶段: ").Append(failure.Stage);
        if (failure.Outcome == AgentOutcome.OutcomeUnknown)
            text.Append("\n提示: ").Append(unknownHint);
        else if (failure.Outcome == AgentOutcome.NotExecuted)
            text.Append("\n提示: 已确认未执行。");
        return text.ToString();
    }
}
