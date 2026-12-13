using DotNetDebuggerMcp.Services;
using SharpSight.Agent.Core;
using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// ui_wait 条件等待的业务行为：参数合同（组合冲突/标量类型解析）、三值评估
///（截断与无根扫描绝不判消失、歧义拒绝、类型冲突不判等）、changed 真实基线与固定 Id、
/// 七终态受控轮询（IPC 边界注入假采样器，验证共用绝对截止与逐次剩余预算）。
/// </summary>
public sealed class UiConditionWaitTests
{
    // ===== 参数合同 =====

    [Theory]
    [InlineData("mystery")]
    [InlineData("")]
    [InlineData("presence")]
    public void 条件取值无效时拒绝(string condition)
    {
        var (spec, error) = UiWaitSpec.Create(condition, "id1", null, null, null, null, null, 5);
        Assert.Null(spec);
        Assert.Contains("condition 无效", error);
    }

    [Fact]
    public void 至少需要一个定位字段()
    {
        var (spec, error) = UiWaitSpec.Create("present", null, null, null, null, null, null, 5);
        Assert.Null(spec);
        Assert.Contains("定位字段", error);
    }

    [Fact]
    public void present与property组合冲突时拒绝()
    {
        var (spec, error) = UiWaitSpec.Create("present", "id1", null, null, null, "Text", null, 5);
        Assert.Null(spec);
        Assert.Contains("冲突", error);
    }

    [Fact]
    public void absent与value组合冲突时拒绝()
    {
        var (spec, error) = UiWaitSpec.Create("absent", "id1", null, null, null, null, Str("x"), 5);
        Assert.Null(spec);
        Assert.Contains("冲突", error);
    }

    [Fact]
    public void equals缺少property时拒绝()
    {
        var (spec, error) = UiWaitSpec.Create("equals", "id1", null, null, null, null, Str("x"), 5);
        Assert.Null(spec);
        Assert.Contains("需要 property", error);
    }

    [Fact]
    public void property不在白名单时拒绝()
    {
        var (spec, error) = UiWaitSpec.Create("equals", "id1", null, null, null, "Password", Str("x"), 5);
        Assert.Null(spec);
        Assert.Contains("property 无效", error);
    }

    [Theory]
    [InlineData("IsEnabled", "yes")]
    [InlineData("IsVisible", "1")]
    [InlineData("IsChecked", "checked")]
    [InlineData("Value", "abc")]
    public void equals期望值与标量类型不符时拒绝(string property, string value)
    {
        // 字符串化值不再被猜测类型：原生 JSON 字符串对 bool/number 属性一律拒绝。
        var (spec, error) = UiWaitSpec.Create("equals", "id1", null, null, null, property, Str(value), 5);
        Assert.Null(spec);
        Assert.Contains("value", error);
    }

    [Fact]
    public void equals缺少value时拒绝()
    {
        var (spec, error) = UiWaitSpec.Create("equals", "id1", null, null, null, "Text", null, 5);
        Assert.Null(spec);
        Assert.Contains("需要 value", error);
    }

    [Fact]
    public void equals接受显式JSON_null作为IsChecked的indeterminate()
    {
        var (spec, error) = UiWaitSpec.Create("equals", "id1", null, null, null, "IsChecked", JsonNull(), 5);
        Assert.True(spec is not null, error);
        Assert.Equal(JsonValueKind.Null, spec!.Expected!.Value.ValueKind);
    }

    [Fact]
    public void equals显式JSON_null与未传在非IsChecked属性上区分()
    {
        // 未传 value 是「缺值」；显式 JSON null 是「提供了 null 标量」——后者类型不符，如实拒绝。
        var (missing, _) = UiWaitSpec.Create("equals", "id1", null, null, null, "Text", null, 5);
        var (explicitNull, error) = UiWaitSpec.Create("equals", "id1", null, null, null, "Text", JsonNull(), 5);
        Assert.Null(missing);
        Assert.Null(explicitNull);
        Assert.Contains("value", error);
    }

