using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

public sealed partial class WpfAgentTarget
{
    private const int MaxVisitedNodes = 20_000;

    public AgentFindResult Find(AgentFindRequest request)
    {
        var roots = SelectRoots(request);
        foreach (var root in roots)
            (root as UIElement)?.UpdateLayout();

        var limit = Math.Clamp(request.Limit <= 0 ? 50 : request.Limit, 1, 500);
        var nodes = new List<AgentNode>(Math.Min(limit, 128));
        var total = 0;
        var visited = 0;
        var truncatedByVisit = false;

        foreach (var root in roots)
        {
            var rootId = _registry.IdOf(root);
            var topLevelId = _registry.IdOf(WindowOf(root) ?? root);
            var stack = new Stack<(DependencyObject Node, DependencyObject? Parent, int Depth)>();
            stack.Push((root, null, 0));
            while (stack.Count > 0)
            {
                if (++visited > MaxVisitedNodes)
                {
                    truncatedByVisit = true;
                    break;
                }

                var (node, parent, depth) = stack.Pop();
                var semantic = request.Tree != AgentTreeKind.Semantic || IsSemanticNode(node);
                if (Matches(node, request) && semantic)
                {
                    total++;
                    if (nodes.Count < limit)
                        nodes.Add(Describe(node, root, parent, depth, rootId, topLevelId, request.Tree));
                }

                if (request.Depth > 0 && depth >= request.Depth) continue;

                var children = Children(node, request.Tree);
                for (var i = children.Count - 1; i >= 0; i--)
                    stack.Push((children[i], node, depth + 1));
            }

            if (truncatedByVisit) break;
        }

        var rootInfos = roots.Select(r => new AgentRoot(
            _registry.IdOf(r),
            r is Window ? "window" : "root",
            UiaTypeName(r),
            (r as Window)?.Title,
            r is Window { IsActive: true })).ToList();

        return new AgentFindResult(
            WindowNodeId: rootInfos.Count > 0 ? rootInfos[0].NodeId : 0,
            WindowTitle: (roots.FirstOrDefault() as Window)?.Title,
            Total: total,
            Truncated: total > limit || truncatedByVisit,
            Nodes: nodes,
            Roots: rootInfos);
    }

    private IReadOnlyList<DependencyObject> SelectRoots(AgentFindRequest request)
    {
        if (request.RootNodeId is { } rootId) return [_registry.Get(rootId)];
        if (request.AllRoots) return Roots();
        return [ResolveRoot(request)];
    }

    private DependencyObject ResolveRoot(AgentFindRequest request)
    {
        if (request.ScopeNodeId is { } scopeId)
            return _registry.Get(scopeId);

        var roots = Roots();
        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            var title = request.Title.Trim();
            var window = roots.OfType<Window>().FirstOrDefault(w => string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase))
                         ?? roots.OfType<Window>().FirstOrDefault(w => w.Title.Contains(title, StringComparison.OrdinalIgnoreCase));
            if (window is null)
            {
                var available = string.Join("；", roots.OfType<Window>().Select(w => $"「{w.Title}」"));
                throw new AgentException($"未找到标题为「{title}」的窗口。当前窗口：{(available.Length == 0 ? "（无）" : available)}");
            }
            return window;
        }

        if (_application.MainWindow is { } main && roots.Contains(main)) return main;
        return roots.OfType<Window>().FirstOrDefault()
               ?? roots.FirstOrDefault()
               ?? throw new AgentException("应用当前没有可枚举的窗口或可视根。");
    }

    private IReadOnlyList<DependencyObject> Roots()
    {
        var roots = new List<DependencyObject>();
        foreach (var window in _application.Windows.OfType<Window>())
            if (!roots.Contains(window)) roots.Add(window);

        foreach (PresentationSource source in PresentationSource.CurrentSources)
        {
            if (source.RootVisual is DependencyObject visual && !roots.Contains(visual))
                roots.Add(visual);
        }
        return roots;
    }

    private static IReadOnlyList<DependencyObject> Children(DependencyObject node, AgentTreeKind tree)
    {
        if (tree == AgentTreeKind.Logical)
            return LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>().ToList();
        return VisualChildren(node);
    }

    private static bool IsSemanticNode(DependencyObject node)
    {
        if (node is Window || node is Control) return true;
        if (NameOf(node) is not null || AutomationIdOf(node) is not null || TextOf(node) is not null) return true;
        if (PatternsOf(node) is not null) return true;
        return false;
    }

    private static bool Matches(DependencyObject node, AgentFindRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.AutomationId))
        {
            var id = AutomationIdOf(node);
            if (id is null || !string.Equals(id, request.AutomationId.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(request.Type) && !TypeMatches(node, request.Type.Trim()))
            return false;

        if (!string.IsNullOrWhiteSpace(request.Text))
        {
            var probe = request.Text.Trim();
            if (!Contains(NameOf(node), probe)
                && !Contains(SafeAutomationName(node), probe)
                && !Contains(AutomationIdOf(node), probe)
                && !Contains(TextOf(node), probe))
                return false;
        }

        return true;
    }

    private static bool Contains(string? value, string probe)
        => value is not null && value.Contains(probe, StringComparison.OrdinalIgnoreCase);

    private static bool TypeMatches(DependencyObject node, string type)
        => string.Equals(UiaTypeName(node), type, StringComparison.OrdinalIgnoreCase)
           || string.Equals(node.GetType().Name, type, StringComparison.OrdinalIgnoreCase)
           || string.Equals(node.GetType().FullName, type, StringComparison.OrdinalIgnoreCase);

    private AgentNode Describe(
        DependencyObject element, DependencyObject root, DependencyObject? parent, int depth,
        int rootId, int topLevelId, AgentTreeKind tree) => new(
        Id: _registry.IdOf(element),
        Type: UiaTypeName(element),
        FullType: FullTypeOf(element),
        Name: NameOf(element),
        AutomationName: SafeAutomationName(element),
        AutomationId: AutomationIdOf(element),
        Text: TextOf(element),
        IsEnabled: IsEnabled(element),
        IsVisible: IsVisible(element),
        IsFocused: IsFocused(element),
        IsTemplatePart: IsTemplatePart(element),
        Bounds: BoundsOf(element, root as System.Windows.Media.Visual),
        Patterns: PatternsOf(element),
        DataContextType: DataContextOf(element),
        Commands: CommandNamesOf(element),
        ParentId: parent is null ? null : _registry.IdOf(parent),
        Depth: depth,
        RootId: rootId,
        TopLevelId: topLevelId,
        Tree: tree);

    private static string? SafeAutomationName(DependencyObject element)
    {
        try
        {
            var name = AutomationProperties.GetName(element);
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (Exception) { return null; }
    }

}
