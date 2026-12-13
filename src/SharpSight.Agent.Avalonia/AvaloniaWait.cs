using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

/// <summary>
/// UI 条件等待的单次采样：被动短采样——不刷新布局、不创建 AutomationPeer、不读未请求的字段；
/// 只按框架内置类型识别后用 typed 访问器读白名单标量，无法按类型证明确证的控件返回 Unavailable，
/// 密码输入返回文本原值（不按控件类型屏蔽）。
/// </summary>
public sealed partial class AvaloniaAgentTarget
{
    public AgentWaitSampleResult WaitSample(AgentWaitSampleRequest request)
    {
        var property = string.IsNullOrWhiteSpace(request.Property) ? null : request.Property.Trim();
        if (property is not null && !AgentWaitProperties.IsAllowed(property))
            return new(false, 0, false, false, 0, null, null, AgentWaitSampleStates.Unsupported,
                $"属性 {property} 不在等待采样白名单。");

        if (request.NodeId is { } tracked)
        {
            Visual? element;
            try { element = _registry.Get(tracked); }
            catch (AgentException) { element = null; }
            // 弱引用仍存活但已脱树的对象不得命中：复用命令路径已证实的 TopLevel/PlatformImpl 附着判定。
            if (element is null || CommandAttachmentRoot(element) is null)
                return new(true, 0, false, false, 0, null, null, null,
                    "跟踪节点已失效（控件可能已被移除或重建）；不冒用其它节点。");
            if (property is null)
                return new(true, 0, false, false, 1, tracked, null, null, null);
            var (state, value) = ReadWaitScalar(element, property);
            return new(true, 0, false, false, 1, tracked, value, state, null);
        }

        return Scan(request, property);
    }

    /// <summary>
    /// 在同一访问预算内扫描窗口并发现 Popup 根，避免为定位 Popup 预先遍历整棵树。
    /// </summary>
    private AgentWaitSampleResult Scan(AgentWaitSampleRequest request, string? property)
    {
        var roots = WindowRoots();
        var knownRoots = new HashSet<Visual>(roots, ReferenceEqualityComparer.Instance);
        var matchIds = new List<int>(Math.Min(AgentWaitMatcher.MatchPageLimit, 64));
        var matchCount = 0;
        var visited = 0;
        var visitCapped = false;

        for (var rootIndex = 0; rootIndex < roots.Count; rootIndex++)
        {
            var stack = new Stack<Visual>();
            stack.Push(roots[rootIndex]);
            while (stack.Count > 0)
            {
                if (++visited > MaxVisitedNodes)
                {
                    visitCapped = true;
                    break;
                }

                var node = stack.Pop();
                if (OpenPopupRoot(node) is { } popupRoot && knownRoots.Add(popupRoot))
                    roots.Add(popupRoot);
                if (AgentWaitMatcher.Matches(IdentityOf(node, request), request))
                {
                    matchCount++;
                    if (matchIds.Count < AgentWaitMatcher.MatchPageLimit)
                        matchIds.Add(_registry.IdOf(node));
                }

                var children = VisualChildren(node);
                for (var i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);
            }

            if (visitCapped) break;
        }

        var rootCount = roots.Count;
        var overPage = matchCount > matchIds.Count;
        var scanComplete = rootCount > 0 && !overPage && !visitCapped;
        string? reason = rootCount == 0
            ? "没有可枚举的可视根（窗口尚未创建或已全部关闭）。"
            : overPage
                ? $"匹配结果超过返回上限（{matchIds.Count} 条），扫描不完整。"
                : visitCapped
                    ? "访问节点数达到上限，扫描不完整。"
                    : null;

        JsonElement? scalar = null;
        string? valueState = null;
        if (property is not null && matchCount == 1)
        {
            try { (valueState, scalar) = ReadWaitScalar(_registry.Get(matchIds[0]), property); }
            catch (AgentException) { valueState = AgentWaitSampleStates.Unavailable; }
        }

        return new(scanComplete, rootCount, overPage, visitCapped && !overPage,
            matchCount, matchCount == 1 ? matchIds[0] : null,
            scalar, valueState, reason);
    }

    /// <summary>候选只带请求用到的身份字段：未请求的字段不读，避免高频业务 Getter。</summary>
    private static AgentWaitCandidate IdentityOf(Visual node, AgentWaitSampleRequest request) => new(
        request.AutomationId is { Length: > 0 } ? AutomationIdOf(node as StyledElement) : null,
        request.Name is { Length: > 0 } ? NameOf(node as StyledElement) : null,
        request.Text is { Length: > 0 } ? TextOf(node) : null,
        request.Type is { Length: > 0 } ? UiaTypeName(node) : null,
        request.Type is { Length: > 0 } ? FullTypeOf(node) : null);

    private static (string State, JsonElement? Value) ReadWaitScalar(Visual element, string property)
    {
        switch (property)
        {
            case AgentWaitProperties.IsEnabled:
                return element is InputElement input
                    ? Read(AgentJson.ToElement(input.IsEffectivelyEnabled)) : Unavailable();
            case AgentWaitProperties.IsVisible:
                return Read(AgentJson.ToElement(element.IsEffectivelyVisible));
            case AgentWaitProperties.Text:
                return element switch
                {
                    TextBox tb => AgentWaitProperties.TextScalar(tb.Text ?? ""),
                    TextBlock tb => AgentWaitProperties.TextScalar(tb.Text ?? ""),
                    _ => Unavailable(),
                };
            case AgentWaitProperties.IsChecked:
                return element switch
                {
                    ToggleButton tb => Read(AgentJson.ToElement(tb.IsChecked)),
                    _ => Unavailable(),
                };
            case AgentWaitProperties.Value:
                return element switch
                {
                    RangeBase rb when double.IsFinite(rb.Value) => Read(AgentJson.ToElement(rb.Value)),
                    RangeBase => Unavailable(),
                    _ => Unavailable(),
                };
            default:
                return (AgentWaitSampleStates.Unsupported, null);
        }
    }

    private static (string State, JsonElement? Value) Read(JsonElement value)
        => (AgentWaitSampleStates.Read, value);

    private static (string State, JsonElement? Value) Unavailable()
        => (AgentWaitSampleStates.Unavailable, null);
}
