using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SdkContractHost;

/// <summary>嵌套对象参数/结果：覆盖复杂对象 schema 与递归属性。</summary>
public sealed record ContractPayload(string Name, int Count);

public enum MatchMode { Prefix, Exact }

/// <summary>
/// 结构化输出结果：同时含必填/可空字段，用于验证 outputSchema/structuredContent 与显式 null。
/// </summary>
public sealed record ContractEcho(
    int Count,
    bool Flag,
    double Ratio,
    string Label,
    string[] Tags,
    ContractPayload Payload,
    string? RequiredNote,
    string? Note,
    int? OptionalCount,
    long Sequence,
    decimal Amount,
    MatchMode Mode);

/// <summary>
/// SDK 原生工具合同：只用框架自带能力（参数绑定、schema 生成、结构化结果、取消令牌），
/// 不引入产品工具。
/// </summary>
[McpServerToolType]
public static class ContractTools
{
    /// <summary>回显全部原生类型；必填在无默认值参数上，可空/可选由默认值表达。</summary>
    [McpServerTool(Name = "contract_echo", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("回显原生类型参数，用于验证必填/可选、整数/布尔/浮点/字符串/数组/对象与 null。")]
    public static Task<ContractEcho> Echo(
        [Description("整型计数")] int count,
        [Description("布尔开关")] bool flag,
        [Description("浮点比例")] double ratio,
        [Description("字符串标签")] string label,
        [Description("字符串数组")] string[] tags,
        [Description("嵌套对象")] ContractPayload payload,
        [Description("必填但可空，缺失返回工具错误，显式 null 是合法值")] string? requiredNote,
        [Description("可选且可空；用于验证可选参数与显式 null 序列化")] string? note = null,
        [Description("可空整数")] int? optionalCount = null,
        [Description("64 位序号")] long sequence = 0,
        [Description("十进制金额")] decimal amount = 0,
        [Description("匹配方式")] MatchMode mode = MatchMode.Prefix)
        => Task.FromResult(new ContractEcho(count, flag, ratio, label, tags, payload, requiredNote,
            note, optionalCount, sequence, amount, mode));

    /// <summary>业务失败：以工具结果 IsError=true 表达，而不是协议错误。</summary>
    [McpServerTool(Name = "contract_fail", ReadOnly = true, OpenWorld = false)]
    [Description("返回 IsError=true 的工具结果，用于验证业务错误与协议错误的边界。")]
    public static CallToolResult Fail([Description("错误文本")] string message = "expected failure")
        => new()
        {
            IsError = true,
            Content = [new TextContentBlock { Text = message }],
        };

    /// <summary>等待取消：客户端发送 notifications/cancelled 时记录令牌已观察，供独立进程断言。</summary>
    [McpServerTool(Name = "contract_cancel", ReadOnly = true, OpenWorld = false)]
    [Description("等待取消令牌；被取消时向 stderr 写 contract_cancel:observed。")]
    public static async Task<string> Cancel(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return "not-cancelled";
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("contract_cancel:observed");
            throw;
        }
    }
}
