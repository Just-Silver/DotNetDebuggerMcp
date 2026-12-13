using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

public sealed partial class WpfAgentTarget
{
    public AgentBindingDiagnosticResult InspectBinding(AgentBindingRequest request)
    {
        var element = _registry.Get(request.NodeId);
        var property = ResolveDiagnosticProperty(element, request.Property).DependencyProperty;
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        var context = GetDiagnosticContext(element);
        var info = DescribeDiagnosticBinding(expression, context, element, property, request.ReadSourceValue);
        var probe = request.DataContextPath is { } path ? AgentClrPathReader.Read(context.Value, path) : null;
        return new(request.NodeId, element.GetType().FullName ?? element.GetType().Name, property.Name,
            GetDiagnosticPropertyValue(element, property), info,
            GetDiagnosticValidation(element, expression, property.Name), DataContextProbe: probe);
    }

    public AgentBindingUpdateResult UpdateBinding(AgentBindingUpdateRequest request)
    {
        var node = _registry.Get(request.NodeId);
        if (PresentationSource.FromDependencyObject(node) is null)
            throw new AgentOperationException(AgentOutcome.Rejected, "节点已脱离视觉根，无法更新绑定。");
        var property = ResolveDiagnosticProperty(node, request.Property).DependencyProperty;
        var expression = BindingOperations.GetBindingExpressionBase(node, property);
        if (expression is not BindingExpression simple)
            throw new AgentOperationException(expression is null ? AgentOutcome.Rejected : AgentOutcome.Unsupported,
                expression is null ? "该属性没有绑定。" : "当前显式更新仅支持单一 WPF Binding。");
        if (simple.Status is BindingStatus.Detached or BindingStatus.Unattached)
            throw new AgentOperationException(AgentOutcome.Rejected, "该绑定尚未附着或已脱离目标属性。");
        var source = request.Direction switch
        {
            "source" => true,
            "target" => false,
            _ => throw new AgentOperationException(AgentOutcome.Rejected, "direction 必须明确为 source 或 target。"),
        };
        var mode = EffectiveDiagnosticMode(simple.ParentBinding, property.GetMetadata(node));
        if (source && mode is not (BindingMode.TwoWay or BindingMode.OneWayToSource)
            || !source && mode is BindingMode.OneWayToSource)
            throw new AgentOperationException(AgentOutcome.Unsupported, $"绑定模式 {mode} 不支持此更新方向。");
        var inspect = new AgentBindingRequest(request.NodeId, property.Name);
        var before = InspectBinding(inspect);
        try
        {
            if (source) simple.UpdateSource();
            else simple.UpdateTarget();
        }
        catch (Exception ex)
        {
            throw new AgentOperationException(AgentOutcome.Failed,
                $"框架更新调用抛出 {AgentExceptionText.Format(ex)}。");
        }
        var after = InspectBinding(inspect);
        return new(request.Direction, source ? "调用 UpdateSource 已返回。" : "调用 UpdateTarget 已返回。", before, after);
    }

    public AgentPropertyObservation StartPropertyWatch(AgentPropertyWatchRequest request)
        => StartObservation(request.NodeId, request.Property);

    private AgentPropertyObservation StartObservation(int nodeId, string property)
    {
        var element = _registry.Get(nodeId);
        if (element is not IInputElement input || PresentationSource.FromDependencyObject(element) is null)
            throw new AgentOperationException(AgentOutcome.Rejected, "节点没有可观察的 WPF 视觉根。");
        var descriptor = ResolveDiagnosticProperty(element, property);
        var dp = descriptor.DependencyProperty;
        var current = ReadDiagnosticValue(element, dp);
        var observation = new AgentPropertyObservation(nodeId, dp.Name, current);
        var weak = new WeakReference<DependencyObject>(element);

        void Changed(object? sender, EventArgs args)
        {
            if (sender is not DependencyObject target || observation.Completion.IsCompleted) return;
            var updated = ReadDiagnosticValue(target, dp);
            observation.Record(current, updated);
            current = updated;
        }

        void SourceChanged(object sender, SourceChangedEventArgs args)
        {
            if (args.NewSource is not null) return;
            observation.End("Detached");
        }

        void RemoveHandlers()
        {
            if (!weak.TryGetTarget(out var target) || target is not IInputElement attached) return;
            // 两步独立尝试：第一步抛出也必须解除第二步；首个失败交由 Core 保留清理所有权后重试。
            Exception? failure = null;
            try { descriptor.RemoveValueChanged(target, Changed); }
            catch (Exception ex) { failure = ex; }
            try { PresentationSource.RemoveSourceChangedHandler(attached, SourceChanged); }
            catch (Exception ex) { failure ??= ex; }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        }

        observation.SetCleanup(RemoveHandlers);
        descriptor.AddValueChanged(element, Changed);
        try { PresentationSource.AddSourceChangedHandler(input, SourceChanged); }
        catch
        {
            descriptor.RemoveValueChanged(element, Changed);
            throw;
        }
        return observation;
    }

