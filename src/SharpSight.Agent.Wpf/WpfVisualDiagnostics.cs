using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

public sealed partial class WpfAgentTarget
{
    private const int MaxTemplateNodes = 256;
    private const int MaxDeclarations = 64;
    private const int MaxGridTracks = 64;

    public AgentVisualLayoutResult InspectVisualLayout(AgentVisualLayoutRequest request)
    {
        var target = AttachedTarget(request.NodeId, out var root);
        if (target is not UIElement layoutable)
            throw new AgentOperationException(AgentOutcome.Unsupported, "目标不提供 WPF UIElement 布局状态。");

        var parent = VisualTreeHelper.GetParent(layoutable);
        var framework = target as FrameworkElement;
        var parentElement = parent as UIElement;
        var limitations = new List<string>
        {
            "尺寸约束、间距、对齐及裁剪开关仅报告可证实的元数据默认值；读取其余有效值可能物化延迟资源。",
            "布局槽和父级局部矩形使用 DIP。根级像素矩形可用 ui_get what=rect 查询。",
        };
        var width = DefaultLayoutValue<double>(framework, FrameworkElement.WidthProperty);
        var height = DefaultLayoutValue<double>(framework, FrameworkElement.HeightProperty);
        var maxWidth = DefaultLayoutValue<double>(framework, FrameworkElement.MaxWidthProperty);
        var maxHeight = DefaultLayoutValue<double>(framework, FrameworkElement.MaxHeightProperty);
        var padding = framework switch
        {
            Control control => DefaultLayoutValue<Thickness>(control, Control.PaddingProperty),
            Border border => DefaultLayoutValue<Thickness>(border, Border.PaddingProperty),
            _ => null,
        };

        return new AgentVisualLayoutResult(
            Target: Node(target), Parent: parent is null ? null : Node(parent), Root: Node(root),
            MeasureValid: layoutable.IsMeasureValid, ArrangeValid: layoutable.IsArrangeValid,
            DesiredSize: new(layoutable.DesiredSize.Width, layoutable.DesiredSize.Height),
            ActualSize: new(layoutable.RenderSize.Width, layoutable.RenderSize.Height),
            ParentBounds: parentElement is null ? null : new(0, 0, parentElement.RenderSize.Width, parentElement.RenderSize.Height),
            ParentBoundsMeaning: parentElement is null ? null : "视觉父级自身的局部 DIP 矩形",
            ParentLayoutSlot: framework is null ? null : RectValue(LayoutInformation.GetLayoutSlot(framework)),
            Width: FiniteLayoutValue(width), Height: FiniteLayoutValue(height),
            MinWidth: DefaultLayoutValue<double>(framework, FrameworkElement.MinWidthProperty),
            MinHeight: DefaultLayoutValue<double>(framework, FrameworkElement.MinHeightProperty),
            MaxWidth: FiniteLayoutValue(maxWidth), MaxHeight: FiniteLayoutValue(maxHeight),
            Margin: ThicknessValue(DefaultLayoutValue<Thickness>(framework, FrameworkElement.MarginProperty)),
            Padding: ThicknessValue(padding),
            HorizontalAlignment: DefaultLayoutValue<HorizontalAlignment>(framework, FrameworkElement.HorizontalAlignmentProperty)?.ToString(),
            VerticalAlignment: DefaultLayoutValue<VerticalAlignment>(framework, FrameworkElement.VerticalAlignmentProperty)?.ToString(),
            Visibility: layoutable.Visibility.ToString(),
            EffectiveVisibility: layoutable.IsVisible,
            ClipToBounds: DefaultLayoutValue<bool>(layoutable, UIElement.ClipToBoundsProperty),
            HasClip: VisualTreeHelper.GetClip(layoutable) is not null,
            HasTransform: VisualTreeHelper.GetTransform(layoutable) is not null,
            ParentGrid: parent is Grid grid ? ReadParentGrid(layoutable, grid, limitations) : null,
            Limitations: limitations,
            WidthIsAuto: width is { } w ? double.IsNaN(w) : null,
            HeightIsAuto: height is { } h ? double.IsNaN(h) : null,
            MaxWidthIsUnbounded: maxWidth is { } mw ? double.IsPositiveInfinity(mw) : null,
            MaxHeightIsUnbounded: maxHeight is { } mh ? double.IsPositiveInfinity(mh) : null);
    }

