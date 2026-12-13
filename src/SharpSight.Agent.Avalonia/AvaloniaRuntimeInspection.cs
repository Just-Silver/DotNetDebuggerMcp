using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Diagnostics;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

/// <summary>
/// Phase 02 运行时对象检查（<see cref="IAgentRuntimeInspectionTarget"/>）。只用 11.3.0/12.0.0/12.2.1
/// 共有公开 API，全部由 Core 经 <c>RunOnUiAsync</c> 调度到 UI 线程执行：
/// <list type="bullet">
/// <item>object-inspect/read/watch 按节点取控件本身的 CLR 对象；DataContext 业务对象从
/// data-context 返回的 Context 引用再检查（按节点的观察走 kind=datacontext →
/// <see cref="StartDataContextObservation"/>）。</item>
/// <item>值证据复用 Phase 01 公开来源（GetDiagnostic/GetBaseValue/表达式存在性）；
/// 父级比较读逻辑父链的公开 DataContext，与值来源（Source）分开报告。</item>
/// <item>命令槽读取走 <c>FindCommandSlots</c> 的公开 StyledProperty 值存储（不执行业务代码），
/// DirectProperty/自定义 CLR 槽只登记候选；CanExecute/Execute 是显式执行路径，直接转发命令实现。</item>
/// </list>
/// </summary>
public sealed partial class AvaloniaAgentTarget
{
    /// <summary>object-* 按节点取控件本身的 CLR 对象。</summary>
    public AgentFrameworkObject GetRuntimeObject(int nodeId)
    {
        var element = _registry.Get(nodeId);
        return new AgentFrameworkObject(element);
    }

    public AgentFrameworkDataContext GetRuntimeDataContext(int nodeId)
    {
        var element = _registry.Get(nodeId);
        var property = StyledElement.DataContextProperty;
        var label = AgentDiagnosticLabels.DataContext;
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        var diagnostic = element.GetDiagnostic(property);

        var valueEvidence = new AgentPropertyValueInfo(
            Effective: CaptureValue(label, diagnostic.Value),
            Base: CaptureBase(element, property, label),
            Local: CaptureLocal(property, label, expression, diagnostic),
            Priority: diagnostic.Priority.ToString(),
            // 表达式未观察到不代表不存在（可能被更高优先级条目遮挡）：保持 null。
            IsExpression: expression is not null ? true : null,
            IsAnimated: diagnostic.Priority == BindingPriority.Animation,
            IsCoerced: null,
            IsCurrent: diagnostic.IsOverriddenCurrentValue);

        var parent = element.Parent;
        var parentEvidence = parent is null ? null : ParentEvidenceOf(element, parent);
        return new AgentFrameworkDataContext(
            new AgentFrameworkObject(element),
            element.DataContext,
            DataContextSource(diagnostic, expression),
            valueEvidence,
            parent is null || !_registry.TryGetId(parent, out var parentId) ? null : parentId,
            parent?.DataContext,
            parentEvidence);
    }

    /// <summary>
    /// 只返回实际读取到的命令槽。仅发现候选（值不可安全读取）时返回空：
    /// 候选经树名录「（候选，未读取）」与控件对象元数据报告，发现阶段不读值、也不引导旧执行路径。
    /// </summary>
    public IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId)
    {
        var element = _registry.Get(nodeId);
        var slots = FindCommandSlots(element);
        var result = new List<AgentFrameworkCommand>(slots.Count);
        foreach (var slot in slots)
        {
            if (slot.IsCandidate || slot.Command is null) continue;
            result.Add(new AgentFrameworkCommand(
                slot.Name, element, slot.Command, slot.Parameter,
                Target: null,
                // 公开 ICommandSource 没有 CommandTarget 概念：普通 ICommand 无 Target，如实记 NotApplicable。
                TargetEvidence: "NotApplicable",
                Mechanism: "ICommand",
                // 没有可安全读取的公开参数属性 = 参数不可知：Core 要求显式参数形式，不擅自填空。
                ParameterKnown: slot.ParameterProperty is not null));
        }
        return result;
    }

    public object? GetRuntimeCommandAttachmentRoot(int nodeId)
        => CommandAttachmentRoot(_registry.Get(nodeId));

    private static TopLevel? CommandAttachmentRoot(Visual visual)
        => TopLevel.GetTopLevel(visual) is { PlatformImpl: not null } root ? root : null;

    public bool CanExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
        => command.CanExecute(parameter);

    public void ExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
        => command.Execute(parameter);

    public AgentPropertyObservation StartDataContextObservation(int nodeId)
    {
        var element = _registry.Get(nodeId);
        return StartObservation(element, StyledElement.DataContextProperty,
            AgentDiagnosticLabels.DataContext, nodeId);
    }

    /// <summary>
    /// 值来源标签：BindingPriority 名称（Inherited/LocalValue/Style/Template/Animation/Unset…）
    /// 加表达式存在标记；与父级对象比较（ParentEvidence）严格分开。
    /// </summary>
    private static string DataContextSource(AvaloniaPropertyValue diagnostic, BindingExpressionBase? expression)
        => expression is null
            ? diagnostic.Priority.ToString()
            : $"{diagnostic.Priority}+Expression";

    /// <summary>
    /// 父级证据：Avalonia 的 DataContext 沿逻辑父链继承（模板子元素的逻辑父级是模板宿主，
    /// Popup 子元素经 Popup 回到声明位置），公开 API 读不到 InheritanceParent，只报告所走链路。
    /// 窗口/已脱树节点没有逻辑父级 → null（Core 据此把比较记为 Unknown）。
    /// </summary>
    private static string ParentEvidenceOf(StyledElement element, StyledElement parent)
        => ReferenceEquals(parent, element.TemplatedParent) ? "TemplatedParent"
            : parent is Popup ? "PopupLogicalParent"
            : "LogicalParent";
}
