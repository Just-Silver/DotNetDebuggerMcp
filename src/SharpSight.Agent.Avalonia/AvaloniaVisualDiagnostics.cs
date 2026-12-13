using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Diagnostics;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.VisualTree;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

public sealed partial class AvaloniaAgentTarget
{
    private const int MaxStyleRules = 128;
    private const int MaxStyleNesting = 4;
    private const int MaxStyleHostDepth = 16;
    private const int MaxTemplateChildren = 64;
    private const int MaxResourceDeclarations = 64;
    private const int MaxResourceAncestors = 8;
    private const int MaxMergedDictionaries = 32;
    private const int MaxThemeDictionaries = 16;
    private const int MaxKeysPerDictionary = 512;
    private static readonly bool FrameworkNameHasFixedDispatch =
        typeof(StyledElement).GetProperty(nameof(StyledElement.Name))?.GetMethod is { } nameGetter &&
        (!nameGetter.IsVirtual || nameGetter.IsFinal);

    // ===== 布局 =====

    public AgentVisualLayoutResult InspectVisualLayout(AgentVisualLayoutRequest request)
    {
        var target = AttachedVisual(request.NodeId);
        var topLevel = TopLevel.GetTopLevel(target)!;

        var limitations = new List<string>
        {
            "坐标与尺寸均为 DIP（未乘 RenderScaling）：ParentBounds 为父级本地 Bounds；" +
            "ParentLayoutSlot 为 LayoutInformation.GetPreviousArrangeBounds（目标上次 Arrange 传入区域，父坐标系）。",
            "只读取当前布局状态：未调用 UpdateLayout/Measure/Arrange，不触发布局。",
            "尺寸数值仅报告有限值，Auto 和无上限由对应状态字段表示。",
            "Avalonia 无 Visibility 枚举，Visibility 恒为 null；EffectiveVisibility 来自 IsEffectivelyVisible。",
        };

        var parent = ParentOf(target);
        var layout = target as Layoutable;
        if (layout is null)
            limitations.Add("目标非 Layoutable：测量/安排有效性、DesiredSize 与尺寸约束不可得。");

        var slot = layout is null ? null : LayoutInformation.GetPreviousArrangeBounds(layout);
        if (slot is null)
            limitations.Add("ParentLayoutSlot 为空：目标非 Layoutable 或尚无上一次 Arrange 记录。");
        if (parent is null)
            limitations.Add("目标为根级（TopLevel 本身），无父级 Bounds 与 Grid 轨道。");

        AgentRect? parentBounds = null;
        string? parentBoundsMeaning = null;
        if (parent is not null)
        {
            parentBounds = new AgentRect(0, 0, parent.Bounds.Width, parent.Bounds.Height);
            parentBoundsMeaning = "父级本地 Bounds（DIP，未乘 RenderScaling）；不含其相对 TopLevel 的位置";
        }

        AgentVisualGrid? parentGrid = null;
        if (parent is Grid)
            limitations.Add("父 Grid 的行列集合公开读取会懒初始化；被动查询不访问这些集合，轨道数据不可观察。");

        double? Metric(StyledProperty<double> property) => layout?.GetDiagnostic(property).Value as double?;
        var width = Metric(Layoutable.WidthProperty);
        var height = Metric(Layoutable.HeightProperty);
        var minWidth = Metric(Layoutable.MinWidthProperty);
        var minHeight = Metric(Layoutable.MinHeightProperty);
        var maxWidth = Metric(Layoutable.MaxWidthProperty);
        var maxHeight = Metric(Layoutable.MaxHeightProperty);
        var marginValue = layout is null ? null : layout.GetDiagnostic(Layoutable.MarginProperty).Value as Thickness?;
        var margin = marginValue is { } thickness
            ? new AgentVisualThickness(thickness.Left, thickness.Top, thickness.Right, thickness.Bottom) : null;
        var alignment = layout is null ? null : layout.GetDiagnostic(Layoutable.HorizontalAlignmentProperty).Value as HorizontalAlignment?;
        var verticalAlignment = layout is null ? null : layout.GetDiagnostic(Layoutable.VerticalAlignmentProperty).Value as VerticalAlignment?;
        var clipToBounds = target.GetDiagnostic(Visual.ClipToBoundsProperty).Value as bool?;
        var hasClip = target.GetDiagnostic(Visual.ClipProperty).Value is Geometry;
        var hasTransform = target.GetDiagnostic(Visual.RenderTransformProperty).Value is not null;
        bool? effectiveVisibility = null;
        if (CanInvokeFrameworkGetter(target, "IsEffectivelyVisible"))
            effectiveVisibility = target.IsEffectivelyVisible;
        else
            limitations.Add("目标类型重实现 IsEffectivelyVisible，未调用应用 Getter；EffectiveVisibility 为 Unknown。");
        if (parent is Grid)
            parentGrid = new AgentVisualGrid(GridIndex(Grid.RowProperty), GridIndex(Grid.ColumnProperty),
                GridIndex(Grid.RowSpanProperty), GridIndex(Grid.ColumnSpanProperty), null, null, false);

        int? GridIndex(AvaloniaProperty property) => target.GetDiagnostic(property).Value as int?;

        return new AgentVisualLayoutResult(
            Target: NodeOf(target, request.NodeId),
            Parent: parent is null ? null : NodeOf(parent, _registry.IdOf(parent)),
            Root: NodeOf(topLevel, _registry.IdOf(topLevel)),
            MeasureValid: layout?.IsMeasureValid,
            ArrangeValid: layout?.IsArrangeValid,
            DesiredSize: layout is null ? null : new AgentVisualSize(layout.DesiredSize.Width, layout.DesiredSize.Height),
            ActualSize: new AgentVisualSize(target.Bounds.Width, target.Bounds.Height),
            ParentBounds: parentBounds,
            ParentBoundsMeaning: parentBoundsMeaning,
            ParentLayoutSlot: slot is { } rect ? new AgentRect(rect.X, rect.Y, rect.Width, rect.Height) : null,
            Width: Finite(width),
            Height: Finite(height),
            MinWidth: Finite(minWidth),
            MinHeight: Finite(minHeight),
            MaxWidth: Finite(maxWidth),
            MaxHeight: Finite(maxHeight),
            Margin: margin,
            Padding: PaddingOf(target),
            HorizontalAlignment: alignment is { } h ? AlignmentName(h) : null,
            VerticalAlignment: verticalAlignment is { } v ? AlignmentName(v) : null,
            Visibility: null,
            EffectiveVisibility: effectiveVisibility,
            ClipToBounds: clipToBounds,
            HasClip: hasClip,
            HasTransform: hasTransform,
            ParentGrid: parentGrid,
            Limitations: limitations,
            WidthIsAuto: width is { } w ? double.IsNaN(w) : null,
            HeightIsAuto: height is { } hValue ? double.IsNaN(hValue) : null,
            MaxWidthIsUnbounded: maxWidth is { } mw ? double.IsPositiveInfinity(mw) : null,
            MaxHeightIsUnbounded: maxHeight is { } mh ? double.IsPositiveInfinity(mh) : null);
    }