    private static T? DefaultLayoutValue<T>(DependencyObject? target, DependencyProperty property) where T : struct
    {
        if (target is null) return null;
        var source = DependencyPropertyHelper.GetValueSource(target, property);
        if (source.BaseValueSource != BaseValueSource.Default || source.IsCurrent || source.IsAnimated ||
            source.IsCoerced || source.IsExpression) return null;
        return property.GetMetadata(target.GetType()).DefaultValue is T value ? value : null;
    }

    private static AgentVisualGrid ReadParentGrid(UIElement child, Grid grid, List<string> limitations)
    {
        var hasRows = grid.ShouldSerializeRowDefinitions();
        var hasColumns = grid.ShouldSerializeColumnDefinitions();
        var arranged = grid.IsArrangeValid;
        var rowDefinitions = hasRows && arranged ? grid.RowDefinitions : null;
        var columnDefinitions = hasColumns && arranged ? grid.ColumnDefinitions : null;
        // ActualHeight/ActualWidth 是非虚基类 Getter（经 Grid 计算值），按基类类型读取派生轨道不会调用应用 new 隐藏属性；
        // 若以 GetType 精确过滤，派生条目会被跳过并使其后条目错位。
        var rows = !hasRows ? (IReadOnlyList<double>?)[] : rowDefinitions is null ? null
            : ReadTracks(rowDefinitions, MaxGridTracks, definition => definition.ActualHeight);
        var columns = !hasColumns ? (IReadOnlyList<double>?)[] : columnDefinitions is null ? null
            : ReadTracks(columnDefinitions, MaxGridTracks, definition => definition.ActualWidth);
        var truncated = rowDefinitions?.Count > MaxGridTracks || columnDefinitions?.Count > MaxGridTracks;
        if (!arranged && (hasRows || hasColumns)) limitations.Add("父 Grid 排列当前无效，未报告已声明轨道的实际尺寸。");
        if (truncated) limitations.Add("每轴最多报告 64 个已声明的 Grid 轨道。");
        return new(DefaultLayoutValue<int>(child, Grid.RowProperty), DefaultLayoutValue<int>(child, Grid.ColumnProperty),
            DefaultLayoutValue<int>(child, Grid.RowSpanProperty), DefaultLayoutValue<int>(child, Grid.ColumnSpanProperty),
            rows, columns, truncated);
    }

    private static IReadOnlyList<double> ReadTracks<TDefinition>(IEnumerable<TDefinition> definitions, int limit,
        Func<TDefinition, double> read) where TDefinition : DefinitionBase
        => definitions.Take(limit).Select(read).ToArray();

    private static double? FiniteLayoutValue(double? value) => value is { } number && double.IsFinite(number) ? number : null;

    private static AgentVisualThickness? ThicknessValue(Thickness? value) => value is { } thickness
        ? new(thickness.Left, thickness.Top, thickness.Right, thickness.Bottom) : null;

    public AgentVisualPropertyResult InspectVisualProperty(AgentVisualPropertyRequest request)
    {
        var target = AttachedTarget(request.NodeId);
        var owner = target.GetType();
        while (owner is not null && !IsWpfType(owner)) owner = owner.BaseType;
        if (owner is null)
            throw new AgentOperationException(AgentOutcome.Unsupported, "无法使用框架基类取得依赖属性来源。");

        // FromName 强制运行查找链的类型初始化器，因此从框架基类开始查询。
        var descriptor = DependencyPropertyDescriptor.FromName(request.Property, owner, owner);
        if (descriptor?.DependencyProperty is not { } property)
            throw new AgentOperationException(AgentOutcome.Unsupported, "未找到可被动查询的框架依赖属性。自定义属性注册未扫描。");

        if (property.ReadOnly)
            return new(Node(target), property.Name, AgentDiagnosticValues.Unknown, null, "NotObserved",
                Limitations: ["WPF 只读依赖属性的来源查询可能执行注册 Getter；为保持被动读取不访问该回调。"]);

        var source = DependencyPropertyHelper.GetValueSource(target, property);
        return new(Node(target), property.Name, AgentDiagnosticValues.Unknown,
            source.BaseValueSource == BaseValueSource.Unknown ? null : source.BaseValueSource.ToString(),
            "NotObserved", source.IsExpression, source.IsAnimated,
            source.IsCoerced, source.IsCurrent,
            ["有效值、本地值和绑定表达式未读取；读取可能求值 WPF 延迟资源或应用代码。"]);
    }