    [Fact]
    public void changed不接受显式value()
    {
        var (spec, error) = UiWaitSpec.Create("changed", "id1", null, null, null, "Text", Str("x"), 5);
        Assert.Null(spec);
        Assert.Contains("不需要 value", error);
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(-5, 30)]
    [InlineData(5, 5)]
    [InlineData(999, 300)]
    public void 超时钳制到合理范围(int input, int expected)
    {
        var (spec, error) = UiWaitSpec.Create("present", "id1", null, null, null, null, null, input);
        Assert.True(spec is not null, error);
        Assert.Equal(expected, spec!.TimeoutSeconds);
    }

    [Fact]
    public void equals期望值保留原生JSON标量类型()
    {
        var (enabled, _) = UiWaitSpec.Create("equals", "id1", null, null, null, "IsEnabled", Bool(true), 5);
        Assert.Equal(JsonValueKind.True, enabled!.Expected!.Value.ValueKind);

        var (isChecked, _) = UiWaitSpec.Create("equals", "id1", null, null, null, "IsChecked", JsonNull(), 5);
        Assert.Equal(JsonValueKind.Null, isChecked!.Expected!.Value.ValueKind);

        var (number, _) = UiWaitSpec.Create("equals", "id1", null, null, null, "Value", Num(42.5), 5);
        Assert.Equal(42.5, number!.Expected!.Value.GetDouble());

        var (text, _) = UiWaitSpec.Create("equals", "id1", null, null, null, "Text", Str("Done"), 5);
        Assert.Equal("Done", text!.Expected!.Value.GetString());
    }

    [Fact]
    public void text定位保留首尾空白用于全等匹配()
    {
        // 首尾空白是定位值的一部分：Text 全等匹配不得预先修剪。
        var (spec, error) = UiWaitSpec.Create("present", null, null, "  padded  ", null, null, null, 5);
        Assert.True(spec is not null, error);
        Assert.Equal("  padded  ", spec!.Text);
    }

    [Fact]
    public void text空字符串定位被拒绝而不是静默丢弃()
    {
        // 空串与「未传」在匹配端不可区分，如实拒绝；空白串仍是合法定位值（见上一条）。
        var (spec, error) = UiWaitSpec.Create("present", "id1", null, "", null, null, null, 5);
        Assert.Null(spec);
        Assert.Contains("空字符串", error);
    }

    [Fact]
    public void 标量展示原样返回字符串不脱敏()
    {
        Assert.Equal("「s3cr3t-value」", UiConditionWait.FormatScalar(Str("s3cr3t-value")));
    }

    [Fact]
    public void 标量展示区分无观测值JSON_null与未知类型()
    {
        Assert.Equal("（无）", UiConditionWait.FormatScalar(null));
        Assert.Equal("（null）", UiConditionWait.FormatScalar(JsonNull()));
        Assert.Equal("（未知标量）",
            UiConditionWait.FormatScalar(JsonSerializer.SerializeToElement(new { nested = 1 })));
    }

    // ===== 三值评估 =====

    [Fact]
    public void present正向命中不依赖扫描完整()
    {
        var eval = new UiWaitEvaluator(Spec());
        var verdict = eval.Observe(Sample(matchCount: 1, scanComplete: false, truncated: true), DateTime.UtcNow);
        Assert.Equal(UiWaitSampleVerdict.True, verdict);
    }

    [Fact]
    public void present零命中且完整扫描为确定否定()
    {
        var eval = new UiWaitEvaluator(Spec());
        Assert.Equal(UiWaitSampleVerdict.False, eval.Observe(Sample(matchCount: 0), DateTime.UtcNow));
    }

    [Fact]
    public void present零命中但扫描不完整为Unknown()
    {
        var eval = new UiWaitEvaluator(Spec());
        Assert.Equal(UiWaitSampleVerdict.Unknown,
            eval.Observe(Sample(matchCount: 0, scanComplete: false, truncated: true), DateTime.UtcNow));
    }