    private static double? Finite(double? value) => value is { } number && double.IsFinite(number) ? number : null;

    private static string? AlignmentName(HorizontalAlignment alignment) => alignment switch
    {
        HorizontalAlignment.Left => "Left",
        HorizontalAlignment.Center => "Center",
        HorizontalAlignment.Right => "Right",
        HorizontalAlignment.Stretch => "Stretch",
        _ => alignment.ToString(),
    };

    private static string? AlignmentName(VerticalAlignment alignment) => alignment switch
    {
        VerticalAlignment.Top => "Top",
        VerticalAlignment.Center => "Center",
        VerticalAlignment.Bottom => "Bottom",
        VerticalAlignment.Stretch => "Stretch",
        _ => alignment.ToString(),
    };

    private static AgentVisualThickness? PaddingOf(Visual visual)
    {
        var property = visual switch
        {
            TemplatedControl => TemplatedControl.PaddingProperty,
            Decorator => Decorator.PaddingProperty,
            _ => null,
        };
        return property is not null && visual.GetDiagnostic(property).Value is Thickness padding
            ? new(padding.Left, padding.Top, padding.Right, padding.Bottom) : null;
    }

    // ===== 属性来源 =====

    public AgentVisualPropertyResult InspectVisualProperty(AgentVisualPropertyRequest request)
    {
        var element = AttachedVisual(request.NodeId);
        if (request.Property.Contains('.', StringComparison.Ordinal))
            throw new AgentOperationException(AgentOutcome.Rejected, "请提供单个注册属性名。");

        // GetRegistered 会强制运行类型初始化器，因此从框架基类开始枚举。
        var owner = element.GetType();
        while (owner is not null && !IsFrameworkType(owner)) owner = owner.BaseType;
        var property = owner is null ? null : AvaloniaPropertyRegistry.Instance.FindRegistered(owner, request.Property);
        if (property is null)
            throw new AgentOperationException(AgentOutcome.Unsupported, "未找到可被动查询的框架属性。自定义属性及附着属性未扫描。");
        // DirectProperty 的 GetDiagnostic 固定走 GetValue（路由到注册的自定义 getter，可能执行业务代码）。
        if (property.IsDirect)
            throw new AgentOperationException(AgentOutcome.Unsupported,
                "DirectProperty 的诊断会路由到属性自定义 getter（可能执行业务代码），本工具不读取；" +
                "请改用 ui_get 或 ui_binding_inspect。");

        var diagnostic = element.GetDiagnostic(property);

        var limitations = new List<string>
        {
            "未查询绑定表达式：GetBindingExpressionBase 的 GetExpression 路径会遍历活动 ValueFrame 并可能" +
            "触发 StyleInstance.GetIsActive 订阅，BindingPresence 与 IsExpression 保持 Unknown；" +
            "绑定关联请用 ui_binding_inspect 显式检查。",
            "IsCoerced 无公开证据，保持 Unknown。",
        };

        return new AgentVisualPropertyResult(
            Target: NodeOf(element, request.NodeId),
            Property: request.Property,
            Effective: CaptureValue(request.Property, diagnostic.Value),
            Priority: diagnostic.Priority == BindingPriority.Unset ? "Default" : diagnostic.Priority.ToString(),
            BindingPresence: "Unknown",
            IsExpression: null,
            IsAnimated: diagnostic.Priority == BindingPriority.Animation,
            IsCoerced: null,
            IsCurrent: diagnostic.IsOverriddenCurrentValue,
            Limitations: limitations);
    }