    public AgentVisualAppearanceResult InspectVisualAppearance(AgentVisualAppearanceRequest request)
    {
        var target = AttachedTarget(request.NodeId, out var root);
        return request.Kind switch
        {
            AgentAppearanceKind.Style => InspectStyle(target, request.Filter),
            AgentAppearanceKind.Template => InspectTemplate(target, request.Filter),
            AgentAppearanceKind.Theme => InspectTheme(target, root),
            _ => throw new AgentOperationException(AgentOutcome.Rejected, "不支持的外观查询领域。"),
        };
    }

    public AgentVisualResourceResult InspectVisualResource(AgentVisualResourceRequest request)
    {
        var target = AttachedTarget(request.NodeId);
        var declarations = new List<AgentVisualResourceDeclaration>();
        var remaining = MaxDeclarations;
        var gaps = new HashSet<string>();
        int depth = 0;
        foreach (var scope in VisualAncestors(target).Prepend(target))
        {
            if (depth++ == 16) { gaps.Add("视觉祖先作用域达到 16 层上限。"); break; }
            ResourceDictionary? dictionary = scope switch
            {
                FrameworkElement element when HasResources(element, typeof(FrameworkElement), gaps) => element.Resources,
                FrameworkContentElement content when HasResources(content, typeof(FrameworkContentElement), gaps) => content.Resources,
                _ => null,
            };
            if (dictionary is not null)
                Scan(dictionary, depth == 1 ? "Element" : "Ancestor", Node(scope), "Resources", 0);
        }
        if (!_application.Dispatcher.CheckAccess()) gaps.Add("应用资源位于另一 Dispatcher，未读取。");
        else if (HasResources(_application, typeof(Application), gaps))
            Scan(_application.Resources, "Application", null, "Resources", 0);

        return new(Node(target), declarations, new(gaps.ToArray()),
            ["扫描节点、视觉祖先和应用的资源字典及合并字典。只比较字符串键，允许框架初始化空合并集合。",
             "样式、模板、系统主题字典及非视觉祖先不在扫描范围。未求值资源，也未判定查找顺序或胜出项。"]);

        void Scan(ResourceDictionary dictionary, string scope, AgentVisualNode? owner, string path, int nesting)
        {
            if (remaining == 0) { gaps.Add("资源字典达到 64 个上限。"); return; }
            remaining--;
            if (dictionary.GetType() != typeof(ResourceDictionary))
            {
                gaps.Add($"{scope} {path} 的字典类型 {dictionary.GetType().FullName} 由应用实现，未读取。");
                return;
            }
            // Keys 会一次复制全部键，必须在取集合前施加上限。
            if (dictionary.Count > 512) gaps.Add("单个资源字典超过 512 键上限，未读取其键集合。");
            else
            {
                foreach (var candidate in dictionary.Keys)
                    if (candidate is string key && string.Equals(key, request.Key, StringComparison.Ordinal))
                        declarations.Add(new(scope, owner, path));
            }

            var merged = dictionary.MergedDictionaries;
            if (nesting == 7 && merged.Count > 0) { gaps.Add("合并字典达到 8 层上限。"); return; }
            for (var index = 0; index < merged.Count; index++)
            {
                if (remaining == 0) { gaps.Add("资源字典达到 64 个上限。"); break; }
                if (merged[index] is { } child)
                    Scan(child, scope, owner, $"{path}.MergedDictionaries[{index}]", nesting + 1);
            }
        }
    }

    // 应用类型可以重实现接口，只有框架实现能用来检查字典是否已存在。
    private static bool HasResources(IQueryAmbient owner, Type frameworkType, HashSet<string> gaps)
    {
        if (owner.GetType().GetInterfaceMap(typeof(IQueryAmbient)).TargetMethods[0].DeclaringType == frameworkType)
            return owner.IsAmbientPropertyAvailable("Resources");
        gaps.Add($"资源作用域 {owner.GetType().FullName} 由应用实现 IQueryAmbient，未读取。");
        return false;
    }

