using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

/// <summary>
/// UI 条件等待的单次采样：被动短采样——不刷新布局、不创建 AutomationPeer、不读未请求的字段；
/// 只按框架内置类型识别后用 typed 访问器读白名单标量，无法按类型证明确证的控件返回 Unavailable，
/// 密码输入返回文本原值（不按控件类型屏蔽）。
/// </summary>
public sealed partial class WpfAgentTarget
{
    public AgentWaitSampleResult WaitSample(AgentWaitSampleRequest request)
    {
        var property = string.IsNullOrWhiteSpace(request.Property) ? null : request.Property.Trim();
        if (property is not null && !AgentWaitProperties.IsAllowed(property))
            return new(false, 0, false, false, 0, null, null, AgentWaitSampleStates.Unsupported,
                $"属性 {property} 不在等待采样白名单。");

        if (request.NodeId is { } tracked)
        {
            DependencyObject? element;
            try { element = _registry.Get(tracked); }
            catch (AgentException) { element = null; }
            // 弱引用仍存活但已脱树的对象不得命中：复用命令路径已证实的 PresentationSource 附着判定。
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
    /// 有界扫全根：复用既有根与 VisualChildren，不 UpdateLayout、不 Describe（不探测 Peer/Bounds/命令/业务属性），
    /// 候选只懒读请求用到的定位字段。沿 Visual 树枚举，非 Visual 分支（ContentElement 等）按 VisualChildren
    /// 口径自然终止，与 find 的 Visual 口径同边界；提前停止留下的未扫分支一律经
    /// VisitCapped/Truncated/Reason 显式上报，不静默跳过。
    /// </summary>
    private AgentWaitSampleResult Scan(AgentWaitSampleRequest request, string? property)
    {
        var roots = Roots();
        var matchIds = new List<int>(Math.Min(AgentWaitMatcher.MatchPageLimit, 64));
        var matchCount = 0;
        var visited = 0;
        var visitCapped = false;

        foreach (var root in roots)
        {
            var stack = new Stack<DependencyObject>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                if (++visited > MaxVisitedNodes)
                {
                    visitCapped = true;
                    break;
                }

                var node = stack.Pop();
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
    private static AgentWaitCandidate IdentityOf(DependencyObject node, AgentWaitSampleRequest request) => new(
        request.AutomationId is { Length: > 0 } ? AutomationIdOf(node) : null,
        request.Name is { Length: > 0 } ? NameOf(node) : null,
        request.Text is { Length: > 0 } ? TextOf(node) : null,
        request.Type is { Length: > 0 } ? UiaTypeName(node) : null,
        request.Type is { Length: > 0 } ? FullTypeOf(node) : null);

    private static (string State, JsonElement? Value) ReadWaitScalar(DependencyObject element, string property)
    {
        switch (property)
        {
            case AgentWaitProperties.IsEnabled:
                return element is UIElement enabled
                    ? Read(AgentJson.ToElement(enabled.IsEnabled)) : Unavailable();
            case AgentWaitProperties.IsVisible:
                return element is UIElement visible
                    ? Read(AgentJson.ToElement(visible.IsVisible)) : Unavailable();
            case AgentWaitProperties.Text:
                return element switch
                {
                    PasswordBox box => AgentWaitProperties.TextScalar(box.Password ?? ""),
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