    // ===== 外观 =====

    public AgentVisualAppearanceResult InspectVisualAppearance(AgentVisualAppearanceRequest request)
    {
        var element = AttachedVisual(request.NodeId);
        var node = NodeOf(element, request.NodeId);
        var limitations = new List<string>();
        return request.Kind switch
        {
            AgentAppearanceKind.Style => BuildStyleResult(element, request, node, limitations),
            AgentAppearanceKind.Template => BuildTemplateResult(element, request.Filter, node, limitations),
            AgentAppearanceKind.Theme => BuildThemeResult(element, node, limitations),
            _ => throw new AgentOperationException(AgentOutcome.Rejected, "kind 必须为 Style、Template 或 Theme。"),
        };
    }

    private AgentVisualAppearanceResult BuildStyleResult(
        Visual element, AgentVisualAppearanceRequest request, AgentVisualNode node, List<string> limitations)
    {
        var rules = new List<AgentVisualStyleRule>();
        var gaps = new HashSet<string>();

        limitations.Add("仅报告作用域和 Setter 属性名。选择器文本可能格式化应用对象，未读取。读取规则结构可能初始化空 Setter 集合。");
        limitations.Add("范围包括本地样式宿主、样式祖先和目标当前显式 ControlTheme 的直接 Setter。未匹配选择器、主题继承或隐式主题。");
        var remaining = MaxStyleRules;

        CollectStyleRules(element, "Element", request.Filter, rules, gaps, ref remaining);

        var current = StyledParentOf(element, gaps);
        for (var depth = 0; current is not null && depth < MaxStyleHostDepth && remaining > 0; depth++)
        {
            var scope = current is Application ? "Application" : "Ancestor";
            CollectStyleRules(current, scope, request.Filter, rules, gaps, ref remaining);
            current = StyledParentOf(current, gaps);
        }

        if (element.GetDiagnostic(StyledElement.ThemeProperty).Value is ControlTheme theme)
        {
            if (remaining == 0) gaps.Add("样式达到 128 项上限。");
            else if (theme.GetType() != typeof(ControlTheme))
                gaps.Add($"控件主题 {theme.GetType().FullName} 由应用实现，未展开。");
            else AddStyleDeclaration(theme, "Element", request.Filter, rules, gaps);
        }

        if (current is not null)
            gaps.Add(remaining == 0 ? "样式达到 128 项上限。" : "样式祖先作用域达到 16 层上限。");
        return new AgentVisualAppearanceResult(node, AgentAppearanceKind.Style,
            new AgentVisualStyleInfo(rules, new(gaps.ToArray())), null, null, limitations);
    }

