using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

/// <summary>
/// Phase 01 绑定与属性诊断。只用 11.3.0/12.0.0/12.2.1 共有的公开 API：
/// <c>BindingOperations.GetBindingExpressionBase</c>（表达式存在性）、公开 <see cref="IDescription"/>（框架原文）、
/// <c>GetDiagnostic</c>/<c>GetBaseValue</c>（有效值与基值）、<c>DataValidationErrors.GetErrors</c>（控件级验证）、
/// 公开 <c>PropertyChanged</c>/<c>DetachedFromVisualTree</c>（观察）。
/// 无公开证据的字段一律 Unknown：实际绑定源、路径、模式、触发器、Status（表达式存在不等于 IsRunning/Active，
/// 后者只在 [PrivateApi] 类型）；DataContext 只作为控件属性读数，绝不推断为实际源。
/// </summary>
public sealed partial class AvaloniaAgentTarget
{
    private const string PresenceExpression = "Expression";
    private const string PresenceNotObserved = "NotObserved";
    private const string UnsetLabel = "Unset";
    private const int MaxValidationIssues = 8;

    private static readonly AgentDiagnosticValue UnsetDiagnostic = new(UnsetLabel);

    public AgentBindingDiagnosticResult InspectBinding(AgentBindingRequest request)
    {
        var element = _registry.Get(request.NodeId);
        var property = ResolveProperty(element, request.Property);
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        var diagnostic = element.GetDiagnostic(property);

        var value = new AgentPropertyValueInfo(
            Effective: CaptureValue(request.Property, diagnostic.Value),
            Base: CaptureBase(element, property, request.Property),
            Local: CaptureLocal(property, request.Property, expression, diagnostic),
            Priority: diagnostic.Priority.ToString(),
            // 未观察到表达式时可能被更高优先级的非表达式条目遮挡：不能断言 false，置 Unknown。
            IsExpression: expression is not null ? true : (bool?)null,
            IsAnimated: property.IsDirect ? null : diagnostic.Priority == BindingPriority.Animation,
            IsCoerced: null,
            // Direct 属性的 GetDiagnostic 固定返回 false，不是对 SetCurrentValue 覆盖的查询结果。
            IsCurrent: property.IsDirect ? null : diagnostic.IsOverriddenCurrentValue);

        var binding = new AgentBindingInfo(
            Presence: expression is null ? PresenceNotObserved : PresenceExpression,
            // 三个目标版本都没有可跨版本的公开运行状态证据。
            Status: AgentDiagnosticLabels.Unknown,
            Description: DescribeDescription(request.Property, expression),
            Path: AgentDiagnosticLabels.Unknown,
            Mode: AgentDiagnosticLabels.Unknown,
            Trigger: AgentDiagnosticLabels.Unknown,
            Source: BuildSource(element, request),
            Declaration: null);

        return new AgentBindingDiagnosticResult(
            request.NodeId, element.GetType().FullName ?? element.GetType().Name, request.Property,
            value, binding, ValidationIssues(element, request.Property),
            DataContextProbe: BuildProbe(element, request));
    }

    public AgentBindingUpdateResult UpdateBinding(AgentBindingUpdateRequest request)
    {
        var element = _registry.Get(request.NodeId);
        // 失效目标校验：控件移除或窗口关闭后节点仍可解析，但已不在视觉树上，更新必须拒绝。
        if (!element.IsAttachedToVisualTree())
            throw new AgentOperationException(AgentOutcome.Rejected, "节点已脱离视觉树，无法更新绑定。");
        var property = ResolveProperty(element, request.Property);
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        if (expression is null)
            throw new AgentOperationException(AgentOutcome.Rejected,
                "未观察到绑定表达式，无法请求更新（更高优先级条目可能遮挡表达式；请先核对属性与绑定状态）。");

        var methodName = request.Direction switch
        {
            "source" => nameof(BindingExpressionBase.UpdateSource),
            "target" => nameof(BindingExpressionBase.UpdateTarget),
            _ => throw new AgentOperationException(AgentOutcome.Rejected, "direction 必须明确为 source 或 target。"),
        };

        // 只用公开方法元数据判断 override：基类方法体为空，表达式类型未覆盖时请求必然无效。
        // 不依据内部类型名、版本或私有成员门控。
        var method = expression.GetType().GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance);
        if (method is null || method.DeclaringType == typeof(BindingExpressionBase))
            throw new AgentOperationException(AgentOutcome.Unsupported,
                $"该绑定表达式未覆盖公开 {methodName}（基类实现为空），更新请求不会生效。");