    private AgentVisualAppearanceResult InspectStyle(DependencyObject target, string? filter)
    {
        var style = target switch
        {
            FrameworkElement element => element.Style,
            FrameworkContentElement element => element.Style,
            _ => null,
        };
        var rules = new List<AgentVisualStyleRule>();
        var gaps = new HashSet<string>();
        for (var index = 0; style is not null; style = style.BasedOn, index++)
        {
            if (index >= 16) { gaps.Add("BasedOn 链达到 16 个样式上限。"); break; }
            var setters = style.Setters;
            var triggers = style.Triggers;
            var properties = setters.Take(64).OfType<Setter>().Select(setter => setter.Property?.Name)
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (setters.Count > 64) gaps.Add("单个样式达到 64 个 Setter 上限。");
            if (triggers.Count > 64) gaps.Add("单个样式达到 64 个 Trigger 上限。");
            if (filter is not null && !properties.Contains(filter, StringComparer.Ordinal)) continue;
            rules.Add(new(index == 0 ? "Element" : "BasedOn", "AssociatedStyle", style.TargetType?.FullName,
                null, properties, triggers.Take(64).Select(trigger => trigger.GetType().Name).ToArray()));
        }
        return new AgentVisualAppearanceResult(Node(target), AgentAppearanceKind.Style,
            new AgentVisualStyleInfo(rules, new(gaps.ToArray())), null, null,
            ["报告已关联的缓存样式与 BasedOn 声明。读取结构可能初始化空 Setter 或 Trigger 集合，属性值、触发条件、主题样式和实际胜出规则不可观察。"]);
    }

    private AgentVisualAppearanceResult InspectTemplate(DependencyObject target, string? filter)
    {
        if (filter is not null)
            throw new AgentOperationException(AgentOutcome.Unsupported, "WPF 模板节点名称依赖属性可能求值延迟资源，按名称筛选不可用。");

        FrameworkTemplate? template = target switch
        {
            Control control => control.Template,
            Page page => page.Template,
            _ => null,
        };
        bool? hasTemplate = target is ContentPresenter or ItemsPresenter ? null : template is not null;
        var nodes = new List<AgentVisualNode>();
        var gaps = new HashSet<string>();
        var remaining = MaxTemplateNodes;
        if (target is Visual or Visual3D) Visit(target, 0);
        var templatedParent = TemplatedParentOf(target);
        return new AgentVisualAppearanceResult(Node(target), AgentAppearanceKind.Template, null,
            new AgentVisualTemplateInfo(template?.GetType().FullName,
                templatedParent is null ? null : Node(templatedParent), nodes, new(gaps.ToArray()),
                HasTemplate: hasTemplate, HasTemplatedParent: templatedParent is not null), null,
            ["Control 和 Page 的模板类型来自框架缓存。Presenter 内部选用的模板类型不可观察。",
             "扫描既有视觉子树，仅返回 TemplatedParent 匹配的节点。"]);

        void Visit(DependencyObject current, int depth)
        {
            if (!IsWpfType(current.GetType()))
            {
                gaps.Add($"视觉类型 {current.GetType().FullName} 的子树访问可能执行应用重写，未展开。");
                return;
            }
            var children = VisualTreeHelper.GetChildrenCount(current);
            if (depth == 64 && children > 0) { gaps.Add("模板子树达到 64 层上限。"); return; }
            for (var index = 0; index < children; index++)
            {
                if (remaining == 0) { gaps.Add("模板子树达到 256 个节点上限。"); break; }
                remaining--;
                var child = VisualTreeHelper.GetChild(current, index);
                if (ReferenceEquals(TemplatedParentOf(child), target)) nodes.Add(Node(child));
                Visit(child, depth + 1);
            }
        }
    }