    /// <summary>
    /// 收集一个样式宿主的声明规则。宿主接口成员（IsStylesInitialized）经接口映射比对后才调用，
    /// 避免应用派生类重实现接口执行业务代码；样式集合未初始化时按无声明处理（不触发懒创建）。
    /// </summary>
    private static void CollectStyleRules(IStyleHost host, string scope, string? filter,
        List<AgentVisualStyleRule> rules, HashSet<string> gaps, ref int remaining)
    {
        if (!CanInvokeInterface(host, typeof(IStyleHost), "IsStylesInitialized"))
        {
            gaps.Add($"样式宿主 {host.GetType().FullName} 的 IsStylesInitialized 由应用代码实现，该层声明未收集。");
            return;
        }
        if (!host.IsStylesInitialized) return;

        var styles = host switch
        {
            StyledElement styled when CanInvokeFrameworkGetter(styled, "Styles") => styled.Styles,
            Application application when CanInvokeFrameworkGetter(application, "Styles") => application.Styles,
            _ => null,
        };
        if (styles is null)
        {
            gaps.Add($"样式宿主 {host.GetType().FullName} 的 Styles 不可观察，该层声明未收集。");
            return;
        }
        if (styles.GetType() != typeof(Styles))
        {
            gaps.Add($"样式宿主 {host.GetType().FullName} 的样式集合由应用实现，该层声明未收集。");
            return;
        }
        AppendStyleItems(((IStyle)styles).Children, scope, 0, filter, rules, gaps, ref remaining);
    }

    private static void AppendStyleItems(IReadOnlyList<IStyle> items, string scope, int depth, string? filter,
        List<AgentVisualStyleRule> rules, HashSet<string> gaps, ref int remaining)
    {
        if (depth >= MaxStyleNesting && items.Count > 0) { gaps.Add("样式嵌套达到 4 层上限。"); return; }
        for (var i = 0; i < items.Count; i++)
        {
            if (remaining == 0) { gaps.Add("样式达到 128 项上限。"); return; }
            remaining--;
            var item = items[i];
            if (item.GetType() == typeof(Style))
                AddStyleDeclaration((Style)item, scope, filter, rules, gaps);
            else if (item.GetType() != typeof(Styles) && item.GetType() != typeof(StyleInclude))
            {
                gaps.Add($"{scope} 样式 {item.GetType().FullName} 不是标准样式节点，未展开。");
                continue;
            }
            var children = item.Children;
            if (item.GetType() == typeof(StyleInclude) && children.Count == 0)
                gaps.Add($"{scope} 的 StyleInclude 未公开子样式，加载状态未知。");
            AppendStyleItems(children, scope, depth + 1, filter, rules, gaps, ref remaining);
        }
    }

    private static void AddStyleDeclaration(StyleBase style, string scope, string? filter,
        List<AgentVisualStyleRule> rules, HashSet<string> gaps)
    {
        var setters = style.Setters;
        var names = setters.Take(32).OfType<Setter>().Select(setter => setter.Property?.Name)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (setters.Count > 32) gaps.Add("单个样式达到 32 个 Setter 上限。");
        if (filter is not null && !names.Contains(filter, StringComparer.Ordinal)) return;
        rules.Add(new(scope, style.GetType().Name, (style as ControlTheme)?.TargetType?.FullName, null, names, []));
    }

    private static IStyleHost? StyledParentOf(IStyleHost host, HashSet<string> gaps)
    {
        if (!CanInvokeInterface(host, typeof(IStyleHost), "StylingParent"))
        {
            gaps.Add($"样式宿主 {host.GetType().FullName} 的 StylingParent 由应用代码实现，未继续扫描祖先。");
            return null;
        }
        return ((IStyleHost)host).StylingParent;
    }

