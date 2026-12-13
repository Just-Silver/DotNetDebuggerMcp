namespace SharpSight.Agent.Core;

public sealed record AgentVisualLayoutRequest(int NodeId);
public sealed record AgentVisualPropertyRequest(int NodeId, string Property);
public sealed record AgentVisualAppearanceRequest(int NodeId, AgentAppearanceKind Kind, string? Filter = null);
public sealed record AgentVisualResourceRequest(int NodeId, string Key);

public enum AgentAppearanceKind { Unknown, Style, Template, Theme }

public sealed record AgentVisualNode(int NodeId, string Type, string? Name = null);
public sealed record AgentVisualSize(double Width, double Height);
public sealed record AgentVisualThickness(double Left, double Top, double Right, double Bottom);
public sealed record AgentVisualGrid(int? Row, int? Column, int? RowSpan, int? ColumnSpan,
    IReadOnlyList<double>? RowHeights, IReadOnlyList<double>? ColumnWidths, bool Truncated);

public sealed record AgentVisualLayoutResult(
    AgentVisualNode Target, AgentVisualNode? Parent, AgentVisualNode? Root,
    bool? MeasureValid, bool? ArrangeValid, AgentVisualSize? DesiredSize, AgentVisualSize ActualSize,
    AgentRect? ParentBounds, string? ParentBoundsMeaning, AgentRect? ParentLayoutSlot,
    double? Width, double? Height, double? MinWidth, double? MinHeight, double? MaxWidth, double? MaxHeight,
    AgentVisualThickness? Margin, AgentVisualThickness? Padding, string? HorizontalAlignment, string? VerticalAlignment,
    string? Visibility, bool? EffectiveVisibility, bool? ClipToBounds, bool? HasClip, bool? HasTransform,
    AgentVisualGrid? ParentGrid, IReadOnlyList<string> Limitations,
    bool? WidthIsAuto = null, bool? HeightIsAuto = null,
    bool? MaxWidthIsUnbounded = null, bool? MaxHeightIsUnbounded = null);

public sealed record AgentVisualPropertyResult(
    AgentVisualNode Target, string Property, AgentDiagnosticValue Effective, string? Priority,
    string BindingPresence, bool? IsExpression = null, bool? IsAnimated = null, bool? IsCoerced = null,
    bool? IsCurrent = null, IReadOnlyList<string>? Limitations = null);

public sealed record AgentVisualStyleRule(string Scope, string Kind, string? TargetType,
    string? Selector, IReadOnlyList<string> SetterProperties, IReadOnlyList<string> TriggerTypes);
public sealed record AgentVisualScan(IReadOnlyList<string> Gaps)
{
    public bool IsComplete => Gaps.Count == 0;
}

public sealed record AgentVisualStyleInfo(IReadOnlyList<AgentVisualStyleRule> Rules, AgentVisualScan Scan);
public sealed record AgentVisualTemplateInfo(string? TemplateType, AgentVisualNode? TemplatedParent,
    IReadOnlyList<AgentVisualNode> GeneratedNodes, AgentVisualScan Scan,
    bool? HasTemplate = null, bool? HasTemplatedParent = null);
public sealed record AgentVisualThemeInfo(string? ActualVariant = null, string? RequestedVariant = null,
    string? RootRequestedVariant = null, string? ApplicationRequestedVariant = null,
    bool? SystemHighContrast = null, string? SystemThemeName = null, string? SystemThemeColor = null,
    bool? HasActualVariant = null, bool? HasRequestedVariant = null, bool? HasRootRequestedVariant = null,
    bool? HasApplicationRequestedVariant = null,
    string? WindowThemeMode = null, string? ApplicationThemeMode = null);

public sealed record AgentVisualAppearanceResult(AgentVisualNode Target, AgentAppearanceKind Kind,
    AgentVisualStyleInfo? Style, AgentVisualTemplateInfo? Template, AgentVisualThemeInfo? Theme,
    IReadOnlyList<string> Limitations);

public sealed record AgentVisualResourceDeclaration(string Scope, AgentVisualNode? Owner,
    string DictionaryPath, string? ThemeVariant = null, string? DictionarySource = null);
public sealed record AgentVisualResourceResult(AgentVisualNode Target,
    IReadOnlyList<AgentVisualResourceDeclaration> Declarations, AgentVisualScan Scan, IReadOnlyList<string> Limitations);

public interface IAgentVisualDiagnosticsTarget
{
    AgentVisualLayoutResult InspectVisualLayout(AgentVisualLayoutRequest request);
    AgentVisualPropertyResult InspectVisualProperty(AgentVisualPropertyRequest request);
    AgentVisualAppearanceResult InspectVisualAppearance(AgentVisualAppearanceRequest request);
    AgentVisualResourceResult InspectVisualResource(AgentVisualResourceRequest request);
}
