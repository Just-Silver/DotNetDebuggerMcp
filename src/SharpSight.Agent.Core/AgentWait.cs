using System.Text.Json;

namespace SharpSight.Agent.Core;

/// <summary>
/// UI 条件等待的单次采样目标：宿主按共用绝对截止时间受控轮询，每次 IPC 只做一次短采样。
/// Agent 内不设长等待——独立长等待会占住同连接 worker，阻塞同实例的其它请求。
/// </summary>
public interface IAgentWaitTarget
{
    /// <summary>
    /// 采样一次；服务端经 RunAsync → RunOnUiAsync 调度到框架 UI 线程，在单次操作内完成
    /// （采样期间 UI 不会自行变更；多根枚举没有跨根事务，完整性证据见结果字段）。
    /// 采样保持被动：不刷新布局（不 UpdateLayout）、不创建 AutomationPeer、
    /// 只懒读请求用到的定位字段与唯一匹配时的所选标量属性。
    /// </summary>
    AgentWaitSampleResult WaitSample(AgentWaitSampleRequest request);
}

/// <summary>
/// 单次采样请求。定位字段（AutomationId/Name/Text/Type）提供一个或多个时按字段精确身份
/// 「与」组合：全等匹配、不作子串或忽略大小写放宽（Type 与 find 的 TypeMatches 同口径，忽略大小写）。
/// <see cref="NodeId"/> 非空时改为按固定节点身份直查（changed 基线跟踪），忽略全部定位字段。
/// <see cref="Property"/> 为空只观察存在性；否则必须属于 <see cref="AgentWaitProperties.Allowed"/>。
/// </summary>
public sealed record AgentWaitSampleRequest(
    string? AutomationId,
    string? Name,
    string? Text,
    string? Type,
    int? NodeId,
    string? Property);

/// <summary>
/// 单次采样结果与完整性证据。
/// 采样在框架 UI 线程的单次操作内完成，期间 UI 不会自行变更；但多根枚举没有跨根事务，
/// 根集合只代表采样时刻所见，本记录不声称跨根原子快照。
/// <see cref="RootCount"/>/<see cref="Truncated"/>/<see cref="VisitCapped"/> 给出可核查的完整性分解：
/// 扫描模式下 <see cref="ScanComplete"/> = RootCount&gt;0 且未截断且未达访问上限；
/// NodeId 直查模式无树扫描，身份直查完成即为 true（RootCount=0）。
/// absent/唯一性判定只有 ScanComplete=true 才可信；正向命中（MatchCount≥1）不依赖扫描完整。
/// 截断时 MatchCount 只是下界。
/// <see cref="Value"/> 只在唯一匹配且属性读取成功（ValueState=Read）时给出，
/// 为真实 JSON 标量（true/false/number/string/null），不是字符串化值。
/// </summary>
public sealed record AgentWaitSampleResult(
    bool ScanComplete,
    int RootCount,
    bool Truncated,
    bool VisitCapped,
    int MatchCount,
    int? NodeId,
    JsonElement? Value,
    string? ValueState,
    string? Reason);

/// <summary><see cref="AgentWaitSampleResult.ValueState"/> 取值。</summary>
public static class AgentWaitSampleStates
{
    /// <summary>属性已按白名单类型化读取，Value 为真实 JSON 标量。</summary>
    public const string Read = "Read";

    /// <summary>属性不在等待采样白名单（版本不兼容或请求非法），未读取。</summary>
    public const string Unsupported = "Unsupported";

    /// <summary>匹配控件的类型没有该属性（如对 Button 读 Text），未读取。</summary>
    public const string Unavailable = "Unavailable";

    /// <summary>文本超出单次采样响应预算（<see cref="AgentWaitProperties.MaxTextChars"/>），未读取、不携带值。</summary>
    public const string TooLong = "TooLong";
}

