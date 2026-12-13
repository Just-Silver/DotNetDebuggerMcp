using SharpSight.Agent.Core;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace DotNetDebuggerMcp.Services;

/// <summary>ui_wait 的等待条件。</summary>
internal enum UiWaitCondition
{
    /// <summary>等控件出现（正向命中不依赖扫描完整）。</summary>
    Present,
    /// <summary>等控件消失（仅完整扫描零命中可信）。</summary>
    Absent,
    /// <summary>唯一匹配控件的标量属性精确等于期望。</summary>
    Equals,
    /// <summary>同一节点（固定 Id）的标量属性相对真实基线发生变化。</summary>
    Changed,
}

/// <summary>单次观察的三值判定：True=条件成立；False=该次观察有完整证据不成立；Unknown=不可判定。</summary>
internal enum UiWaitSampleVerdict
{
    True,
    False,
    Unknown,
}

/// <summary>
/// ui_wait 终态：满足 / 已知未满足 / Unknown / 取消 / 目标失效 / 进程退出 / 错误。
/// 三值聚合规则：True 一经观察立即终局；截止时以末次观察的三值为准——
/// False→已知未满足，Unknown 或无观察→Unknown；Unknown 永不折算为 False，
/// 每次 False 都要求该次采样自身的完整证据（截断、异常、暂停只产生 Unknown）。
/// </summary>
internal enum UiWaitTerminal
{
    Satisfied,
    KnownNotSatisfied,
    Unknown,
    Canceled,
    TargetGone,
    ProcessExited,
    Failed,
}