        var before = InspectBinding(new AgentBindingRequest(request.NodeId, request.Property));
        IReadOnlyList<string> logEvidence;
        try
        {
            // 显式更新作用域内只读捕获框架绑定日志（级别 + 模板失败位置）；模式可能使调用成为空操作，
            // 因此只承诺已请求，模式仍 Unknown。
            logEvidence = AvaloniaBindingLogCapture.CaptureAround(element, property, () =>
            {
                if (request.Direction == "source") expression.UpdateSource();
                else expression.UpdateTarget();
            });
        }
        catch (Exception ex)
        {
            // 业务异常带类型与可读取的有界消息；应用覆写的 Message getter 不调用。
            throw new AgentOperationException(AgentOutcome.Failed,
                $"更新请求执行失败：{AgentExceptionText.Format(ex)}");
        }

        var observation = request.Direction == "source"
            ? "已调用公开 BindingExpressionBase.UpdateSource()（仅承诺已请求；绑定模式可能使其为空操作，模式无公开证据仍为 Unknown；源侧效果请以独立读数核验）。"
            : "已调用公开 BindingExpressionBase.UpdateTarget()（仅承诺已请求；目标侧效果请以独立读数核验）。";
        var after = InspectBinding(new AgentBindingRequest(request.NodeId, request.Property));
        return new AgentBindingUpdateResult(request.Direction, observation, before, after, AgentOutcome.Dispatched,
            logEvidence.Count == 0 ? null : logEvidence);
    }

    public AgentPropertyObservation StartPropertyWatch(AgentPropertyWatchRequest request)
    {
        var element = _registry.Get(request.NodeId);
        var property = ResolveProperty(element, request.Property);
        return StartObservation(element, property, request.Property, request.NodeId);
    }

    /// <summary>
    /// 属性变化观察的公共建立路径（Phase 01 属性观察与 Phase 02 DataContext 观察共用）：
    /// 脱树拒绝、脱树即同步退订、退订经 Core 投递回 UI 线程。
    /// </summary>
    private AgentPropertyObservation StartObservation(
        Visual element, AvaloniaProperty property, string label, int nodeId)
    {
        if (!element.IsAttachedToVisualTree())
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"节点 {nodeId} 已脱离视觉树，无法开始属性观察。");

        var current = CaptureValue(label, element.GetDiagnostic(property).Value);
        var observation = new AgentPropertyObservation(nodeId, label, current);

        // 清理路径只经弱引用回到控件：观察结束后待调度的退订不再额外持有控件。
        var weak = new WeakReference<Visual>(element);

        void OnChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != property) return;
            // 观察结束后立即跳过，不再读取值。
            if (observation.Completion.IsCompleted) return;
            if (sender is not Visual visual)
            {
                observation.Record(current, current, label);
                return;
            }
            var updated = CaptureValue(label, e.NewValue);
            observation.Record(current, updated, label);
            current = updated;
        }

        void Detach(Visual visual)
        {
            visual.PropertyChanged -= OnChanged;
            visual.DetachedFromVisualTree -= OnDetached;
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            // 脱树即同步退订，不等 IPC finally 的清理投递。
            if (weak.TryGetTarget(out var visual)) Detach(visual);
            observation.End("Detached");
        }

        element.PropertyChanged += OnChanged;
        element.DetachedFromVisualTree += OnDetached;
        // 退订由 Core 的 IPC finally 投递到 UI 线程执行（ReleaseObservationAsync → RunOnUiAsync）。
        observation.SetCleanup(() =>
        {
            if (weak.TryGetTarget(out var visual)) Detach(visual);
        });
        return observation;
    }

    private static AvaloniaProperty ResolveProperty(AvaloniaObject element, string name)
    {
        if (name.Contains('.', StringComparison.Ordinal))
            throw new AgentOperationException(AgentOutcome.Rejected,
                "属性名不支持带点的附加属性路径，请使用注册属性名。");
        return AvaloniaPropertyRegistry.Instance.FindRegistered(element, name)
            ?? throw new AgentOperationException(AgentOutcome.Rejected,
                $"节点没有名为 {name} 的注册属性（区分大小写，须与框架注册名一致）。");
    }

    /// <summary>
    /// 值摘要：UnsetValue 与已核实的框架颜色走可读形态；
    /// 其余交给 Core Capture（未知类型只报类型名，不调用任意业务 ToString）。
    /// </summary>
    private static AgentDiagnosticValue CaptureValue(string label, object? value)
    {
        if (ReferenceEquals(value, AvaloniaProperty.UnsetValue)) return UnsetDiagnostic;
        if (value is not null && TryFrameworkColor(value, out var type, out var text))
            return new AgentDiagnosticValue(AgentDiagnosticLabels.Scalar, type, AgentDiagnosticValues.Describe(label, text));
        return AgentDiagnosticValues.Capture(label, value);
    }

    /// <summary>
    /// 只识别已核对的框架颜色实现（Color、SolidColorBrush、ImmutableSolidColorBrush）：
    /// 不泛化到任意 ISolidColorBrush 实现（可能走用户自定义 getter），不调用业务 ToString。
    /// </summary>
    private static bool TryFrameworkColor(object value, out string type, out string text)
    {
        switch (value)
        {
            case Color color:
                type = "Avalonia.Media.Color";
                text = FormatColor(color);
                return true;
            case SolidColorBrush brush:
                type = "Avalonia.Media.SolidColorBrush";
                text = FormatColor(brush.Color);
                return true;
            case ImmutableSolidColorBrush brush:
                type = "Avalonia.Media.Immutable.ImmutableSolidColorBrush";
                text = FormatColor(brush.Color);
                return true;
            default:
                type = "";
                text = "";
                return false;
        }
    }

    private static string FormatColor(Color color)
        => FormattableString.Invariant($"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}");

    private static AgentDiagnosticValue CaptureBase(
        AvaloniaObject element, AvaloniaProperty property, string label)
    {
        var baseValue = element.GetBaseValue(property);
        return ReferenceEquals(baseValue, AvaloniaProperty.UnsetValue)
            ? UnsetDiagnostic
            : CaptureValue(label, baseValue);
    }

    private static AgentDiagnosticValue CaptureLocal(
        AvaloniaProperty property, string label, BindingExpressionBase? expression,
        AvaloniaPropertyValue diagnostic)
    {
        // Direct 属性的 GetDiagnostic 恒报 LocalValue（框架约定值），不构成本地 setter 证据。
        if (property.IsDirect) return AgentDiagnosticValues.Unknown;
        // SetCurrentValue 覆盖期间，当前值与本地值无法用公开 API 分开。
        if (diagnostic.IsOverriddenCurrentValue) return AgentDiagnosticValues.Unknown;
        if (diagnostic.Priority == BindingPriority.Animation) return AgentDiagnosticValues.Unknown;
        if (diagnostic.Priority != BindingPriority.LocalValue)
            // 有效值来自更低优先级（样式/模板/继承/未设置）：同优先级下本地值不可能生效。
            return UnsetDiagnostic;
        // 有表达式时该 LocalValue 优先级条目可能是表达式发布值，不能归为本地值。
        return expression is null ? CaptureValue(label, diagnostic.Value) : AgentDiagnosticValues.Unknown;
    }

    private static string? DescribeDescription(
        string label, BindingExpressionBase? expression)
    {
        // 没有表达式就没有框架描述。
        if (expression is not IDescription description || description.Description is not { } text) return null;
        return AgentDiagnosticValues.Describe(label, text);
    }

    private static AgentBindingSourceInfo BuildSource(
        AvaloniaObject element, AgentBindingRequest request)
    {
        var styled = element as StyledElement;
        var dataContextDiagnostic = styled?.GetDiagnostic(StyledElement.DataContextProperty);
        return new AgentBindingSourceInfo(
            // 表达式未观察到不代表不存在（可能被更高优先级条目遮挡）：源类型保持 Unknown。
            Kind: AgentDiagnosticLabels.Unknown,
            DataContext: CaptureValue(AgentDiagnosticLabels.DataContext, styled?.DataContext),
            DataContextPriority: dataContextDiagnostic?.Priority.ToString() ?? AgentDiagnosticLabels.Unknown,
            // 三个目标版本没有公开 API 能解析运行中的实际源对象：保持 Unknown，
            // DataContext 只是控件属性读数，与实际源严格分开。
            ActualSource: AgentDiagnosticValues.Unknown,
            ResolvedOwner: AgentDiagnosticValues.Unknown,
            ResolvedMember: null,
            SourceValue: AgentDiagnosticValues.Unknown,
            ReadEvidence: request.ReadSourceValue
                ? "已按请求尝试读取源，但没有公开 API 能解析实际绑定源对象；未对业务 CLR 属性做任何读取，DataContext 读数不作为源证据。"
                : null);
    }

    private static IReadOnlyList<AgentValidationIssue> ValidationIssues(
        AvaloniaObject element, string label)
    {
        if (element is not Control control) return [];
        try
        {
            // Avalonia 按控件公开验证错误，无法按属性归因：Scope=Control；任意业务对象只取类型名，不调用 ToString。
            var issues = DataValidationErrors.GetErrors(control)?
                .Select(error => error switch
                {
                    null => null,
                    DataValidationException exception => AgentDiagnosticValues.Describe(label, exception.Message),
                    Exception exception => AgentDiagnosticValues.Describe(label, exception.Message),
                    string text => AgentDiagnosticValues.Describe(label, text),
                    _ => error.GetType().FullName,
                })
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .Take(MaxValidationIssues)
                .Select(message => new AgentValidationIssue("Control", "DataValidation", message))
                .ToList();
            return issues ?? [];
        }
        catch (Exception) { return []; }
    }

    private static AgentClrPathEvidence? BuildProbe(
        AvaloniaObject element, AgentBindingRequest request)
    {
        if (request.DataContextPath is null) return null;
        // 显式路径只对节点当前 DataContext 做独立 CLR 探测：证据独立，不改变绑定 ActualSource/Path 的 Unknown。
        return AgentClrPathReader.Read(
            (element as StyledElement)?.DataContext, request.DataContextPath);
    }
}