    private AgentVisualAppearanceResult InspectTheme(DependencyObject target, Visual root)
    {
        var windowMode = root is Window window ? ReadThemeMode(typeof(Window), window) : null;
        var applicationMode = _application.Dispatcher.CheckAccess() ? ReadThemeMode(typeof(Application), _application) : null;
        var limitations = new List<string>
        {
            "系统主题读取可能初始化框架系统缓存。UxTheme 名称与颜色不指向控件实际资源。",
            "支持公开 ThemeMode 访问器时报告窗口和应用的当前配置值。",
        };
        return new(Node(target), AgentAppearanceKind.Theme, null, null,
            new AgentVisualThemeInfo(SystemHighContrast: ReadSystemHighContrast(limitations),
                SystemThemeName: ReadSystemThemeName(limitations), SystemThemeColor: ReadSystemThemeColor(limitations),
                WindowThemeMode: windowMode, ApplicationThemeMode: applicationMode),
            limitations);
    }

    private static bool? ReadSystemHighContrast(List<string> limitations)
    {
        try { return SystemParameters.HighContrast; }
        catch (Win32Exception) { limitations.Add("系统高对比度读取失败，值为 Unknown。"); return null; }
    }

    private static string? ReadSystemThemeName(List<string> limitations)
    {
        try { return SystemParameters.UxThemeName; }
        catch (Win32Exception) { limitations.Add("系统主题名称读取失败，值为 Unknown。"); return null; }
    }

    private static string? ReadSystemThemeColor(List<string> limitations)
    {
        try { return SystemParameters.UxThemeColor; }
        catch (Win32Exception) { limitations.Add("系统主题配色读取失败，值为 Unknown。"); return null; }
    }

    private static string? ReadThemeMode(Type frameworkOwner, object instance)
    {
        // .NET 8 没有 ThemeMode。使用框架基类的公开访问器，避免映射到应用隐藏成员。
        var property = frameworkOwner.GetProperty("ThemeMode", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        if (property?.GetMethod is not { IsPublic: true, IsVirtual: false } getMode ||
            property.PropertyType is not { FullName: "System.Windows.ThemeMode" } modeType ||
            modeType.Assembly != typeof(Window).Assembly) return null;
        if (modeType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            ?.GetMethod is not { IsPublic: true, IsVirtual: false } getValue) return null;
        return getValue.Invoke(getMode.Invoke(instance, null), null) as string;
    }

    private DependencyObject AttachedTarget(int nodeId)
        => AttachedTarget(nodeId, out _);

    private DependencyObject AttachedTarget(int nodeId, out Visual root)
    {
        var target = _registry.Get(nodeId);
        var anchor = target is FrameworkContentElement content ? content.Parent : target;
        for (var depth = 0; anchor is FrameworkContentElement ancestor && depth < 64; depth++)
            anchor = ancestor.Parent;
        var candidate = anchor is Visual or Visual3D ? VisualAncestors(anchor).LastOrDefault() ?? anchor : null;

        // FromDependencyObject 会虚调用自定义 PresentationSource.IsDisposed。
        var attached = candidate is Visual visual && PresentationSource.CurrentSources.OfType<HwndSource>()
            .Any(source => source.GetType() == typeof(HwndSource) && source.CheckAccess() &&
                           !source.IsDisposed && ReferenceEquals(source.RootVisual, visual));
        if (!attached)
            throw new AgentOperationException(AgentOutcome.Rejected, $"节点 {nodeId} 已脱离有效 WPF UI 根。");
        root = (Visual)candidate!;
        return target;
    }

    private static bool IsWpfType(Type type)
        => type.Assembly == typeof(FrameworkElement).Assembly || type.Assembly == typeof(Visual).Assembly ||
           type.Assembly == typeof(DependencyObject).Assembly;

    private AgentVisualNode Node(DependencyObject target)
        => new(_registry.IdOf(target), target.GetType().FullName ?? target.GetType().Name);

    private static DependencyObject? TemplatedParentOf(DependencyObject target)
        => target is FrameworkElement element ? element.TemplatedParent
            : target is FrameworkContentElement content ? content.TemplatedParent : null;

    private static IEnumerable<DependencyObject> VisualAncestors(DependencyObject target)
    {
        for (var current = target is Visual or Visual3D ? VisualTreeHelper.GetParent(target) : null;
             current is not null;
             current = current is Visual or Visual3D ? VisualTreeHelper.GetParent(current) : null)
            yield return current;
    }

    private static AgentRect? RectValue(Rect rect)
        => rect.IsEmpty ? null : new(rect.X, rect.Y, rect.Width, rect.Height);
}