/// <summary>归一化后的等待参数合同（由 <see cref="Create"/> 做全部前置校验）。</summary>
internal sealed record UiWaitSpec(
    UiWaitCondition Condition,
    string? AutomationId,
    string? Name,
    string? Text,
    string? Type,
    string? Property,
    JsonElement? Expected,
    int TimeoutSeconds)
{
    /// <summary>
    /// 校验并归一化工具入参；失败返回 (null, 中文原因)。
    /// value 为 equals 的期望标量，按 property 的固定标量类型校验为原生 JSON 标量：
    /// JsonElement? 的 null 表示「未传」，显式 JSON null 是合法值（IsChecked 的 indeterminate），
    /// 二者不再经字符串猜测类型。text 是定位值本身：保留首尾空白做全等匹配，空串如实拒绝。
    /// </summary>
    public static (UiWaitSpec? Spec, string Error) Create(
        string? condition, string? automationId, string? name, string? text, string? type,
        string? property, JsonElement? value, int timeoutSeconds)
    {
        var conditionText = (condition ?? "").Trim().ToLowerInvariant();
        UiWaitCondition? parsed = conditionText switch
        {
            "present" => UiWaitCondition.Present,
            "absent" => UiWaitCondition.Absent,
            "equals" => UiWaitCondition.Equals,
            "changed" => UiWaitCondition.Changed,
            _ => null,
        };
        if (parsed is null)
            return (null, $"condition 无效：{condition}（可选 present / absent / equals / changed）。");

        static string? Locator(string? field) => string.IsNullOrWhiteSpace(field) ? null : field.Trim();
        var id = Locator(automationId);
        var nodeName = Locator(name);
        // Text 是定位值本身：不修剪、不把空白丢弃，复盘全等匹配；只把「空串」与「未传」明确分开。
        var nodeText = text;
        var nodeType = Locator(type);
        if (nodeText is { Length: 0 })
            return (null, "text 不能为空字符串：空串与未传在匹配端不可区分；请提供非空文本或去掉 text。");
        if (id is null && nodeName is null && nodeText is null && nodeType is null)
            return (null, "至少提供一个定位字段（automationId / name / text / type）。");

        var prop = Locator(property);
        // JsonElement? 为 null 或 default(JsonElement)（Undefined）都视为未传；显式 JSON null 是已提供值。
        var hasValue = value is { } provided && provided.ValueKind != JsonValueKind.Undefined;
        var timeout = Math.Clamp(timeoutSeconds <= 0 ? 30 : timeoutSeconds, 1, 300);

        if (parsed is UiWaitCondition.Present or UiWaitCondition.Absent)
        {
            if (prop is not null)
                return (null, $"condition={conditionText} 与 property 冲突：{conditionText} 不读取属性；请改用 condition=equals/changed 或去掉 property。");
            if (hasValue)
                return (null, $"condition={conditionText} 与 value 冲突：value 仅用于 equals；请去掉 value 或改用 condition=equals。");
            return (new UiWaitSpec(parsed.Value, id, nodeName, nodeText, nodeType, null, null, timeout), "");
        }

        if (prop is null)
            return (null, $"condition={conditionText} 需要 property（IsEnabled / IsVisible / IsChecked / Text / Value）。");
        if (!AgentWaitProperties.IsAllowed(prop))
            return (null, $"property 无效：{prop}（可选 IsEnabled / IsVisible / IsChecked / Text / Value）。");

        if (parsed == UiWaitCondition.Changed)
        {
            if (hasValue)
                return (null, "condition=changed 不需要 value：基线自动取真实观测值；请去掉 value。");
            return (new UiWaitSpec(parsed.Value, id, nodeName, nodeText, nodeType, prop, null, timeout), "");
        }

        // equals：期望值必须是 property 对应类型的原生 JSON 标量（不再接受字符串化值）。
        if (!hasValue)
            return (null, $"condition=equals 需要 value：按 property 类型传原生 JSON 标量（当前 property={prop}）。");
        var raw = value!.Value;
        JsonElement expected;
        switch (prop)
        {
            case AgentWaitProperties.IsEnabled:
            case AgentWaitProperties.IsVisible:
                if (raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return (null, $"property={prop} 的 value 必须是 true 或 false（当前：{UiConditionWait.ScalarKindName(raw)}）。");
                expected = raw;
                break;
            case AgentWaitProperties.IsChecked:
                if (raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                    return (null, $"property=IsChecked 的 value 必须是 true / false / null（null=indeterminate；当前：{UiConditionWait.ScalarKindName(raw)}）。");
                expected = raw;
                break;
            case AgentWaitProperties.Value:
                if (raw.ValueKind != JsonValueKind.Number || !double.IsFinite(raw.GetDouble()))
                    return (null, $"property=Value 的 value 必须是有限数字（当前：{UiConditionWait.ScalarKindName(raw)}）。");
                expected = raw;
                break;
            default:
                if (raw.ValueKind != JsonValueKind.String)
                    return (null, $"property=Text 的 value 必须是字符串（当前：{UiConditionWait.ScalarKindName(raw)}）。");
                expected = raw;
                break;
        }

        return (new UiWaitSpec(parsed.Value, id, nodeName, nodeText, nodeType, prop, expected, timeout), "");
    }
}

/// <summary>一次观察的记录（成功采样或不可判定的替代记录），供终态输出「最后样本」。</summary>
internal sealed record UiWaitObservation(
    DateTime Utc,
    UiWaitSampleVerdict Verdict,
    string Detail,
    int? MatchCount,
    int? NodeId,
    JsonElement? Value,
    string? ValueState,
    bool? ScanComplete);

/// <summary>
/// 条件评估器：把逐次样本按三值逻辑推进，维护 changed 的真实基线（首次唯一匹配的真实值 + 固定节点 Id），
/// 并区分永久不可判定（跟踪节点失效、Agent 版本不支持属性）与可继续轮询的暂时不可读。
/// </summary>
internal sealed class UiWaitEvaluator
{
    private readonly UiWaitSpec _spec;
    private int? _baselineNodeId;
    private JsonElement? _baselineValue;
    private UiWaitSampleVerdict? _lastVerdict;
    private UiWaitObservation? _lastObservation;
    private UiWaitObservation? _lastSample;

    public UiWaitEvaluator(UiWaitSpec spec) => _spec = spec;

    public UiWaitSpec Spec => _spec;

    public int ObservationCount { get; private set; }

    /// <summary>末次观察：可能是未知轮次（暂停/采样失败，无真实样本），终态由它决定。</summary>
    public UiWaitObservation? LastObservation => _lastObservation;

    /// <summary>最后一次真实取得的 Agent 样本（仅成功采样轮写入；未知轮次不覆盖）。</summary>
    public UiWaitObservation? LastSample => _lastSample;

    public UiWaitSampleVerdict? LastVerdict => _lastVerdict;

    /// <summary>changed 基线（节点 Id + 真实观测值）；基线建立后为非 null。</summary>
    public (int NodeId, JsonElement Value)? Baseline =>
        _baselineNodeId is { } nodeId && _baselineValue is { } value ? (nodeId, value) : null;

    /// <summary>永久不可判定时的提前终态（Unknown）与原因；否则为 null。</summary>
    public UiWaitTerminal? PermanentTerminal { get; private set; }

    public string? PermanentReason { get; private set; }

    /// <summary>
    /// 下一次采样的请求：changed 建立基线后只发固定 NodeId（定位字段清空，单一身份直查），
    /// 否则用定位字段。
    /// </summary>
    public AgentWaitSampleRequest BuildRequest() => _baselineNodeId is { } nodeId
        ? new(null, null, null, null, nodeId, _spec.Property)
        : new(_spec.AutomationId, _spec.Name, _spec.Text, _spec.Type, null, _spec.Property);

    /// <summary>评估一次成功采样并记录观察，返回三值判定。</summary>
    public UiWaitSampleVerdict Observe(AgentWaitSampleResult result, DateTime receivedUtc)
    {
        if (result.ValueState == AgentWaitSampleStates.Unsupported)
            return MarkPermanent(
                "Agent 返回属性 Unsupported（版本不兼容），无法读取该标量。", result, receivedUtc);

        UiWaitSampleVerdict verdict;
        string? note;

        switch (_spec.Condition)
        {
            case UiWaitCondition.Present:
                verdict = result.MatchCount > 0 ? UiWaitSampleVerdict.True
                    : result.ScanComplete ? UiWaitSampleVerdict.False : UiWaitSampleVerdict.Unknown;
                note = verdict == UiWaitSampleVerdict.Unknown ? IncompleteReason(result) : null;
                break;

            case UiWaitCondition.Absent:
                verdict = result.MatchCount > 0 ? UiWaitSampleVerdict.False
                    : result.ScanComplete ? UiWaitSampleVerdict.True : UiWaitSampleVerdict.Unknown;
                note = verdict == UiWaitSampleVerdict.Unknown ? IncompleteReason(result) : null;
                break;

            case UiWaitCondition.Equals:
                (verdict, note) = EvaluateEquals(result);
                break;

            default: // Changed
                if (_baselineNodeId is not null)
                    (verdict, note) = EvaluateTrackedChange(result);
                else if (result.MatchCount == 0)
                {
                    verdict = result.ScanComplete ? UiWaitSampleVerdict.False : UiWaitSampleVerdict.Unknown;
                    note = verdict == UiWaitSampleVerdict.Unknown ? IncompleteReason(result) : null;
                }
                else
                    (verdict, note) = EstablishBaseline(result);
                break;
        }

        Record(verdict, result, receivedUtc, note);
        return verdict;
    }

    /// <summary>记录一次不可判定观察（调试器暂停、采样失败等没有样本的轮次）。</summary>
    public UiWaitSampleVerdict ObserveInconclusive(string reason, DateTime receivedUtc)
    {
        ObservationCount++;
        _lastVerdict = UiWaitSampleVerdict.Unknown;
        _lastObservation = new UiWaitObservation(receivedUtc, UiWaitSampleVerdict.Unknown,
            reason, null, null, null, null, null);
        return UiWaitSampleVerdict.Unknown;
    }

    /// <summary>截止时按三值聚合规则解析终态（已知未满足 / Unknown）。</summary>
    public (UiWaitTerminal Terminal, string Reason) ResolveDeadline()
    {
        if (_lastVerdict == UiWaitSampleVerdict.False)
            return (UiWaitTerminal.KnownNotSatisfied, "截止时间内末次观察为确定未满足。");
        if (_lastVerdict is null)
            return (UiWaitTerminal.Unknown, "截止前没有取得任何有效观察（目标持续暂停或采样持续失败）。");
        return (UiWaitTerminal.Unknown,
            $"截止时末次观察不可判定：{_lastObservation?.Detail ?? "无观察明细"}");
    }

    /// <summary>满足时的终态说明（按条件给出出现/消失/等于/已变化的证据文案）。</summary>
    public string SatisfiedDetail()
    {
        var last = _lastObservation;
        switch (_spec.Condition)
        {
            case UiWaitCondition.Present:
                return $"出现：匹配到 {last?.MatchCount ?? 0} 个控件（node={last?.NodeId?.ToString() ?? "未知"}）。";
            case UiWaitCondition.Absent:
                return "消失：本次完整扫描（全根、未截断）未匹配到目标控件。";
            case UiWaitCondition.Equals:
                return $"等于：{_spec.Property}={UiConditionWait.FormatScalar(last?.Value)}，与期望一致。";
            default:
                var baseline = Baseline;
                return $"已变化：同一节点 {last?.NodeId?.ToString() ?? "?"} 的 {_spec.Property} "
                    + $"由基线 {UiConditionWait.FormatScalar(baseline?.Value)} 变为 {UiConditionWait.FormatScalar(last?.Value)}。";
        }
    }

    /// <summary>
    /// 取已观测标量：JsonElement? 经真实 JSON 往返后，null 标量成为 nullable null
    ///（不再是 Null-kind JsonElement）；IsChecked 在 ValueState=Read 下可证明观测到的就是 null（indeterminate），
    /// 据此恢复；其它属性的 null 保持不可读语义（Unknown），暂不可读不因恢复而被判等。
    /// </summary>
    private JsonElement? ObservedValue(AgentWaitSampleResult result)
    {
        if (result.Value is { } value) return value;
        if (result.ValueState == AgentWaitSampleStates.Read
            && _spec.Property == AgentWaitProperties.IsChecked)
            return JsonSerializer.SerializeToElement<object?>(null);
        return null;
    }

    private (UiWaitSampleVerdict Verdict, string? Note) EvaluateEquals(AgentWaitSampleResult result)
    {
        if (result.MatchCount == 0)
            return result.ScanComplete
                ? (UiWaitSampleVerdict.False, null)
                : (UiWaitSampleVerdict.Unknown, IncompleteReason(result));
        if (result.MatchCount > 1)
            return (UiWaitSampleVerdict.Unknown, $"匹配到 {result.MatchCount} 个控件，存在歧义，不取第一个。");
        if (!result.ScanComplete)
            return (UiWaitSampleVerdict.Unknown, IncompleteReason(result) ?? "扫描不完整，无法确认唯一匹配。");
        if (result.ValueState != AgentWaitSampleStates.Read || ObservedValue(result) is not { } actual)
            return (UiWaitSampleVerdict.Unknown, $"属性暂不可读（{result.ValueState ?? "未返回值"}）。");

        var expected = _spec.Expected!.Value;
        if (!SameScalarDomain(_spec.Property!, expected, actual))
            return (UiWaitSampleVerdict.Unknown,
                $"标量类型不匹配（期望 {UiConditionWait.ScalarKindName(expected)}，实测 {UiConditionWait.ScalarKindName(actual)}），不判相等也不判否定。");
        return JsonElement.DeepEquals(actual, expected)
            ? (UiWaitSampleVerdict.True, null)
            : (UiWaitSampleVerdict.False, null);
    }

    /// <summary>
    /// 标量类型域判定（不是 ValueKind 相等）：bool 的 True/False 同域——true vs false 是同类型值比较，
    /// 判 False 而非 Unknown；IsChecked 的域含 null（indeterminate 是合法值）；其余属性域内单类型。
    /// </summary>
    private static bool SameScalarDomain(string property, JsonElement expected, JsonElement actual)
        => property switch
        {
            AgentWaitProperties.IsChecked => IsBoolLike(expected) && IsBoolLike(actual),
            AgentWaitProperties.IsEnabled or AgentWaitProperties.IsVisible => IsBool(expected) && IsBool(actual),
            AgentWaitProperties.Value =>
                expected.ValueKind == JsonValueKind.Number && actual.ValueKind == JsonValueKind.Number,
            _ => expected.ValueKind == JsonValueKind.String && actual.ValueKind == JsonValueKind.String,
        };

    private static bool IsBool(JsonElement element)
        => element.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool IsBoolLike(JsonElement element)
        => IsBool(element) || element.ValueKind == JsonValueKind.Null;

    private (UiWaitSampleVerdict Verdict, string? Note) EvaluateTrackedChange(AgentWaitSampleResult result)
    {
        if (result.MatchCount == 0)
            return MarkPermanentResult(
                "跟踪节点已失效（可能被移除或重建）；按约定不冒用重建后的节点，无法继续判定变化。");
        if (result.ValueState != AgentWaitSampleStates.Read || ObservedValue(result) is not { } current)
            return (UiWaitSampleVerdict.Unknown, $"属性暂不可读（{result.ValueState ?? "未返回值"}）。");
        return JsonElement.DeepEquals(current, _baselineValue!.Value)
            ? (UiWaitSampleVerdict.False, null)
            : (UiWaitSampleVerdict.True, null);
    }

    private (UiWaitSampleVerdict Verdict, string? Note) EstablishBaseline(AgentWaitSampleResult result)
    {
        if (result.MatchCount > 1)
            return (UiWaitSampleVerdict.Unknown, $"匹配到 {result.MatchCount} 个控件，存在歧义，不取第一个。");
        if (!result.ScanComplete)
            return (UiWaitSampleVerdict.Unknown, IncompleteReason(result) ?? "扫描不完整，无法确认唯一匹配。");
        if (result.ValueState != AgentWaitSampleStates.Read || ObservedValue(result) is not { } baseline
            || result.NodeId is not { } nodeId)
            return (UiWaitSampleVerdict.Unknown, $"属性暂不可读（{result.ValueState ?? "未返回值"}）。");

        _baselineNodeId = nodeId;
        _baselineValue = baseline;
        return (UiWaitSampleVerdict.False,
            $"已建立基线：节点 {nodeId} {_spec.Property}={UiConditionWait.FormatScalar(baseline)}。");
    }

    /// <summary>
    /// 永久不可判定（跟踪节点失效/属性版本不兼容）：记观察并置提前终态。
    /// 单独返回以便在 switch 中直接短路，不与可轮询的 Unknown 混淆。
    /// </summary>
    private UiWaitSampleVerdict MarkPermanent(string reason, AgentWaitSampleResult result, DateTime receivedUtc)
    {
        Record(UiWaitSampleVerdict.Unknown, result, receivedUtc, reason);
        PermanentTerminal = UiWaitTerminal.Unknown;
        PermanentReason = reason;
        return UiWaitSampleVerdict.Unknown;
    }

    private (UiWaitSampleVerdict Verdict, string? Note) MarkPermanentResult(string reason)
    {
        PermanentTerminal = UiWaitTerminal.Unknown;
        PermanentReason = reason;
        return (UiWaitSampleVerdict.Unknown, reason);
    }

    private static string IncompleteReason(AgentWaitSampleResult result)
        => result.Reason ?? (result.RootCount == 0
            ? "没有可枚举的可视根。"
            : "扫描不完整（截断或访问上限），不可判定。");

    private void Record(UiWaitSampleVerdict verdict, AgentWaitSampleResult result, DateTime utc, string? note)
    {
        ObservationCount++;
        _lastVerdict = verdict;
        var scan = result.ScanComplete
            ? result.RootCount > 0 ? $"完整（{result.RootCount} 根）" : "直查（固定节点身份）"
            : $"不完整（{result.Reason ?? "未说明"}）";
        var observed = ObservedValue(result);
        var scalar = result.ValueState is { } state
            ? $" {_spec.Property}={(state == AgentWaitSampleStates.Read && observed is { } value
                ? UiConditionWait.FormatScalar(value) : state)}"
            : "";
        var detail = $"匹配={result.MatchCount}"
            + (result.NodeId is { } nodeId ? $" 节点={nodeId}" : "")
            + $" 扫描={scan}{scalar}"
            + (note is null ? "" : $"（{note}）");
        _lastObservation = new UiWaitObservation(utc, verdict, detail,
            result.MatchCount, result.NodeId, observed, result.ValueState, result.ScanComplete);
        // 只有成功采样轮走到这里：真实样本与时间单独保留，未知轮次（ObserveInconclusive）不覆盖。
        _lastSample = _lastObservation;
    }
}

