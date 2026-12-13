using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace DotNetDebuggerMcp.Tools.Debugger;

public static partial class UiTools
{
    /// <summary>等待 UI 条件满足（只读，宿主受控轮询短采样）。</summary>
    [McpServerTool]
    [Description("通过 WPF/Avalonia 进程内 Agent 等待 UI 条件。宿主负责轮询，每次 IPC 在目标 UI 线程执行一次只读的短采样。condition=present（默认，等控件出现）/ absent（完整全根扫描零匹配才确认消失）/ equals（唯一匹配控件的 property 按原生 JSON 标量类型精确比较 value）/ changed（固定首次唯一匹配的节点 Id，跟踪同一节点与真实基线的差异，节点重建不冒用）。automationId/name/text/type 逐项精确匹配并按「与」组合；text 原样全等（保留首尾空白，空串拒绝）。property 支持 IsEnabled/IsVisible/IsChecked/Text/Value，按框架内置类型读取。截断、暂停和暂时不可读均可产生 Unknown。连接/握手失败按暂不可达继续轮询到截止；只有已证实的目标失效（发现记录与握手实例不一致）才判目标失效，进程存活不等于目标失效。结果区分满足、已知未满足、Unknown、取消、目标失效、进程退出和错误，并保留最后一次按时取得的样本与时间。")]
    public static async Task<string> UiWait(
        [Description("目标进程的 pid 或进程名子串。未提供 instance 时必填。")] string process = "",
        [Description("等待条件（默认 present）：present / absent / equals / changed；与 property/value 的组合冲突会拒绝。")] string condition = "present",
        [Description("AutomationId 精确身份定位（全等，不忽略大小写）；与 name/text/type 按「与」组合，至少提供一个定位字段。")] string? automationId = null,
        [Description("精确匹配 AutomationName，缺失时按控件 Name 匹配。区分大小写。")] string? name = null,
        [Description("控件 Text 原样全等定位（保留首尾空白，不作子串匹配；空字符串拒绝）。")] string? text = null,
        [Description("控件类型过滤（UIA 风格名或 CLR 类型名，精确、忽略大小写）。")] string? type = null,
        [Description("equals/changed 必填的标量属性：IsEnabled / IsVisible / IsChecked / Text / Value（白名单，其它属性拒绝或返回不可读）。")] string? property = null,
        [Description("equals 的期望标量，按 property 传原生 JSON 值：IsEnabled/IsVisible 传 true 或 false；IsChecked 传 true/false/null（null=indeterminate）；Value 传数字；Text 传精确字符串（区分大小写）。changed 不传 value（基线自动取真实观测值）。")]
        JsonElement? value = null,
        [Description("最长等待秒数，默认 30，范围 1-300；全部采样共享同一绝对截止时间，每次采样只用剩余预算。")] int timeoutSeconds = 30,
        [Description("已注入 Agent 的实例标识（InstanceId 或 pid）；多实例歧义时必填。")] string instance = "",
        CancellationToken cancellationToken = default,
        RequestContext<CallToolRequestParams>? request = null)
    {
        // 可空绑定将显式 null 与缺项都映射为 C# null，原始请求保留字段是否存在。
        if (value is null && request?.Params?.Arguments?.TryGetValue(nameof(value), out var argument) == true)
            value = argument;
        var argsText = $"process={process} condition={condition} automationId={automationId} name={name} text={text} type={type} property={property} valueSet={value.HasValue} timeout={timeoutSeconds} instance={instance}";
        if (!TryResolveAgent("ui_wait", argsText, process, instance, cancellationToken, out var agent, out var failure))
            return failure;
        if (!agent.Capabilities.Contains(AgentProtocol.MethodWaitSample, StringComparer.Ordinal))
            return Fail("ui_wait", argsText,
                $"当前 Agent（{agent.Framework} {agent.FrameworkVersion}）未声明 wait-sample 能力，请升级目标进程内的运行时 Agent。",
                AgentOutcome.Unsupported);

        var (spec, error) = UiWaitSpec.Create(
            condition, automationId, name, text, type, property, value, timeoutSeconds);
        if (spec is null)
            return Fail("ui_wait", argsText, error);

        try
        {
            var outcome = await UiConditionWait.RunAsync(agent, spec, cancellationToken);
            return Render(agent, spec, argsText, outcome);
        }
        catch (OperationCanceledException) { return Fail("ui_wait", argsText, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent("ui_wait", argsText, ex); }
        catch (Exception ex) { return Fail("ui_wait", argsText, $"运行时 UI 条件等待失败：{ex.Message}", AgentOutcome.Failed); }
    }

    private static string Render(
        AgentInstance agent, UiWaitSpec spec, string argsText, UiConditionWait.UiWaitOutcome outcome)
    {
        var sb = new StringBuilder();
        sb.Append($"UI 条件等待 进程 {agent.ProcessName}(pid={agent.Pid}) instance={agent.InstanceId} "
                  + $"[{agent.Framework} {agent.FrameworkVersion}] condition={ConditionName(spec.Condition)} "
                  + $"{DescribeLocator(spec)} timeout={spec.TimeoutSeconds}s");
        sb.AppendLine();
        sb.Append($"状态: {TerminalName(outcome.Terminal)}");
        sb.AppendLine();
        sb.Append($"说明: {outcome.Detail}");
        sb.AppendLine();
        sb.Append($"观察: {outcome.ObservationCount} 轮，耗时 {outcome.Elapsed.TotalSeconds:0.#}s"
                  + (outcome.LastSampleUtc is { } sampleUtc
                      ? $"，最后样本 {sampleUtc:yyyy-MM-dd HH:mm:ss.fff}Z"
                      : "，无有效样本"));
        // 末次观察是未知轮次（暂停/采样失败，无真实样本）时：原因与末次真实样本同时展示。
        if (outcome.LastObservation is { } pending && pending.MatchCount is null)
        {
            sb.AppendLine();
            sb.Append($"未知轮次: {pending.Detail}（该轮没有真实样本）");
        }
        if (outcome.Baseline is { } baseline)
        {
            sb.AppendLine();
            sb.Append($"基线: 节点 {baseline.NodeId} {spec.Property}={UiConditionWait.FormatScalar(baseline.Value)}"
                      + "（真实基线，固定节点 Id）");
        }
        if (outcome.LastSample is { } sample)
        {
            sb.AppendLine();
            sb.Append($"最后样本: {sample.Detail}");
        }

        var text = sb.ToString();
        return outcome.Terminal is UiWaitTerminal.Satisfied or UiWaitTerminal.KnownNotSatisfied
            ? Done("ui_wait", argsText, text + "\n结果: Completed")
            : Fail("ui_wait", argsText, text, TerminalOutcome(outcome.Terminal));
    }

    private static string ConditionName(UiWaitCondition condition) => condition switch
    {
        UiWaitCondition.Absent => "absent",
        UiWaitCondition.Equals => "equals",
        UiWaitCondition.Changed => "changed",
        _ => "present",
    };

    private static string DescribeLocator(UiWaitSpec spec)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrEmpty(spec.AutomationId)) parts.Add($"automationId=「{spec.AutomationId}」");
        if (!string.IsNullOrEmpty(spec.Name)) parts.Add($"name=「{spec.Name}」");
        if (!string.IsNullOrEmpty(spec.Text)) parts.Add($"text=「{spec.Text}」");
        if (!string.IsNullOrEmpty(spec.Type)) parts.Add($"type=「{spec.Type}」");
        return string.Join(" ", parts);
    }

    private static string TerminalName(UiWaitTerminal terminal) => terminal switch
    {
        UiWaitTerminal.KnownNotSatisfied => "已知未满足（超时：截止时间内末次观察为确定未满足）",
        UiWaitTerminal.Unknown => "Unknown（不可判定）",
        UiWaitTerminal.Canceled => "已取消",
        UiWaitTerminal.TargetGone => "目标失效（发现记录与握手实例不一致）",
        UiWaitTerminal.ProcessExited => "进程退出",
        UiWaitTerminal.Failed => "错误",
        _ => "满足",
    };

    private static AgentOutcome TerminalOutcome(UiWaitTerminal terminal) => terminal switch
    {
        UiWaitTerminal.Unknown => AgentOutcome.OutcomeUnknown,
        UiWaitTerminal.Canceled => AgentOutcome.Canceled,
        _ => AgentOutcome.Failed,
    };
}
