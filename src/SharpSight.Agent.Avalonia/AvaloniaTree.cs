using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

public sealed partial class AvaloniaAgentTarget
{
    private const int MaxVisitedNodes = 20_000;

    public AgentFindResult Find(AgentFindRequest request)
    {
        var roots = SelectRoots(request);
        foreach (var root in roots)
            (root as Layoutable)?.UpdateLayout();

        var limit = Math.Clamp(request.Limit <= 0 ? 50 : request.Limit, 1, 500);
        var nodes = new List<AgentNode>(Math.Min(limit, 128));
        var total = 0;
        var visited = 0;
        var truncatedByVisit = false;

        foreach (var root in roots)
        {
            var rootId = _registry.IdOf(root);
            var topLevel = TopLevel.GetTopLevel(root);
            var topLevelId = topLevel is null ? rootId : _registry.IdOf(topLevel);
            var stack = new Stack<(Visual Node, Visual? Parent, int Depth)>();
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

    private IReadOnlyList<Visual> SelectRoots(AgentFindRequest request)
    {
        if (request.RootNodeId is { } rootId) return [_registry.Get(rootId)];
        if (request.AllRoots) return Roots();
        return [ResolveRoot(request)];
    }

    private Visual ResolveRoot(AgentFindRequest request)
    {
        if (request.ScopeNodeId is { } scopeId)
            return _registry.Get(scopeId);

        var roots = Roots();
        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            var title = request.Title.Trim();
            var window = roots.OfType<Window>().FirstOrDefault(w => string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase))
                         ?? roots.OfType<Window>().FirstOrDefault(w => w.Title?.Contains(title, StringComparison.OrdinalIgnoreCase) == true);
            if (window is null)
            {
                var available = string.Join("；", roots.OfType<Window>().Select(w => $"「{w.Title}」"));
                throw new AgentException($"未找到标题为「{title}」的窗口。当前窗口：{(available.Length == 0 ? "（无）" : available)}");
            }
            return window;
        }

        if (_application.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is { } main && roots.Contains(main))
            return main;

        return roots.OfType<Window>().FirstOrDefault()
               ?? roots.FirstOrDefault()
               ?? throw new AgentException("应用当前没有可枚举的窗口或可视根。");
    }

    private IReadOnlyList<Visual> Roots()
    {
        var roots = WindowRoots();
        foreach (var root in roots.ToList())
        {
            foreach (var popup in root.GetVisualDescendants().OfType<Popup>())
            {
                if (OpenPopupRoot(popup) is { } popupTop && !roots.Contains(popupTop))
                    roots.Add(popupTop);
            }
        }
        return roots;
    }

    private List<Visual> WindowRoots()
    {
        var roots = new List<Visual>();
        if (_application.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            lock (_windows)
            {
                foreach (var window in _windows)
                    if (!roots.Contains(window)) roots.Add(window);
            }
            foreach (var window in desktop.Windows)
                if (!roots.Contains(window)) roots.Add(window);
        }
        else if (_application.ApplicationLifetime is ISingleViewApplicationLifetime single
                 && single.MainView is { } main
                 && TopLevel.GetTopLevel(main) is { } topLevel)
        {
            roots.Add(topLevel);
        }

        return roots;
    }

    private static TopLevel? OpenPopupRoot(Visual node)
        => node is Popup { IsOpen: true, Child: { } child } ? TopLevel.GetTopLevel(child) : null;

    private static IReadOnlyList<Visual> Children(Visual node, AgentTreeKind tree)
    {
        if (tree == AgentTreeKind.Logical && node is ILogical logical)
            return logical.LogicalChildren.OfType<Visual>().ToList();
        return VisualChildren(node);
    }

    private static bool IsSemanticNode(Visual node)
    {
        if (node is Window || node is Control) return true;
        if (NameOf(node as StyledElement) is not null
            || AutomationIdOf(node as StyledElement) is not null
            || TextOf(node) is not null
            || PatternsOf(node) is not null)
            return true;
        return false;
    }

    private static bool Matches(Visual visual, AgentFindRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.AutomationId))
        {
            var id = AutomationIdOf(visual as StyledElement);
            if (id is null || !string.Equals(id, request.AutomationId.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(request.Type) && !TypeMatches(visual, request.Type.Trim()))
            return false;

        if (!string.IsNullOrWhiteSpace(request.Text))
        {
            var probe = request.Text.Trim();
            if (!Contains(NameOf(visual as StyledElement), probe)
                && !Contains(SafeAutomationName(visual as StyledElement), probe)
                && !Contains(AutomationIdOf(visual as StyledElement), probe)
                && !Contains(TextOf(visual), probe))
                return false;
        }

        return true;
    }

    private static bool Contains(string? value, string probe)
        => value is not null && value.Contains(probe, StringComparison.OrdinalIgnoreCase);

    private static bool TypeMatches(Visual visual, string type)
        => string.Equals(UiaTypeName(visual), type, StringComparison.OrdinalIgnoreCase)
           || string.Equals(visual.GetType().Name, type, StringComparison.OrdinalIgnoreCase)
           || string.Equals(visual.GetType().FullName, type, StringComparison.OrdinalIgnoreCase);

    private AgentNode Describe(
        Visual visual, Visual root, Visual? parent, int depth,
        int rootId, int topLevelId, AgentTreeKind tree) => new(
        Id: _registry.IdOf(visual),
        Type: UiaTypeName(visual),
        FullType: FullTypeOf(visual),
        Name: NameOf(visual as StyledElement),
        AutomationName: SafeAutomationName(visual as StyledElement),
        AutomationId: AutomationIdOf(visual as StyledElement),
        Text: TextOf(visual),
        IsEnabled: IsEnabled(visual),
        IsVisible: IsVisible(visual),
        IsFocused: IsFocused(visual),
        IsTemplatePart: IsTemplatePart(visual),
        Bounds: BoundsOf(visual, root),
        Patterns: PatternsOf(visual),
        DataContextType: DataContextOf(visual),
        Commands: CommandNamesOf(visual as AvaloniaObject),
        ParentId: parent is null ? null : _registry.IdOf(parent),
        Depth: depth,
        RootId: rootId,
        TopLevelId: topLevelId,
        Tree: tree);

    private static string? SafeAutomationName(StyledElement? element)
    {
        if (element is null) return null;
        try
        {
            var name = AutomationProperties.GetName(element);
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (Exception) { return null; }
    }
}
