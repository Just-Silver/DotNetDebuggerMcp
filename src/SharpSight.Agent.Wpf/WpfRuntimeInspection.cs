using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

/// <summary>
/// Phase02 运行时对象诊断：控件对象入口、DataContext 证据、命令槽发现与执行。
/// 默认命令检查与树枚举只读依赖属性元数据与公开 DP 值，不执行业务 getter；
/// 非 DP 命令属性仅在 Core 按显式名字接线的主动路径中读取一次；
/// 调用机制与 ui_action verb=command 共用，RoutedCommand 不做隐式键盘焦点回退。
/// </summary>
public sealed partial class WpfAgentTarget : IAgentRuntimeInspectionTarget
{
    // ===== 对象入口 =====

    /// <summary>控件自身的 CLR 对象（自定义控件入口发现）；DataContext 只经 GetRuntimeDataContext 的 Context 进入。</summary>
    public AgentFrameworkObject GetRuntimeObject(int nodeId)
    {
        var element = _registry.Get(nodeId);
        return new AgentFrameworkObject(element);
    }

    // ===== DataContext =====

    public AgentFrameworkDataContext GetRuntimeDataContext(int nodeId)
    {
        var element = _registry.Get(nodeId);
        if (element is not (FrameworkElement or FrameworkContentElement))
            return new AgentFrameworkDataContext(
                new AgentFrameworkObject(element),
                null, AgentDiagnosticLabels.Unknown, UnknownDataContextEvidence());

        // FCE.DataContextProperty 经 AddOwner 共享 FrameworkElement 的同一实例。
        var property = FrameworkElement.DataContextProperty;
        var context = element.GetValue(property);
        var evidence = GetDiagnosticPropertyValue(element, property);
        var parent = NearestContextAncestor(element);
        var parentContext = parent is null ? null : parent.GetValue(property);
        return new AgentFrameworkDataContext(
            new AgentFrameworkObject(element),
            context, evidence.Priority, evidence,
            parent is null ? null : _registry.IdOf(parent), parentContext,
            DescribeParentContext(parent, context, parentContext));
    }

    private static AgentPropertyValueInfo UnknownDataContextEvidence()
        => new(AgentDiagnosticValues.Unknown, AgentDiagnosticValues.Unknown, AgentDiagnosticValues.Unknown,
            AgentDiagnosticLabels.Unknown);

    private static DependencyObject? NearestContextAncestor(DependencyObject element)
    {
        foreach (var node in SelfAndAncestors(element))
        {
            if (ReferenceEquals(node, element)) continue;
            if (node is FrameworkElement or FrameworkContentElement) return node;
        }
        return null;
    }

    /// <summary>父级身份比较证据：只用引用关系与元素类型，不读上下文内容。</summary>
    /// <summary>父级身份比较证据：只用引用关系与元素类型，不读上下文内容。</summary>
    private static string? DescribeParentContext(DependencyObject? parent, object? context, object? parentContext)
        => parent is null ? null
            : $"父级 {parent.GetType().Name}：" + (context is null
                ? parentContext is null ? "与本级上下文均为空"
                    : "本级上下文为空、父级非空"
                : ReferenceEquals(context, parentContext) ? "与本级上下文为同一对象"
                : parentContext is null ? "本级上下文非空、父级为空"
                : "与本级上下文为不同对象");

    // ===== 命令槽 =====

    /// <summary>命令候选（纯元数据，不读实例值）：ICommand 依赖属性及同名 Parameter/Target。</summary>
    private sealed record CommandCandidate(string Name, DependencyProperty Command,
        DependencyProperty? Parameter, DependencyProperty? Target);

    /// <summary>已确认槽：候选 + 当前值证据；ParameterKnown 表示同槽是否存在公开参数证据。</summary>
    private sealed record ConfirmedCommandSlot(string Name, ICommand Command, object? Parameter,
        IInputElement? Target, string TargetEvidence, bool ParameterKnown);

    /// <summary>
    /// 类型级命令候选（纯元数据，不读实例值）：ICommand 依赖属性及同名 Parameter/Target。
    /// 每次调用现算、不设缓存——避免在任何锁内执行业务/框架反射静态值读取，也无界缓存增长问题。
    /// </summary>
    private static IReadOnlyList<CommandCandidate> CommandCandidates(Type type)
    {
        var related = new Dictionary<string, DependencyProperty>(StringComparer.Ordinal);
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            foreach (var field in current.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (field.FieldType != typeof(DependencyProperty) || field.GetValue(null) is not DependencyProperty dp)
                    continue;
                if (dp.PropertyType == typeof(ICommand)
                    || dp.Name.EndsWith("Parameter", StringComparison.Ordinal)
                    || dp.Name.EndsWith("Target", StringComparison.Ordinal))
                    related.TryAdd(dp.Name, dp);
            }
        }