    private AgentVisualAppearanceResult BuildTemplateResult(
        Visual element, string? filter, AgentVisualNode node, List<string> limitations)
    {
        var template = element is TemplatedControl
            ? element.GetDiagnostic(TemplatedControl.TemplateProperty).Value : null;
        var parentObserved = CanInvokeFrameworkGetter(element, "TemplatedParent");
        var parent = parentObserved ? element.TemplatedParent : null;
        var templatedParent = parent is Visual visual ? NodeOf(visual, _registry.IdOf(visual)) : null;
        if (!parentObserved) limitations.Add("目标的 TemplatedParent 不可安全读取。");

        var generated = new List<AgentVisualNode>();
        var gaps = new HashSet<string>();
        var visited = 0;
        Visit(element, 0);

        limitations.Add("模板类型来自当前属性存储。扫描既有视觉子树，按节点名精确匹配筛选。");
        return new AgentVisualAppearanceResult(node, AgentAppearanceKind.Template,
            null, new AgentVisualTemplateInfo(template?.GetType().FullName, templatedParent, generated, new(gaps.ToArray()),
                HasTemplate: template is not null, HasTemplatedParent: parentObserved ? parent is not null : null), null, limitations);

        void Visit(Visual current, int depth)
        {
            foreach (var child in current.GetVisualChildren())
            {
                if (depth == 32) { gaps.Add("模板子树达到 32 层上限。"); return; }
                if (++visited > MaxTemplateChildren) { gaps.Add("模板子树达到 64 个节点上限。"); return; }
                if (!CanInvokeFrameworkGetter(child, "TemplatedParent"))
                    gaps.Add($"子节点 {child.GetType().FullName} 的 TemplatedParent 不可安全读取。");
                else if (ReferenceEquals(child.TemplatedParent, element))
                {
                    if (filter is null) generated.Add(NodeOf(child, _registry.IdOf(child)));
                    else if (!TryReadFrameworkName(child, out var childName))
                        gaps.Add($"子节点 {child.GetType().FullName} 的名称不可安全读取，未参与筛选。");
                    else if (string.Equals(childName, filter, StringComparison.Ordinal))
                        generated.Add(NodeOf(child, _registry.IdOf(child)));
                }
                Visit(child, depth + 1);
                if (visited > MaxTemplateChildren) return;
            }
        }
    }

    private AgentVisualAppearanceResult BuildThemeResult(
        Visual element, AgentVisualNode node, List<string> limitations)
    {
        var actual = ThemeDiagnosticValue(element, ThemeVariantScope.ActualThemeVariantProperty);
        var requested = element switch
        {
            TopLevel root => ThemeDiagnosticValue(root, TopLevel.RequestedThemeVariantProperty),
            ThemeVariantScope scope => ThemeDiagnosticValue(scope, ThemeVariantScope.RequestedThemeVariantProperty),
            _ => default,
        };
        var rootRequested = ThemeDiagnosticValue(TopLevel.GetTopLevel(element), TopLevel.RequestedThemeVariantProperty);
        var applicationRequested = ThemeDiagnosticValue(_application, Application.RequestedThemeVariantProperty);
        if (actual.Present is null && requested.Present is null &&
            rootRequested.Present is null && applicationRequested.Present is null)
            throw new AgentOperationException(AgentOutcome.Unsupported, "没有可被动观察的 Avalonia 主题状态。");

        limitations.Add("系统主题不可观察：平台设置服务解析可能执行应用工厂，Avalonia 12 的 TopLevel.PlatformSettings 也已转为私有。");
        return new AgentVisualAppearanceResult(node, AgentAppearanceKind.Theme, null, null,
            new AgentVisualThemeInfo(VariantKey(actual.Variant, limitations), VariantKey(requested.Variant, limitations),
                VariantKey(rootRequested.Variant, limitations), VariantKey(applicationRequested.Variant, limitations),
                HasActualVariant: actual.Present, HasRequestedVariant: requested.Present,
                HasRootRequestedVariant: rootRequested.Present, HasApplicationRequestedVariant: applicationRequested.Present),
            limitations);
    }

    /// <summary>
    /// ThemeVariant 为 sealed record（业务不可派生），但 Key 可由业务构造为任意对象：
    /// 只接受 string，其余按类型名报告并记录限制，绝不调用 Key/variant 的 ToString。
    /// </summary>
    private static string? VariantKey(ThemeVariant? variant, List<string> limitations)
    {
        if (variant is null) return null;
        if (variant.Key is string key) return AgentDiagnosticValues.Describe(key, key);
        var keyType = variant.Key?.GetType().FullName ?? "null";
        limitations.Add($"ThemeVariant.Key 类型为 {keyType}（非字符串），不调用其 ToString，该变体名为 Unknown。");
        return null;
    }