    private static DependencyPropertyDescriptor ResolveDiagnosticProperty(DependencyObject element, string name)
    {
        var type = element.GetType();
        return DependencyPropertyDescriptor.FromName(name, type, type)
            ?? throw new AgentOperationException(AgentOutcome.Rejected, "目标上没有该名称的可检查依赖属性。");
    }

    private static AgentDiagnosticValue ReadDiagnosticValue(DependencyObject target, DependencyProperty property)
        => CaptureDiagnosticValue(property.Name, target.GetValue(property));

    private static AgentPropertyValueInfo GetDiagnosticPropertyValue(DependencyObject element, DependencyProperty property)
    {
        var source = DependencyPropertyHelper.GetValueSource(element, property);
        var effective = element.GetValue(property);
        var unanimated = element switch
        {
            UIElement visual => visual.GetAnimationBaseValue(property),
            ContentElement content => content.GetAnimationBaseValue(property),
            Animatable animatable => animatable.GetAnimationBaseValue(property),
            _ => source.IsAnimated ? DependencyProperty.UnsetValue : effective,
        };
        return new(CaptureDiagnosticValue(property.Name, effective),
            CaptureDiagnosticValue(property.Name, unanimated),
            CaptureDiagnosticValue(property.Name, element.ReadLocalValue(property)),
            source.BaseValueSource.ToString(), source.IsExpression, source.IsAnimated, source.IsCoerced, source.IsCurrent);
    }

    private static AgentBindingInfo DescribeDiagnosticBinding(BindingExpressionBase? expression,
        (object? Value, string Priority) context, DependencyObject target, DependencyProperty property, bool read)
    {
        var unknownSource = new AgentBindingSourceInfo("Unknown", CaptureDiagnosticValue("DataContext", context.Value),
            context.Priority, AgentDiagnosticValues.Unknown, AgentDiagnosticValues.Unknown, null, AgentDiagnosticValues.Unknown);
        if (expression is not BindingExpression simple)
            return new(expression is null ? "NotObserved" : "Expression", expression?.Status.ToString() ?? "Unknown",
                expression?.GetType().Name, null, null, null, unknownSource);

        var binding = simple.ParentBinding;
        var path = ProtectDiagnosticPath(binding.Path?.Path);
        var origin = BindingSourceKind(binding, simple.DataItem, context.Value);
        var owner = simple.ResolvedSource;
        var member = simple.ResolvedSourcePropertyName;
        var source = unknownSource with
        {
            Kind = origin,
            ActualSource = CaptureDiagnosticValue("Source", simple.DataItem),
            ResolvedOwner = CaptureDiagnosticValue("Source", owner),
            ResolvedMember = ProtectDiagnosticPath(member),
        };
        if (read) source = ReadDiagnosticSource(source, simple);

        var metadata = property.GetMetadata(target);
        return new("Expression", simple.Status.ToString(), nameof(BindingExpression), path,
            EffectiveDiagnosticMode(binding, metadata).ToString(), EffectiveDiagnosticTrigger(binding, metadata).ToString(),
            source, DiagnosticDeclaration(binding, property.Name));
    }

    private static AgentBindingSourceInfo ReadDiagnosticSource(AgentBindingSourceInfo source, BindingExpression expression)
    {
        var terminal = expression.ResolvedSourcePropertyName;
        var path = expression.ParentBinding.Path?.Path;
        var entity = expression.DataItem;
        if (expression.ResolvedSource is { } owner && !string.IsNullOrEmpty(terminal))
        {
            entity = owner;
            path = terminal;
        }
        if (string.IsNullOrEmpty(path) || path == ".")
            return source with { SourceValue = CaptureDiagnosticValue("Source", entity), ReadEvidence = "框架提供的数据项。" };
        var read = AgentClrPathReader.Read(entity, path);
        var detail = read.SegmentIndex is { } position ? $"（第 {position} 段 {read.Segment}）" : "";
        return source with { SourceValue = read.Value, ReadEvidence = $"独立 CLR 读取 {read.State}{detail}。" };
    }