/// <summary>ui_wait 的宿主侧受控轮询：共用绝对截止时间，逐次采样只用剩余预算；Agent 内无长等待。</summary>
internal static class UiConditionWait
{
    /// <summary>单次短采样（默认走 wait-sample IPC；测试在 IPC 边界注入假件）。</summary>
    internal delegate Task<AgentWaitSampleResult> Sampler(
        AgentWaitSampleRequest request, int timeoutSeconds, CancellationToken cancellationToken);

    internal sealed record UiWaitOutcome(
        UiWaitTerminal Terminal,
        string Detail,
        int ObservationCount,
        TimeSpan Elapsed,
        DateTime? LastSampleUtc,
        UiWaitObservation? LastObservation,
        UiWaitObservation? LastSample,
        (int NodeId, JsonElement Value)? Baseline,
        string? Property);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    internal static Task<UiWaitOutcome> RunAsync(AgentInstance agent, UiWaitSpec spec, CancellationToken cancellationToken)
        => RunAsync(agent, spec, cancellationToken, null);

    /// <summary>可注入采样器的入口（测试用；生产入口不传 sampler）。</summary>
    internal static async Task<UiWaitOutcome> RunAsync(
        AgentInstance agent, UiWaitSpec spec, CancellationToken cancellationToken, Sampler? sampler)
    {
        var started = DateTime.UtcNow;
        var deadline = started.AddSeconds(spec.TimeoutSeconds);
        var evaluator = new UiWaitEvaluator(spec);

        var recordHistory = sampler is null;
        AgentWaitSampleResult? firstSample = null;
        AgentWaitSampleResult? lastSample = null;
        DateTime firstSampleUtc = default;
        DateTime lastSampleUtc = default;
        var sampled = 0;

        // 共用绝对截止直接写进 wire，轮询结束仅保留首末原始样本。
        sampler ??= (request, _, token) =>
            AgentClient.InvokeUntilAsync<AgentWaitSampleResult>(
                agent, AgentProtocol.MethodWaitSample, request, deadline, token);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;

                if (AgentUi.DebuggerPausedReason(agent) is not null)
                {
                    // 暂停不是消失、也不是失败：跳过 IPC 记不可判定，等待恢复后继续采样。
                    evaluator.ObserveInconclusive("目标被 CLR 调试器暂停，本轮未采样（等待恢复）。", DateTime.UtcNow);
                }
                else
                {
                    // 逐次剩余预算：每次采样只拿到距共用绝对截止的剩余时间。
                    var budget = Math.Clamp((int)Math.Ceiling(remaining.TotalSeconds), 1, 300);
                    try
                    {
                        var result = await sampler(evaluator.BuildRequest(), budget, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        var receivedUtc = DateTime.UtcNow;
                        if (receivedUtc >= deadline)
                        {
                            evaluator.ObserveInconclusive("样本在截止后到达，未用于判定。", receivedUtc);
                            break;
                        }
                        if (sampled++ == 0)
                        {
                            firstSample = result;
                            firstSampleUtc = receivedUtc;
                        }
                        lastSample = result;
                        lastSampleUtc = receivedUtc;
                        var verdict = evaluator.Observe(result, receivedUtc);
                        if (verdict == UiWaitSampleVerdict.True)
                            return Finish(evaluator, UiWaitTerminal.Satisfied, evaluator.SatisfiedDetail(), started);
                        if (evaluator.PermanentTerminal is { } permanent)
                            return Finish(evaluator, permanent,
                                evaluator.PermanentReason ?? "条件永久不可判定。", started);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return Finish(evaluator, UiWaitTerminal.Canceled, "等待已被调用方取消。", started);
                    }
                    catch (OperationCanceledException)
                    {
                        var interruptedUtc = DateTime.UtcNow;
                        evaluator.ObserveInconclusive("采样被中断，未取得真实样本。", interruptedUtc);
                        if (interruptedUtc >= deadline) break;
                    }
                    catch (AgentCallException ex) when (cancellationToken.IsCancellationRequested || ex.Outcome == AgentOutcome.Canceled)
                    {
                        return Finish(evaluator, UiWaitTerminal.Canceled, "等待已被取消。", started);
                    }
                    catch (AgentCallException ex)
                    {
                        // 发现记录与目标实际身份不一致：已证实的目标失效，不再等待。
                        if (ex.Stage == AgentCallStage.Identity)
                            return Finish(evaluator, UiWaitTerminal.TargetGone,
                                $"发现记录已失效（握手实例与发现记录不一致）：{ex.Message}", started);
                        if (!IsProcessAlive(agent))
                            return Finish(evaluator, UiWaitTerminal.ProcessExited,
                                $"目标进程已退出（pid={agent.Pid}）：{ex.Message}", started);
                        var failedUtc = DateTime.UtcNow;
                        if (failedUtc >= deadline && ex.Outcome is AgentOutcome.NotExecuted or AgentOutcome.Expired)
                            break;
                        // 连接/握手失败=暂不可达（未执行）；请求已发送后失败=已开始未知；都不折算成目标失效，继续轮询。
                        evaluator.ObserveInconclusive(InconclusiveReason(ex), failedUtc);
                        if (failedUtc >= deadline) break;
                    }
                    catch (Exception ex)
                    {
                        return Finish(evaluator, UiWaitTerminal.Failed,
                            $"采样发生错误：{ex.GetType().Name}: {ex.Message}", started);
                    }
                }

                var untilDeadline = deadline - DateTime.UtcNow;
                if (untilDeadline <= TimeSpan.Zero) break;
                if (untilDeadline <= PollInterval)
                {
                    await Task.Delay(untilDeadline, cancellationToken);
                    break;
                }
                await Task.Delay(PollInterval, cancellationToken);
            }

            var (terminal, reason) = evaluator.ResolveDeadline();
            return Finish(evaluator, terminal, reason, started);
        }
        catch (OperationCanceledException)
        {
            return Finish(evaluator, UiWaitTerminal.Canceled, "等待已被调用方取消。", started);
        }
        finally
        {
            if (recordHistory && firstSample is not null)
                RuntimeHistory.RuntimeEvidence.RecordWait(agent, spec.Property,
                    new { SampleCount = sampled, First = new { AtUtc = firstSampleUtc, Sample = firstSample },
                        Last = sampled > 1 ? new { AtUtc = lastSampleUtc, Sample = lastSample } : null });
        }
    }

    private static UiWaitOutcome Finish(
        UiWaitEvaluator evaluator, UiWaitTerminal terminal, string detail, DateTime started)
    {
        // LastSampleUtc/LastSample 只认真实取得的 Agent 样本；末次观察可能是未知轮次，单独保留。
        return new UiWaitOutcome(terminal, detail, evaluator.ObservationCount,
            DateTime.UtcNow - started, evaluator.LastSample?.Utc,
            evaluator.LastObservation, evaluator.LastSample,
            evaluator.Baseline, evaluator.Spec.Property);
    }

    /// <summary>
    /// 进程存活按 pid + 启动时间代次校验（与 AgentUi 同口径）：PID 复用不会被误判为存活。
    /// </summary>
    private static bool IsProcessAlive(AgentInstance instance)
    {
        try
        {
            using var process = Process.GetProcessById(instance.Pid);
            return !process.HasExited
                   && Math.Abs((new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero)
                                - instance.ProcessStartedUtc).TotalSeconds) < 2;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// 失败阶段的类型化分类（不再匹配中文异常文本）：
    /// Connect/Handshake=暂不可达（请求未执行，进程仍存活）；其它=结果未知或暂时不可读。
    /// </summary>
    private static string InconclusiveReason(AgentCallException ex) => ex.Stage switch
    {
        AgentCallStage.Connect or AgentCallStage.Handshake =>
            $"采样暂时不可达（连接/握手未建立，请求未执行；目标进程仍存活，继续等待）：{ex.Message}",
        _ when ex.Outcome == AgentOutcome.OutcomeUnknown =>
            $"采样结果未知（请求已开始发送/执行，不会自动重试；请先查询实际状态）：{ex.Message}",
        _ => $"采样暂时不可读（未取得样本）：{ex.Message}",
    };

    /// <summary>JSON 标量类型名（用于类型冲突与合同错误文案）。</summary>
    internal static string ScalarKindName(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => "bool",
        JsonValueKind.Number => "number",
        JsonValueKind.String => "string",
        JsonValueKind.Null => "null",
        _ => element.ValueKind.ToString(),
    };

    /// <summary>
    /// 标量展示：原样返回观测到的 JSON 标量（Phase 08 移除调试数据通用脱敏）；
    /// JsonElement? 的 null=没有观测值，JSON null=已观测到 null 标量，未知类型单独标注。
    /// </summary>
    internal static string FormatScalar(JsonElement? value) => value switch
    {
        null => "（无）",
        { ValueKind: JsonValueKind.True } => "True",
        { ValueKind: JsonValueKind.False } => "False",
        { ValueKind: JsonValueKind.Number } v => v.GetDouble().ToString(CultureInfo.InvariantCulture),
        { ValueKind: JsonValueKind.String } v => $"「{v.GetString()}」",
        { ValueKind: JsonValueKind.Null } => "（null）",
        _ => "（未知标量）",
    };
}