    private static (ThemeVariant? Variant, bool? Present) ThemeDiagnosticValue(AvaloniaObject? target, AvaloniaProperty property)
    {
        if (target is null || property.IsDirect) return default;
        var variant = target.GetDiagnostic(property).Value as ThemeVariant;
        return (variant, variant is not null);
    }

    // ===== 资源声明 =====

    public AgentVisualResourceResult InspectVisualResource(AgentVisualResourceRequest request)
    {
        var element = AttachedVisual(request.NodeId);
        var node = NodeOf(element, request.NodeId);
        var limitations = new List<string>
        {
            "比较 ResourceDictionary 内声明的字符串 Key（string ordinal 比对）以及合并和主题字典结构；" +
            "不调用 TryGetResource/TryGetValue（会构建延迟资源工厂），不读取资源值，不调用自定义 Key 的 Equals/ToString。",
            "元素、祖先、TopLevel 和 Application 的 Resources 属性会被读取；未声明时可能创建空字典。标准字典的 MergedDictionaries 和 ThemeDictionaries 读取也可能懒建空集合（框架结构初始化，不读取资源值）。",
            "样式、模板和系统资源字典不在扫描范围。样式字典的懒初始化可能触发 OwnerChanged 通知。",
            "ResourceInclude 只记录存在性，不读取 Loaded（可能触发 XAML 加载），其内部 Key 不参与匹配。",
        };

        var declarations = new List<AgentVisualResourceDeclaration>();
        var gaps = new HashSet<string>();
        var remaining = MaxResourceDeclarations;
        var scannedTopLevels = new HashSet<TopLevel>(ReferenceEqualityComparer.Instance);

        CollectResourceMatches(element.Resources, "Element", node, "Resources", request.Key,
            null, declarations, limitations, gaps, ref remaining, 0);
        if (element is TopLevel rootElement) scannedTopLevels.Add(rootElement);

        var depth = 0;
        var ancestor = (element as StyledElement)?.Parent;
        for (; ancestor is not null && depth < MaxResourceAncestors;
             ancestor = ancestor.Parent)
        {
            depth++;
            if (ancestor is TopLevel ancestorTopLevel)
            {
                if (scannedTopLevels.Add(ancestorTopLevel))
                    CollectResourceMatches(ancestorTopLevel.Resources, "TopLevel",
                        NodeOf(ancestorTopLevel, _registry.IdOf(ancestorTopLevel)), "Resources", request.Key,
                        null, declarations, limitations, gaps, ref remaining, 0);
                continue;
            }
            var owner = ancestor is Visual visual ? NodeOf(visual, _registry.IdOf(visual)) : null;
            CollectResourceMatches(ancestor.Resources, "Ancestor", owner,
                "Resources", request.Key, null, declarations, limitations, gaps, ref remaining, 0);
        }
        if (ancestor is not null) gaps.Add("资源逻辑祖先作用域达到 8 层上限。");

        if (TopLevel.GetTopLevel(element) is { } topLevel && scannedTopLevels.Add(topLevel))
            CollectResourceMatches(topLevel.Resources, "TopLevel", NodeOf(topLevel, _registry.IdOf(topLevel)),
                "Resources", request.Key, null, declarations, limitations, gaps, ref remaining, 0);

        CollectResourceMatches(_application.Resources, "Application", null,
            "Resources", request.Key, null, declarations, limitations, gaps, ref remaining, 0);

        return new AgentVisualResourceResult(node, declarations, new(gaps.ToArray()), limitations);
    }