/// <summary>
/// 等待采样允许的标量属性白名单：宿主预校验与框架读取共用的单一事实源。
/// 名称 → JSON 标量类型：IsEnabled/IsVisible=bool，IsChecked=bool|null（null=indeterminate），
/// Value=number，Text=string。
/// 框架侧只按内置类型识别后用 typed 访问器读取：不走 AutomationPeer、不按名称查 DependencyProperty、
/// 不反射、不调用 GetDiagnostic/effective provider；无法按类型证明确证的控件返回 Unavailable，
/// Text 超出响应预算返回 TooLong（不回传截断值）。
/// </summary>
public static class AgentWaitProperties
{
    public const string IsEnabled = "IsEnabled";
    public const string IsVisible = "IsVisible";
    public const string Text = "Text";
    public const string IsChecked = "IsChecked";
    public const string Value = "Value";

    public static readonly IReadOnlyList<string> Allowed = [IsEnabled, IsVisible, Text, IsChecked, Value];

    private static readonly HashSet<string> AllowedSet = new(Allowed, StringComparer.Ordinal);

    /// <summary>
    /// Text 标量的单次采样响应预算（字符）。截断值会把「相等」误判成「不等」，
    /// 所以超预算宁可回 TooLong 保持不可判定，也不返回截断文本。
    /// </summary>
    public const int MaxTextChars = 8192;

    public static bool IsAllowed(string? property) => property is not null && AllowedSet.Contains(property);

    /// <summary>Text 标量按响应预算归一：预算内原样 Read，超预算 TooLong 且不携带值。</summary>
    public static (string State, JsonElement? Value) TextScalar(string text)
        => text.Length > MaxTextChars
            ? (AgentWaitSampleStates.TooLong, null)
            : (AgentWaitSampleStates.Read, AgentJson.ToElement(text));
}

/// <summary>
/// 采样候选的身份字段：只含定位所需项，由框架按 <see cref="AgentWaitSampleRequest"/> 懒读填充
/// （未请求的字段保持 null，不触发对应读取）。
/// </summary>
public sealed record AgentWaitCandidate(
    string? AutomationId,
    string? Name,
    string? Text,
    string? Type,
    string? FullType);

/// <summary>
/// 等待采样的定位匹配（框架无关，WPF/Avalonia 共用同一口径）。
/// </summary>
public static class AgentWaitMatcher
{
    /// <summary>单次采样保留匹配节点的上限（与 find 的 Limit 上限同口径）；超出即截断并如实上报。</summary>
    public const int MatchPageLimit = 500;

    /// <summary>
    /// 精确身份复核：全部提供字段按「与」组合、全等比较
    ///（AutomationId/Text 为 ordinal 全等；Name 覆盖可访问名与 x:Name——框架的 NameOf 先取可访问名再回退 x:Name；
    /// Type 与 find 的 TypeMatches 同口径，忽略大小写）。
    /// </summary>
    public static bool Matches(AgentWaitCandidate candidate, AgentWaitSampleRequest request)
    {
        if (!string.IsNullOrEmpty(request.AutomationId)
            && !string.Equals(candidate.AutomationId, request.AutomationId, StringComparison.Ordinal))
            return false;
        if (!string.IsNullOrEmpty(request.Name)
            && !string.Equals(candidate.Name, request.Name, StringComparison.Ordinal))
            return false;
        if (!string.IsNullOrEmpty(request.Text)
            && !string.Equals(candidate.Text, request.Text, StringComparison.Ordinal))
            return false;
        if (!string.IsNullOrEmpty(request.Type) && !TypeMatches(candidate, request.Type))
            return false;
        return true;
    }

    private static bool TypeMatches(AgentWaitCandidate candidate, string type)
        => string.Equals(candidate.Type, type, StringComparison.OrdinalIgnoreCase)
           || string.Equals(candidate.FullType, type, StringComparison.OrdinalIgnoreCase)
           || (candidate.FullType is { Length: > 0 } full
               && string.Equals(full[(full.LastIndexOf('.') + 1)..], type, StringComparison.OrdinalIgnoreCase));
}