        var candidates = new List<CommandCandidate>();
        foreach (var (name, dp) in related)
            if (dp.PropertyType == typeof(ICommand))
                candidates.Add(new CommandCandidate(name, dp,
                    related.GetValueOrDefault(name + "Parameter"), related.GetValueOrDefault(name + "Target")));
        return candidates;
    }

    /// <summary>非 DP 的公开 ICommand 属性（只取元数据，不执行 getter）；DP 同名属性已由候选覆盖。每次调用现算、不设缓存。</summary>
    private static IReadOnlyList<PropertyInfo> NonDpCommandProperties(Type type)
    {
        var dependencyProperties = new HashSet<string>(
            CommandCandidates(type).Select(candidate => candidate.Name), StringComparer.Ordinal);
        var properties = new List<PropertyInfo>();
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            foreach (var property in current.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (property.PropertyType == typeof(ICommand) && property.GetIndexParameters().Length == 0
                    && dependencyProperties.Add(property.Name))
                    properties.Add(property);
        }
        return properties;
    }

    /// <summary>默认路径只读框架（DP）槽：不遍历、不执行任何 CLR 属性 getter。</summary>
    private static List<ConfirmedCommandSlot> FindFrameworkCommandSlots(DependencyObject element)
    {
        var slots = new List<ConfirmedCommandSlot>();
        foreach (var candidate in CommandCandidates(element.GetType()))
        {
            // 候选存在但 DP 当前无值不构成已确认槽；命令与参数只读公开 DP，不执行业务 getter。
            if (element.GetValue(candidate.Command) is not ICommand command) continue;
            var parameterDp = candidate.Parameter;
            var parameter = parameterDp is { } readParameter ? element.GetValue(readParameter) : null;
            var explicitTarget = candidate.Target is { } targetDp
                && typeof(IInputElement).IsAssignableFrom(targetDp.PropertyType)
                ? element.GetValue(targetDp) as IInputElement
                : null;
            // RoutedCommand 缺显式目标时以控件自身为默认路由起点（与 ui_action verb=command 一致）。
            var target = command is RoutedCommand ? explicitTarget ?? element as IInputElement : null;
            slots.Add(new ConfirmedCommandSlot(candidate.Name, command, parameter, target,
                TargetEvidenceOf(command, explicitTarget, element),
                ParameterKnown: parameterDp is not null));
        }
        return slots;
    }

    /// <summary>
    /// 显式命令名的主动路径：仅读取该名字对应的非 DP 命令属性一次（Core 只在
    /// name+canExecute 或 name+prepareExecution 时接线，票据重核使用同一名字）。
    /// </summary>
    private static bool TryAddExplicitPropertySlot(DependencyObject element, string propertyName,
        List<ConfirmedCommandSlot> slots, Action? beforeGetter)
    {
        if (slots.Any(slot => string.Equals(slot.Name, propertyName, StringComparison.Ordinal)))
            return false;   // 名字命中框架槽：无需属性求值
        var property = NonDpCommandProperties(element.GetType())
            .FirstOrDefault(item => string.Equals(item.Name, propertyName, StringComparison.Ordinal));
        if (property is null)
            return false;
        beforeGetter?.Invoke();
        if (!TryReadCommandProperty(property, element, out var command))
            return false;
        var target = command is RoutedCommand ? element as IInputElement : null;
        slots.Add(new ConfirmedCommandSlot(propertyName, command, null, target,
            TargetEvidenceOf(command, null, element),
            ParameterKnown: false));
        return true;
    }

    private static bool TryReadCommandProperty(PropertyInfo property, DependencyObject element, out ICommand command)
    {
        command = null!;
        try
        {
            if (property.GetValue(element) is ICommand found)
            {
                command = found;
                return true;
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException)
            && (ex is not TargetInvocationException { InnerException: OutOfMemoryException or AccessViolationException }))
        {
            // getter 抛异常：该候选不可读，不构成已确认槽，也不把异常暴露给调用方。
        }
        return false;
    }

    private static string TargetEvidenceOf(ICommand command, IInputElement? explicitTarget, DependencyObject element)
        => command is not RoutedCommand ? "NotApplicable"
            : explicitTarget is not null ? "ExplicitCommandTarget"
            : element is IInputElement ? "ElementDefaultTarget"
            : "NoRoutingTarget";

    /// <summary>默认命令检查：只读框架（DP）槽，不触发任何 CLR 属性求值。</summary>
    public IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId)
        => DescribeRuntimeCommands(nodeId, null);

    /// <summary>
    /// 显式命令名的主动路径：除框架槽外，仅按名字对对应非 DP 命令属性做一次求值读取。
    /// Core 只在用户显式 name+canExecute 或 name+prepareExecution 时接线；票据重核使用同一名字。
    /// </summary>
    public IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId, string? explicitPropertyName)
        => DescribeRuntimeCommands(nodeId, explicitPropertyName);

    public IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId, string explicitPropertyName, Action beforeGetter)
        => DescribeRuntimeCommands(nodeId, explicitPropertyName, beforeGetter);

    private IReadOnlyList<AgentFrameworkCommand> DescribeRuntimeCommands(int nodeId, string? explicitPropertyName,
        Action? beforeGetter = null)
    {
        var element = _registry.Get(nodeId);
        var slots = FindFrameworkCommandSlots(element);
        if (explicitPropertyName is { Length: > 0 } propertyName)
            TryAddExplicitPropertySlot(element, propertyName, slots, beforeGetter);
        var commands = new List<AgentFrameworkCommand>(slots.Count);
        foreach (var slot in slots)
            commands.Add(new AgentFrameworkCommand(slot.Name, element, slot.Command, slot.Parameter,
                slot.Target, slot.TargetEvidence, GetRuntimeCommandMechanism(slot.Command),
                slot.ParameterKnown));
        return commands;
    }

    /// <summary>与槽的 Mechanism 取同一稳定值：独立对象引用也能给出框架机制证据。</summary>
    public string GetRuntimeCommandMechanism(ICommand command)
        => command is RoutedCommand ? "RoutedCommand" : "ICommand";

    /// <summary>
    /// RoutedCommand 只承认 WPF 公开支持的路由目标类型（与 RoutedCommand 自身校验一致）；
    /// 缺目标时 CanExecute/准备执行返回 TargetUnsupported 且不出票据，杜绝隐式键盘焦点回退。
    /// </summary>
    public bool HasRuntimeCommandTarget(ICommand command, object? target)
        => command is not RoutedCommand || HasSupportedRoutingTarget(target);

    public object? GetRuntimeCommandAttachmentRoot(int nodeId)
        => CommandAttachmentRoot(_registry.Get(nodeId));

    public object? GetRuntimeRoutingAttachmentRoot(object target)
        => target is DependencyObject element ? CommandAttachmentRoot(element) : null;

    private static PresentationSource? CommandAttachmentRoot(DependencyObject element)
        => PresentationSource.FromDependencyObject(element);

    /// <summary>
    /// RoutedCommand 真正被调用的是公开两参 Execute/CanExecute（带路由目标）；
    /// 接口单参实现是键盘焦点回退路径，不作为执行证据。CommandBinding 业务 handler 只是候选，
    /// 无法从命令槽证明，不生成 handler token。普通 ICommand 复用与默认实现一致的接口映射。
    /// </summary>
    public MethodInfo? GetRuntimeCommandMethod(ICommand command, string method)
    {
        if (command is RoutedCommand)
        {
            if (method != nameof(RoutedCommand.Execute) && method != nameof(RoutedCommand.CanExecute))
                return null;
            return typeof(RoutedCommand).GetMethod(method, [typeof(object), typeof(IInputElement)]);
        }

        var map = command.GetType().GetInterfaceMap(typeof(ICommand));
        for (var index = 0; index < map.InterfaceMethods.Length; index++)
            if (map.InterfaceMethods[index].Name == method) return map.TargetMethods[index];
        return null;
    }

    public bool CanExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
        => QueryCommandCanExecute(command, parameter, target);

    public void ExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
        => InvokeCommand(command, parameter, target);

    public AgentPropertyObservation StartDataContextObservation(int nodeId)
        => StartObservation(nodeId, "DataContext");

    /// <summary>
    /// 树枚举用命令名：已确认 DP 槽 + 不读值的非 DP CLR 属性候选（候选只标注名字，不执行 getter）。
    /// </summary>
    private static IReadOnlyList<string>? CommandCandidateNames(DependencyObject element)
    {
        var names = new List<string>();
        foreach (var candidate in CommandCandidates(element.GetType()))
            if (element.GetValue(candidate.Command) is ICommand)
                names.Add(candidate.Name);
        var properties = NonDpCommandProperties(element.GetType());
        if (properties.Count > 0)
            names.AddRange(properties.Select(property => property.Name));
        return names.Count == 0 ? null : names;
    }
}