    [Fact]
    public void absent完整扫描零命中才判消失()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "absent"));
        Assert.Equal(UiWaitSampleVerdict.True, eval.Observe(Sample(matchCount: 0), DateTime.UtcNow));
    }

    [Fact]
    public void absent截断扫描零命中不得判消失()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "absent"));
        Assert.Equal(UiWaitSampleVerdict.Unknown,
            eval.Observe(Sample(matchCount: 0, scanComplete: false, truncated: true), DateTime.UtcNow));
    }

    [Fact]
    public void absent无可视根不得判消失()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "absent"));
        Assert.Equal(UiWaitSampleVerdict.Unknown,
            eval.Observe(Sample(matchCount: 0, scanComplete: false, roots: 0), DateTime.UtcNow));
    }

    [Fact]
    public void absent仍命中时为确定未满足()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "absent"));
        Assert.Equal(UiWaitSampleVerdict.False,
            eval.Observe(Sample(matchCount: 2, scanComplete: false, truncated: true), DateTime.UtcNow));
    }

    [Fact]
    public void equals唯一匹配完整扫描且标量一致为True()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "Text", value: Str("Done")));
        Assert.Equal(UiWaitSampleVerdict.True, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, value: Str("Done"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
    }

    [Fact]
    public void equals标量不一致为确定否定()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "Text", value: Str("Done")));
        Assert.Equal(UiWaitSampleVerdict.False, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, value: Str("Other"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
    }

    [Fact]
    public void equals多匹配拒绝歧义不取第一个()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "Text", value: Str("Done")));
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(
            Sample(matchCount: 3, nodeId: 7, value: Str("Done"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
        Assert.Contains("歧义", eval.LastObservation!.Detail);
        Assert.Null(eval.Baseline);
    }

    [Fact]
    public void equals唯一匹配但扫描不完整时唯一性不可信()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "Text", value: Str("Done")));
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(
            Sample(matchCount: 1, scanComplete: false, truncated: true, nodeId: 7,
                value: Str("Done"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
    }

    [Fact]
    public void equals属性不可读为Unknown且可继续轮询()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "Text", value: Str("Done")));
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, valueState: AgentWaitSampleStates.Unavailable), DateTime.UtcNow));
        Assert.Null(eval.PermanentTerminal);
    }

    [Fact]
    public void Agent版本不支持属性时永久Unknown()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "Text", value: Str("Done")));
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, valueState: AgentWaitSampleStates.Unsupported), DateTime.UtcNow));
        Assert.Equal(UiWaitTerminal.Unknown, eval.PermanentTerminal);
        Assert.Contains("Unsupported", eval.PermanentReason);
    }

    [Fact]
    public void equals标量类型冲突不算相等()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "IsEnabled", value: Bool(true)));
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, value: Str("True"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
        Assert.Contains("类型", eval.LastObservation!.Detail);
    }

    [Fact]
    public void equals布尔属性实测null视为类型冲突()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "IsEnabled", value: Bool(true)));
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, value: JsonNull(), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
    }

    [Fact]
    public void equals期望null与实测null相等()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "IsChecked", value: JsonNull()));
        // 真实协议往返：null 标量经 AgentJson 序列化/反序列化后成为 nullable null（证实格式），
        // 须按 IsChecked + ValueState=Read 恢复为已观测 null 再比较。
        var wire = AgentJson.FromElement<AgentWaitSampleResult>(AgentJson.ToElement(
            Sample(matchCount: 1, nodeId: 7, value: JsonNull(), valueState: AgentWaitSampleStates.Read)));
        Assert.Null(wire.Value);
        Assert.Equal(UiWaitSampleVerdict.True, eval.Observe(wire, DateTime.UtcNow));
    }

    [Fact]
    public void equals暂不可读的null不因恢复而被判等()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "IsChecked", value: JsonNull()));
        var wire = AgentJson.FromElement<AgentWaitSampleResult>(AgentJson.ToElement(
            Sample(matchCount: 1, nodeId: 7, value: null, valueState: AgentWaitSampleStates.Unavailable)));
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(wire, DateTime.UtcNow));
    }

    [Fact]
    public void equals布尔标量按JSON类型比较()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "IsEnabled", value: Bool(true)));
        Assert.Equal(UiWaitSampleVerdict.True, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, value: Bool(true), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
        Assert.Equal(UiWaitSampleVerdict.False, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, value: Bool(false), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
    }

    [Fact]
    public void equals数字标量精确比较()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "equals", property: "Value", value: Num(42.5)));
        Assert.Equal(UiWaitSampleVerdict.True, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, value: Num(42.5), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
        Assert.Equal(UiWaitSampleVerdict.False, eval.Observe(
            Sample(matchCount: 1, nodeId: 7, value: Num(42.6), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
    }

    // ===== changed：真实基线 + 固定 Id =====

    [Fact]
    public void changed首次唯一匹配建立真实基线且判未变化()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "changed", automationId: "cmdRead", property: "Text"));
        Assert.Equal(UiWaitSampleVerdict.False, eval.Observe(
            Sample(matchCount: 1, nodeId: 42, value: Str("命令:0"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
        Assert.Equal(42, eval.Baseline!.Value.NodeId);
        Assert.Equal("命令:0", eval.Baseline!.Value.Value.GetString());
    }

    [Fact]
    public void changed基线后按固定NodeId采样且忽略定位字段()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "changed", automationId: "cmdRead", property: "Text"));
        Assert.Null(eval.BuildRequest().NodeId);
        eval.Observe(Sample(matchCount: 1, nodeId: 42, value: Str("命令:0"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow);

        var next = eval.BuildRequest();
        Assert.Equal(42, next.NodeId);
        Assert.Null(next.AutomationId);
        Assert.Equal("Text", next.Property);
    }

    [Fact]
    public void changed同一节点值变化为True()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "changed", automationId: "cmdRead", property: "Text"));
        eval.Observe(Sample(matchCount: 1, nodeId: 42, value: Str("命令:0"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow);
        Assert.Equal(UiWaitSampleVerdict.True, eval.Observe(
            Sample(matchCount: 1, nodeId: 42, value: Str("命令:1"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
    }

    [Fact]
    public void changed同一节点值未变为确定否定()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "changed", automationId: "cmdRead", property: "Text"));
        eval.Observe(Sample(matchCount: 1, nodeId: 42, value: Str("命令:0"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow);
        Assert.Equal(UiWaitSampleVerdict.False, eval.Observe(
            Sample(matchCount: 1, nodeId: 42, value: Str("命令:0"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
    }

    [Fact]
    public void changed跟踪节点失效时永久Unknown且不冒用重建节点()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "changed", automationId: "cmdRead", property: "Text"));
        eval.Observe(Sample(matchCount: 1, nodeId: 42, value: Str("命令:0"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow);
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(
            Sample(matchCount: 0, reason: "跟踪节点已失效（可能被移除或重建）"), DateTime.UtcNow));
        Assert.Equal(UiWaitTerminal.Unknown, eval.PermanentTerminal);
        Assert.Contains("不冒用", eval.PermanentReason);
    }

    [Fact]
    public void changed基线前多匹配拒绝歧义()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "changed", automationId: "cmdRead", property: "Text"));
        Assert.Equal(UiWaitSampleVerdict.Unknown, eval.Observe(
            Sample(matchCount: 2, nodeId: 42, value: Str("命令:0"), valueState: AgentWaitSampleStates.Read), DateTime.UtcNow));
        Assert.Null(eval.Baseline);
    }

    [Fact]
    public void changed基线前完整零命中为确定否定()
    {
        var eval = new UiWaitEvaluator(Spec(condition: "changed", automationId: "cmdRead", property: "Text"));
        Assert.Equal(UiWaitSampleVerdict.False, eval.Observe(Sample(matchCount: 0), DateTime.UtcNow));
        Assert.Null(eval.Baseline);
    }

    // ===== 三值截止聚合 =====

    [Fact]
    public void 截止时末次确定否定为已知未满足()
    {
        var eval = new UiWaitEvaluator(Spec());
        eval.Observe(Sample(matchCount: 0), DateTime.UtcNow);
        var (terminal, _) = eval.ResolveDeadline();
        Assert.Equal(UiWaitTerminal.KnownNotSatisfied, terminal);
    }

    [Fact]
    public void 截止时末次不可判定为Unknown且不折算为已知未满足()
    {
        var eval = new UiWaitEvaluator(Spec());
        eval.Observe(Sample(matchCount: 0), DateTime.UtcNow);
        eval.ObserveInconclusive("目标被 CLR 调试器暂停", DateTime.UtcNow);
        var (terminal, _) = eval.ResolveDeadline();
        Assert.Equal(UiWaitTerminal.Unknown, terminal);
    }

    [Fact]
    public void 先不可判定后确定否定仍为已知未满足()
    {
        var eval = new UiWaitEvaluator(Spec());
        eval.ObserveInconclusive("采样暂时不可读", DateTime.UtcNow);
        eval.Observe(Sample(matchCount: 0), DateTime.UtcNow);
        var (terminal, _) = eval.ResolveDeadline();
        Assert.Equal(UiWaitTerminal.KnownNotSatisfied, terminal);
    }

    [Fact]
    public void 没有任何观察时截止为Unknown()
    {
        var (terminal, reason) = new UiWaitEvaluator(Spec()).ResolveDeadline();
        Assert.Equal(UiWaitTerminal.Unknown, terminal);
        Assert.Contains("观察", reason);
    }

    // ===== 受控轮询（IPC 边界假采样器） =====

    [Fact]
    public async Task 首次采样即满足时立即返回()
    {
        var calls = 0;
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(), CancellationToken.None,
            (request, timeout, ct) =>
            {
                calls++;
                return Task.FromResult(Sample(matchCount: 1, nodeId: 3));
            });

        Assert.Equal(UiWaitTerminal.Satisfied, outcome.Terminal);
        Assert.Equal(1, calls);
        Assert.Equal(1, outcome.ObservationCount);
        Assert.Contains("出现", outcome.Detail);
        Assert.NotNull(outcome.LastSampleUtc);
    }

    [Fact]
    public async Task 截止时仍确定未满足为已知未满足()
    {
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            (request, timeout, ct) => Task.FromResult(Sample(matchCount: 0)));

        Assert.Equal(UiWaitTerminal.KnownNotSatisfied, outcome.Terminal);
        Assert.True(outcome.ObservationCount >= 1, $"观察次数 {outcome.ObservationCount}");
        Assert.True(outcome.Elapsed >= TimeSpan.FromMilliseconds(800), $"耗时 {outcome.Elapsed}");
    }

    [Fact]
    public async Task 持续截断扫描截止为Unknown而不是已知未满足()
    {
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            (request, timeout, ct) => Task.FromResult(Sample(matchCount: 0, scanComplete: false, truncated: true)));

        Assert.Equal(UiWaitTerminal.Unknown, outcome.Terminal);
    }

    [Fact]
    public async Task 取消令牌立即返回取消()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var calls = 0;
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(), cts.Token,
            (request, timeout, ct) =>
            {
                calls++;
                return Task.FromResult(Sample());
            });

        Assert.Equal(UiWaitTerminal.Canceled, outcome.Terminal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task 存活进程连接失败不判目标失效而是按暂不可达轮询到截止()
    {
        var calls = 0;
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            (request, timeout, ct) =>
            {
                calls++;
                throw new AgentCallException(
                    "连接运行时 Agent 失败（pid=1，管道 sharpsight.agent.1）。应用可能已退出或 Agent 未启动。",
                    AgentOutcome.NotExecuted, stage: AgentCallStage.Connect);
            });

        // 连接失败只说明暂不可达：进程仍存活时不得断言目标失效，应继续轮询到截止。
        Assert.Equal(UiWaitTerminal.Unknown, outcome.Terminal);
        Assert.True(calls >= 2, $"采样次数 {calls}");
        Assert.Contains("暂时不可达", outcome.Detail);
        Assert.Contains("未执行", outcome.Detail);
    }

    [Fact]
    public async Task 握手实例与发现记录不一致判目标失效()
    {
        var calls = 0;
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            (request, timeout, ct) =>
            {
                calls++;
                throw new AgentCallException(
                    "运行时 Agent 握手返回的实例与发现记录不一致；未发送请求。",
                    AgentOutcome.NotExecuted, stage: AgentCallStage.Identity);
            });

        // 身份不一致是已证实的目标失效（发现记录已过期），不是暂时不可达。
        Assert.Equal(UiWaitTerminal.TargetGone, outcome.Terminal);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task 已开始未知的采样失败按结果未知轮询()
    {
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            (request, timeout, ct) => throw new AgentCallException(
                "等待结果超时；请求已开始发送/执行，结果未知（不会自动重试；请先查询实际状态）。",
                AgentOutcome.OutcomeUnknown, stage: AgentCallStage.Request));

        Assert.Equal(UiWaitTerminal.Unknown, outcome.Terminal);
        Assert.Contains("结果未知", outcome.LastObservation!.Detail);
    }

    [Fact]
    public async Task 目标进程已退出时判进程退出()
    {
        var pid = ExitedPid();
        var calls = 0;
        var outcome = await UiConditionWait.RunAsync(Instance(pid), Spec(timeout: 30), CancellationToken.None,
            (request, timeout, ct) =>
            {
                calls++;
                throw new AgentCallException(
                    "连接运行时 Agent 失败（pid=" + pid + "，管道 sharpsight.agent.x）。应用可能已退出或 Agent 未启动。",
                    AgentOutcome.NotExecuted);
            });

        Assert.Equal(UiWaitTerminal.ProcessExited, outcome.Terminal);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task 非连接类采样失败按暂时不可读轮询到截止为Unknown()
    {
        var calls = 0;
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            (request, timeout, ct) =>
            {
                calls++;
                throw new AgentCallException(
                    "运行时 Agent 在 2s 内未完成（pid=1，框架 Test）。请求未进入 Agent 连接，未执行（NotExecuted）。",
                    AgentOutcome.NotExecuted);
            });

        Assert.Equal(UiWaitTerminal.Unknown, outcome.Terminal);
        Assert.True(calls >= 2, $"采样次数 {calls}");
    }

    [Fact]
    public async Task 采样发生未预期异常判错误()
    {
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 30), CancellationToken.None,
            (request, timeout, ct) => throw new InvalidOperationException("boom"));

        Assert.Equal(UiWaitTerminal.Failed, outcome.Terminal);
        Assert.Contains("boom", outcome.Detail);
    }

    // ===== 绝对截止回归 =====

    [Theory]
    [InlineData(AgentOutcome.NotExecuted, true)]
    [InlineData(AgentOutcome.Expired, true)]
    [InlineData(AgentOutcome.OutcomeUnknown, false)]
    public async Task 截止时未执行的采样保留上一条证据(AgentOutcome status, bool confirmedNotSatisfied)
    {
        var calls = 0;
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            async (_, _, ct) =>
            {
                if (++calls == 1) return Sample(matchCount: 0);
                await Task.Delay(1050, ct);
                throw new AgentCallException("采样已到截止时间。", status);
            });

        Assert.Equal(confirmedNotSatisfied ? UiWaitTerminal.KnownNotSatisfied : UiWaitTerminal.Unknown, outcome.Terminal);
        Assert.Equal(0, outcome.LastSample?.MatchCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task 截止后到达的样本不参与条件判定(int matchCount)
    {
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            async (request, timeout, ct) =>
            {
                await Task.Delay(1300, ct);
                return Sample(matchCount: matchCount, nodeId: matchCount == 1 ? 3 : null);
            });

        Assert.Equal(UiWaitTerminal.Unknown, outcome.Terminal);
        Assert.Contains("截止后到达", outcome.Detail);
        Assert.Null(outcome.LastSample);
    }

    [Fact]
    public async Task 截止触发的采样中断按截止终态而不是错误或调用方取消()
    {
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            async (request, timeout, ct) =>
            {
                await Task.Delay(1300, CancellationToken.None);
                throw new OperationCanceledException("deadline");
            });

        Assert.Equal(UiWaitTerminal.Unknown, outcome.Terminal);
        Assert.NotNull(outcome.LastObservation);
        Assert.Null(outcome.LastObservation.MatchCount);
        Assert.Contains("观察", outcome.Detail);
        Assert.Null(outcome.LastSample);          // 完全没有真实样本：UI 显示「无有效样本」
        Assert.Null(outcome.LastSampleUtc);
    }

    // ===== 证据语义：未知轮次不覆盖末次真实样本 =====

    [Fact]
    public async Task 未知轮次不覆盖末次真实样本与时间()
    {
        var calls = 0;
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 1), CancellationToken.None,
            (request, timeout, ct) =>
            {
                calls++;
                if (calls == 1) return Task.FromResult(Sample(matchCount: 0));
                throw new AgentCallException(
                    "运行时 Agent 在 2s 内未完成（pid=1，框架 Test）。请求未进入 Agent 连接，未执行（NotExecuted）。",
                    AgentOutcome.NotExecuted);
            });

        // 终态仍由末次观察（未知轮次）决定。
        Assert.Equal(UiWaitTerminal.Unknown, outcome.Terminal);
        Assert.Contains("采样暂时不可读", outcome.LastObservation!.Detail);
        Assert.Null(outcome.LastObservation.MatchCount);   // 末次观察是未知轮次
        // 末次真实样本与其时间独立保留，不被未知轮次覆盖。
        Assert.NotNull(outcome.LastSample);
        Assert.Equal(0, outcome.LastSample!.MatchCount);
        Assert.Equal(outcome.LastSample.Utc, outcome.LastSampleUtc);
    }

    [Fact]
    public async Task 每次采样只用剩余预算且单调不增()
    {
        var budgets = new List<int>();
        var outcome = await UiConditionWait.RunAsync(Instance(Environment.ProcessId), Spec(timeout: 3), CancellationToken.None,
            (request, timeout, ct) =>
            {
                budgets.Add(timeout);
                return Task.FromResult(Sample(matchCount: 0));
            });

        Assert.Equal(UiWaitTerminal.KnownNotSatisfied, outcome.Terminal);
        Assert.True(budgets.Count >= 3, $"采样次数 {budgets.Count}");
        Assert.All(budgets, budget => Assert.InRange(budget, 1, 3));
        for (var i = 1; i < budgets.Count; i++)
            Assert.True(budgets[i] <= budgets[i - 1], $"预算应单调不增：{string.Join(",", budgets)}");
        Assert.True(budgets[^1] < budgets[0], $"末次预算应小于首次预算：{string.Join(",", budgets)}");
    }

    // ===== 辅助 =====

    private static UiWaitSpec Spec(
        string condition = "present", string automationId = "id1", string? name = null, string? text = null,
        string? type = null, string? property = null, JsonElement? value = null, int timeout = 5)
    {
        var (spec, error) = UiWaitSpec.Create(condition, automationId, name, text, type, property, value, timeout);
        Assert.True(spec is not null, error);
        return spec!;
    }

    private static AgentWaitSampleResult Sample(
        int matchCount = 0, bool scanComplete = true, int roots = 1,
        bool truncated = false, bool visitCapped = false,
        int? nodeId = null, JsonElement? value = null, string? valueState = null, string? reason = null)
        => new(scanComplete, roots, truncated, visitCapped, matchCount, nodeId, value, valueState, reason);

    private static JsonElement Bool(bool value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement Str(string value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement Num(double value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement JsonNull() => JsonSerializer.SerializeToElement<object?>(null);

    private static AgentInstance Instance(int pid)
    {
        DateTimeOffset started;
        try { started = new DateTimeOffset(Process.GetProcessById(pid).StartTime.ToUniversalTime(), TimeSpan.Zero); }
        catch (Exception) { started = DateTimeOffset.UtcNow; }
        return new AgentInstance
        {
            Schema = AgentProtocol.InstanceSchema,
            InstanceId = $"wait-test-{Guid.NewGuid():N}",
            Pid = pid,
            ProcessName = "UiWaitFixture",
            ProcessStartedUtc = started,
            PipeName = "none",
            Token = "test-token",
            Framework = "Test",
            FrameworkVersion = "1.0",
            AgentVersion = "1.0",
            Capabilities = ["find"],
        };
    }

    private static int ExitedPid()
    {
        var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        process.WaitForExit();
        return process.Id;
    }
}