    private static Dictionary<string, string> DiagnosticDeclaration(Binding binding, string label)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Mode"] = binding.Mode.ToString(), ["UpdateSourceTrigger"] = binding.UpdateSourceTrigger.ToString(),
            ["ValidatesOnExceptions"] = binding.ValidatesOnExceptions.ToString(),
            ["ValidatesOnDataErrors"] = binding.ValidatesOnDataErrors.ToString(),
            ["ValidatesOnNotifyDataErrors"] = binding.ValidatesOnNotifyDataErrors.ToString(),
            ["NotifyOnValidationError"] = binding.NotifyOnValidationError.ToString(),
        };
        Add("XPath", ProtectDiagnosticPath(binding.XPath));
        Add("ElementName", ProtectDiagnosticPath(binding.ElementName));
        Add("RelativeSource", binding.RelativeSource?.Mode.ToString());
        Add("AncestorType", binding.RelativeSource?.AncestorType?.FullName);
        Add("Converter", binding.Converter?.GetType().FullName);
        Add("ConverterCulture", binding.ConverterCulture?.Name);
        Add("ConverterParameter", CaptureDiagnosticValue(label, binding.ConverterParameter).Value);
        Add("FallbackValue", CaptureDiagnosticValue(label, binding.FallbackValue).Value);
        Add("TargetNullValue", CaptureDiagnosticValue(label, binding.TargetNullValue).Value);
        Add("StringFormat", binding.StringFormat);
        return data;

        void Add(string key, string? value)
        {
            if (value is not null) data[key] = AgentDiagnosticValues.Describe(label, value)!;
        }
    }

    private static IReadOnlyList<AgentValidationIssue> GetDiagnosticValidation(DependencyObject element,
        BindingExpressionBase? expression, string property)
        => Validation.GetErrors(element).Take(20).Select(error =>
        {
            var sameBinding = expression is not null && ReferenceEquals(expression, error.BindingInError);
            return new AgentValidationIssue(sameBinding ? "Property" : "Control",
                error.RuleInError?.GetType().Name ?? error.Exception?.GetType().Name ?? "Validation",
                sameBinding ? AgentDiagnosticValues.Describe(property, error.ErrorContent as string) : null);
        }).ToArray();

    private static string BindingSourceKind(Binding binding, object? item, object? context)
    {
        if (binding.RelativeSource is { } relative) return relative.Mode.ToString();
        if (!string.IsNullOrEmpty(binding.ElementName)) return "ElementName";
        if (binding.Source is not null) return "ExplicitSource";
        return item is not null && ReferenceEquals(item, context) ? AgentDiagnosticLabels.DataContext : AgentDiagnosticLabels.Unknown;
    }

    private static (object? Value, string Priority) GetDiagnosticContext(DependencyObject element)
        => element is FrameworkElement or FrameworkContentElement
            ? (element.GetValue(FrameworkElement.DataContextProperty),
               DependencyPropertyHelper.GetValueSource(element, FrameworkElement.DataContextProperty).BaseValueSource.ToString())
            : (null, AgentDiagnosticLabels.Unknown);

    private static BindingMode EffectiveDiagnosticMode(Binding binding, PropertyMetadata metadata)
        => binding.Mode != BindingMode.Default ? binding.Mode
            : metadata is FrameworkPropertyMetadata { BindsTwoWayByDefault: true } ? BindingMode.TwoWay : BindingMode.OneWay;

    private static UpdateSourceTrigger EffectiveDiagnosticTrigger(Binding binding, PropertyMetadata metadata)
        => binding.UpdateSourceTrigger != UpdateSourceTrigger.Default ? binding.UpdateSourceTrigger
            : metadata is FrameworkPropertyMetadata framework ? framework.DefaultUpdateSourceTrigger : UpdateSourceTrigger.PropertyChanged;

    private static string? ProtectDiagnosticPath(string? value)
    {
        if (value is null || value.Length > AgentProtocol.MaxDiagnosticPathChars) return null;
        if (value.IndexOfAny(['\'', '"']) >= 0) return null;
        if (value.Contains('[') && !Regex.IsMatch(value, @"\A(?:[\p{L}\p{Nd}_.]|\[[0-9]+\])+\z")) return null;
        return AgentDiagnosticValues.Describe(null, value);
    }

    private static AgentDiagnosticValue CaptureDiagnosticValue(string label, object? value)
    {
        if (ReferenceEquals(value, DependencyProperty.UnsetValue)) return new("Unset");
        return value switch
        {
            SolidColorBrush brush => new(AgentDiagnosticLabels.Scalar, typeof(SolidColorBrush).FullName, brush.Color.ToString()),
            Color color => new(AgentDiagnosticLabels.Scalar, typeof(Color).FullName, color.ToString()),
            _ => AgentDiagnosticValues.Capture(label, value),
        };
    }
}