    private static void CollectResourceMatches(IResourceProvider dictionary, string scope, AgentVisualNode? owner,
        string path, string key, string? themeVariant, List<AgentVisualResourceDeclaration> declarations,
        List<string> limitations, HashSet<string> gaps, ref int remaining, int depth)
    {
        if (remaining == 0) { gaps.Add("资源 provider 达到 64 个上限。"); return; }
        if (depth == 8) { gaps.Add("资源字典达到 8 层上限。"); return; }
        remaining--;
        if (dictionary is not ResourceDictionary standard || standard.GetType() != typeof(ResourceDictionary))
        {
            gaps.Add(dictionary is ResourceInclude
                ? $"{scope} {path} 的 ResourceInclude 无被动访问内部声明的公开接口。"
                : $"{scope} {path} 含非标准资源类型 {dictionary.GetType().FullName}，未展开。");
            return;
        }

        // 只读 Keys（不触碰值，延迟内容保持未求值）；先施加枚举上限再做 string ordinal 比对。
        var examined = 0;
        foreach (var candidate in standard.Keys)
        {
            if (++examined > MaxKeysPerDictionary) { gaps.Add("单个资源字典达到 512 键扫描上限。"); break; }
            if (candidate is string text && string.Equals(text, key, StringComparison.Ordinal))
                declarations.Add(new AgentVisualResourceDeclaration(scope, owner, path, themeVariant, null));
        }

        var merged = standard.MergedDictionaries;
        for (var i = 0; i < merged.Count && i < MaxMergedDictionaries; i++)
        {
            if (remaining == 0) { gaps.Add("资源 provider 达到 64 个上限。"); break; }
            var child = merged[i];
            if (child is null) continue;
            var childPath = $"{path}.MergedDictionaries[{i}]";
            CollectResourceMatches(child, scope, owner, childPath, key, themeVariant,
                declarations, limitations, gaps, ref remaining, depth + 1);
        }

        if (merged.Count > MaxMergedDictionaries) gaps.Add("单个资源字典达到 32 个合并 provider 上限。");
        var themeCount = 0;
        foreach (var pair in standard.ThemeDictionaries)
        {
            if (++themeCount > MaxThemeDictionaries) { gaps.Add("单个资源字典达到 16 个主题 provider 上限。"); break; }
            var variantName = VariantKey(pair.Key, limitations);
            var themePath = $"{path}.ThemeDictionaries[{variantName ?? pair.Key?.GetType().FullName ?? "null"}]";
            if (pair.Value is { } value)
                CollectResourceMatches(value, scope, owner, themePath, key, variantName,
                    declarations, limitations, gaps, ref remaining, depth + 1);
        }
    }

    // ===== 通用防护 =====

    private AgentVisualNode NodeOf(Visual visual, int preferredId)
        => new AgentVisualNode(preferredId, FullTypeOf(visual) ?? visual.GetType().Name,
            TryReadFrameworkName(visual, out var name) ? AgentDiagnosticValues.Describe(name, name) : null);

    private static bool TryReadFrameworkName(Visual visual, out string? name)
    {
        name = null;
        if (!FrameworkNameHasFixedDispatch) return false;
        name = visual.Name;
        return true;
    }

    private static bool CanInvokeFrameworkGetter(object instance, string propertyName)
    {
        for (var type = instance.GetType(); type is not null; type = type.BaseType)
        {
            var property = type.GetProperty(propertyName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (property?.GetMethod is not { } getter) continue;
            return IsFrameworkType(type) && IsFrameworkType(getter.DeclaringType);
        }
        return false;
    }

    private Visual AttachedVisual(int nodeId)
    {
        var element = _registry.Get(nodeId);
        return element.IsAttachedToVisualTree() && TopLevel.GetTopLevel(element) is { PlatformImpl: not null }
            ? element
            : throw new AgentOperationException(AgentOutcome.Rejected, $"节点 {nodeId} 已脱离有效 Avalonia UI 根。");
    }

    private static bool IsFrameworkType(Type? type)
        => type?.Assembly == typeof(StyledElement).Assembly || type?.Assembly == typeof(Application).Assembly ||
           type?.Assembly == typeof(StyleInclude).Assembly;

    /// <summary>
    /// 接口成员调用前置校验：框架类型的实现必为框架代码；应用派生类型需比对 GetInterfaceMap
    /// 的目标方法是否落在框架命名空间（只读 CLR 元数据），未证实则不调用。
    /// </summary>
    private static bool CanInvokeInterface(object instance, Type interfaceType, string memberName)
    {
        if (IsFrameworkType(instance.GetType())) return true;
        try
        {
            var map = instance.GetType().GetInterfaceMap(interfaceType);
            var index = Array.FindIndex(map.InterfaceMethods,
                method => method.Name == memberName || method.Name == "get_" + memberName);
            return index >= 0 && IsFrameworkType(map.TargetMethods[index].DeclaringType);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
