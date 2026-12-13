using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

public sealed partial class AvaloniaAgentTarget
{
    /// <summary>
    /// 命令槽。<c>CandidateReason</c> 非空 = 只登记候选（未读取值）：DirectProperty / 自定义 CLR
    /// 读取可能执行业务代码，发现路径不读，Command/Parameter 保持 null。
    /// </summary>
    internal sealed record CommandSlot(
        string Name, ICommand? Command, object? Parameter,
        AvaloniaProperty? CommandProperty = null, AvaloniaProperty? ParameterProperty = null,
        string? CandidateReason = null)
    {
        public bool IsCandidate => CandidateReason is not null;
    }

    public AgentActionResult Action(AgentActionRequest request)
        => Action(request, DateTime.MaxValue, CancellationToken.None);

    public AgentActionResult Action(AgentActionRequest request, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
            "请求在进入动作前已取消或超过绝对截止时间，未执行。");
        var element = _registry.Get(request.NodeId);
        var verb = (request.Verb ?? "").Trim().ToLowerInvariant();
        if (verb.Length == 0) throw new AgentOperationException(AgentOutcome.Rejected, "verb 不能为空。");
        EnsureOperable(element);
        if (NeedsForegroundChange(element, verb) && !request.AllowForegroundChange)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"{verb} 可能改变系统前台/键盘焦点或触发控件捕获；默认禁止。确需执行请显式传 allowForegroundChange=true。");

        if (verb == "windowstate") return SetWindowState(element, request);

        var result = verb switch
        {
            "invoke" => Invoke(element),
            "toggle" => Toggle(element),
            "select" => Select(element),
            "expand" => ExpandCollapse(element, expand: true),
            "collapse" => ExpandCollapse(element, expand: false),
            "focus" => FocusElement(element),
            "scroll" => Scroll(element, request),
            "scrollintoview" => ScrollIntoView(element),
            "command" => ExecuteCommand(element, request, deadlineUtc, cancellationToken),
            "raise-click" => RaiseClickEvent(element),
            _ => throw new AgentOperationException(AgentOutcome.Unsupported,
                $"当前 Agent 不支持 verb={request.Verb}。"),
        };

        return result with { State = StateOf(element) };
    }

    private AgentActionResult Invoke(Visual visual)
    {
        var peer = CreatePeer(visual as Control);
        if (peer?.GetProvider<IInvokeProvider>() is { } invoke)
        {
            invoke.Invoke();
            return new AgentActionResult("已调用 AutomationPeer.IInvokeProvider（操作已派发；业务完成请用 ui_get/ui_wait 验证）。",
                "peer:IInvokeProvider", null, AgentOutcome.Dispatched);
        }

        throw new AgentOperationException(AgentOutcome.Unsupported,
            "该控件没有 IInvokeProvider（AutomationPeer invoke 语义）。invoke 只使用控件/peer 语义，"
            + "不会回退到 ICommand、Click 事件或指针事件；请改用 command（执行命令）/ raise-click（仅派发 Click）。");
    }

    private AgentActionResult Toggle(Visual visual)
    {
        var peer = CreatePeer(visual as Control);
        if (peer?.GetProvider<IToggleProvider>() is { } toggle)
        {
            toggle.Toggle();
            return new AgentActionResult("已调用 AutomationPeer.IToggleProvider（操作已派发；状态请用 ui_get 验证）。",
                "peer:IToggleProvider", null, AgentOutcome.Dispatched);
        }
        // 直接改 IsChecked 是对象状态操作，不等价于 TogglePattern（不触发控件的切换语义/命令/事件）；
        // 标准 ToggleButton 均有 peer，无 peer 时明确 Unsupported，不保留属性降级。
        throw new AgentOperationException(AgentOutcome.Unsupported,
            "该控件不支持 toggle（无 TogglePattern）。Agent 不直接改 IsChecked 冒充切换。");
    }

    private AgentActionResult Select(Visual visual)
    {
        var peer = CreatePeer(visual as Control);
        if (peer?.GetProvider<ISelectionItemProvider>() is { } item)
        {
            item.Select();
            return new AgentActionResult("已调用 AutomationPeer.ISelectionItemProvider（操作已派发；状态请用 ui_get 验证）。",
                "peer:ISelectionItemProvider", null, AgentOutcome.Dispatched);
        }
        // 直接改 IsSelected 绕过 Selector/TreeView 的选择协调，不等价于 SelectionItemPattern。
        throw new AgentOperationException(AgentOutcome.Unsupported,
            "该控件不支持 select（无 SelectionItemPattern）。Agent 不直接改 IsSelected 冒充选择。");
    }

    private AgentActionResult ExpandCollapse(Visual visual, bool expand)
    {
        var peer = CreatePeer(visual as Control);
        if (peer?.GetProvider<IExpandCollapseProvider>() is { } provider)
        {
            if (expand) provider.Expand(); else provider.Collapse();
            return new AgentActionResult(expand ? "已调用 AutomationPeer.Expand（操作已派发）。" : "已调用 AutomationPeer.Collapse（操作已派发）。",
                "peer:IExpandCollapseProvider", null, AgentOutcome.Dispatched);
        }
        // 直接改 IsExpanded/IsSubMenuOpen 会绕过控件的展开交互（ComboBox 还会改焦点），不等价。
        throw new AgentOperationException(AgentOutcome.Unsupported,
            expand ? "该控件不支持 expand（无 ExpandCollapsePattern）。" : "该控件不支持 collapse（无 ExpandCollapsePattern）。");
    }

    private static AgentActionResult FocusElement(Visual visual)
    {
        if (visual is not Control control)
            throw new AgentOperationException(AgentOutcome.Unsupported, "该节点不是 Control，无法聚焦。");
        // 只调用一次 Focus()；失败即拒绝，不串联其它焦点 API 制造“看似成功”的结果。
        if (!control.Focus(NavigationMethod.Unspecified))
            throw new AgentOperationException(AgentOutcome.Rejected,
                "控件拒绝获得焦点（可能 Focusable=false 或未附加到活动窗口）。");
        return new AgentActionResult(
            "已请求应用内键盘焦点（会改变键盘焦点，可能影响用户当前输入；已由 allowForegroundChange 授权）。",
            "input:Focus", null, control.IsFocused ? AgentOutcome.Completed : AgentOutcome.Dispatched);
    }

    private static AgentActionResult Scroll(Visual visual, AgentActionRequest request)
    {
        var direction = (request.Direction ?? "").Trim().ToLowerInvariant();
        if (direction is not ("up" or "down"))
            throw new AgentOperationException(AgentOutcome.Rejected, $"direction 无效：{request.Direction}（可选 up / down）。");
        var lines = Math.Clamp(request.Lines <= 0 ? 3 : request.Lines, 1, 100);

        var peer = CreatePeer(visual as Control);
        if (peer?.GetProvider<IScrollProvider>() is { } provider)
        {
            var amount = direction == "up" ? ScrollAmount.SmallDecrement : ScrollAmount.SmallIncrement;
            var count = lines > 5 ? Math.Max(1, lines / 5) : lines;
            for (var i = 0; i < count; i++) provider.Scroll(ScrollAmount.NoAmount, amount);
            return new AgentActionResult(
                $"已请求滚动 {count} 次（small {(direction == "up" ? "decrement" : "increment")}；"
                + "每次步长由控件决定，不是固定行数。",
                "peer:IScrollProvider", null, AgentOutcome.Dispatched);
        }

        var viewer = ResolveScrollViewer(visual);
        for (var i = 0; i < lines; i++)
        {
            if (direction == "up") viewer.LineUp(); else viewer.LineDown();
        }
        return new AgentActionResult(
            $"已调用 ScrollViewer.{(direction == "up" ? "LineUp" : "LineDown")} {lines} 次"
            + "（步长由控件 small change 决定，不是固定行数；不派发滚轮事件，不改变焦点）。",
            "control:ScrollViewer", null, AgentOutcome.Dispatched);
    }

    private static AgentActionResult ScrollIntoView(Visual visual)
    {
        if (visual is Control control) control.BringIntoView();
        else throw new AgentOperationException(AgentOutcome.Unsupported, "该节点不是 Control，无法 BringIntoView。");
        return new AgentActionResult(
            "已请求滚入视野（BringIntoView；可能滚动祖先 ScrollViewer，不改变键盘焦点）。",
            "control:BringIntoView", null, AgentOutcome.Dispatched);
    }

    private AgentActionResult SetWindowState(Visual visual, AgentActionRequest request)
    {
        var state = (request.WindowState ?? "").Trim().ToLowerInvariant();
        if (state is not ("normal" or "maximized" or "minimized"))
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"windowstate 无效：{request.WindowState}（可选 normal / maximized / minimized）。");

        // 只作用于目标所属窗口；不得用无关的 MainWindow 替代（例如 Popup 内容没有 Window 祖先）。
        var window = visual as Window ?? WindowOf(visual)
            ?? throw new AgentOperationException(AgentOutcome.Rejected,
                "目标不在任何窗口内，windowstate 不适用（不会改用主窗口替代）；请对 Window 节点执行。");
        var wasMinimized = window.WindowState == WindowState.Minimized;
        // Avalonia 11 的字段是 StyledProperty，12 改为 DirectProperty；两者共享 AvaloniaProperty。
        var windowStateProperty = typeof(Window).GetField(nameof(Window.WindowStateProperty))?.GetValue(null) as AvaloniaProperty
            ?? throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Avalonia 未暴露 WindowStateProperty。");
        window.SetCurrentValue(windowStateProperty, state switch
        {
            "maximized" => WindowState.Maximized,
            "minimized" => WindowState.Minimized,
            _ => WindowState.Normal,
        });
        var note = state == "normal" && wasMinimized
            ? "（已还原最小化窗口；Avalonia 平台可能因此激活窗口，不属于零打扰路径）"
            : "";
        return new AgentActionResult($"已设置窗口状态 {state}{note}。", "window:WindowState", null, AgentOutcome.Completed);
    }

    private static AgentActionResult ExecuteCommand(Visual visual, AgentActionRequest request,
        DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
            "请求在进入命令查询前已取消或超过绝对截止时间，未调用 CanExecute 与 Execute。");
        var attachmentRoot = CommandAttachmentRoot(visual);
        if (attachmentRoot is null)
            throw new AgentOperationException(AgentOutcome.Rejected, "命令控件尚未处于有效 TopLevel（可能已脱离、窗口未呈现或已关闭）；恢复有效根后再查找。");
        // 显式执行保留原能力：允许读取 ICommandSource/DirectProperty 槽（执行本身即业务交互，
        // 读取风险由本显式请求承担）；发现路径（树名录/能力/command-inspect）走无业务求值的 FindCommandSlots。
        var slots = FindCommandSlotsForExecution(visual as AvaloniaObject);
        if (!string.IsNullOrWhiteSpace(request.CommandName))
            slots = slots.Where(s => string.Equals(s.Name, request.CommandName.Trim(), StringComparison.Ordinal)).ToList();
        if (slots.Count == 0)
            throw new AgentOperationException(AgentOutcome.Unsupported, "该控件没有可执行的 ICommand。");
        if (slots.Count > 1)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"该控件有多个命令槽：{string.Join("、", slots.Select(s => s.Name))}；请用 commandName 指定。");

        var slot = slots[0];
        var command = slot.Command!;
        try
        {
            EnsureCommandAttachment(visual, attachmentRoot);
            AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
                "请求在进入 CanExecute 前已取消或超过绝对截止时间，未调用 CanExecute 与 Execute。");
            if (!command.CanExecute(slot.Parameter))
                throw new AgentOperationException(AgentOutcome.Rejected,
                    $"命令 {slot.Name}.CanExecute 返回 false，未执行。");
            AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
                "CanExecute 后请求已取消或超过绝对截止时间，未调用 Execute；CanExecute 可能已有业务副作用。");
            EnsureCommandAttachment(visual, attachmentRoot);
            command.Execute(slot.Parameter);
        }
        catch (AgentException) { throw; }
        catch (Exception ex)
        {
            // 业务异常带类型与可读取的有界消息；应用覆写的 Message getter 不调用。
            throw new AgentOperationException(AgentOutcome.Failed,
                $"命令 {slot.Name} 执行失败：{AgentExceptionText.Format(ex)}");
        }
        return new AgentActionResult($"命令 {slot.Name}.Execute 已返回，业务状态请用 ui_get/ui_wait 核验。",
            "command:" + slot.Name, null, AgentOutcome.Dispatched, "ExecuteReturned");
    }

    private static void EnsureCommandAttachment(Visual visual, TopLevel expected)
    {
        if (!ReferenceEquals(expected, CommandAttachmentRoot(visual)))
            throw new AgentOperationException(AgentOutcome.Rejected, "命令控件已脱离或迁移 UI 根，未调用 Execute。");
    }

    private static AgentActionResult RaiseClickEvent(Visual visual)
    {
        if (visual is Button button)   // Avalonia 的 ToggleButton 派生自 Button
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return new AgentActionResult(
                "已派发 Button.Click 路由事件。处理器可能改变应用状态或焦点，请用 ui_get/ui_wait 核验。",
                "event:Click", null, AgentOutcome.Dispatched);
        }
        if (visual is MenuItem menu)
        {
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return new AgentActionResult(
                "已派发 MenuItem.Click 路由事件。处理器可能改变应用状态或焦点，请用 ui_get/ui_wait 核验。",
                "event:Click", null, AgentOutcome.Dispatched);
        }
        throw new AgentOperationException(AgentOutcome.Unsupported,
            $"raise-click 仅支持 Button（含 CheckBox/RadioButton 等派生物）与 MenuItem；{visual.GetType().Name} 不支持。");
    }

    // ===== 写值与绑定 =====

    public AgentInputResult Input(AgentInputRequest request)
    {
        var element = _registry.Get(request.NodeId);
        if (element is not Control control)
            throw new AgentOperationException(AgentOutcome.Unsupported, "目标不是 Control，无法写入。");
        EnsureOperable(control);
        if (control is TextBox { IsReadOnly: true })
            throw new AgentOperationException(AgentOutcome.Rejected, "该文本框为只读，无法写入。");

        if (TryResolveValueTarget(control, request.Value, out var property, out var value, out var label))
        {
            control.SetCurrentValue(property, value);
            var binding = BindingOperations.GetBindingExpressionBase(control, property);
            var errors = ValidationErrors(control);
            if (!request.Commit)
                return new AgentInputResult(
                    $"已写入 {label}（对象属性写入，不模拟键盘、不改变焦点；仅目标属性；PropertyChanged/TwoWay 绑定可能已更新源，不能承诺源不变）。",
                    false, binding is null ? null : property.Name, errors, AgentOutcome.Dispatched);

            if (binding is null)
                return new AgentInputResult(
                    $"已写入 {label}（对象属性写入，不模拟键盘、不改变焦点；该属性没有绑定，无需提交）。",
                    false, null, errors, AgentOutcome.Completed);

            try { binding.UpdateSource(); }
            catch (Exception ex)
            {
                throw new AgentOperationException(AgentOutcome.Failed,
                    $"已写入 {label}，但绑定提交失败：{ex.GetType().Name}: {ex.Message}");
            }

            var after = ValidationErrors(control);
            var suffix = after is { Count: > 0 } ? $"；绑定校验错误：{string.Join("；", after)}" : "";
            return new AgentInputResult(
                $"已写入 {label} 并请求提交绑定（对象属性写入 + BindingExpression.UpdateSource()，不模拟键盘、不改变焦点；"
                + $"目标属性={property.Name}）；UpdateSource 完成不等于源值已确认{suffix}。",
                after is not { Count: > 0 }, property.Name, after,
                after is { Count: > 0 } ? AgentOutcome.Failed : AgentOutcome.Dispatched);
        }

        var peer = CreatePeer(control);
        if (peer?.GetProvider<IValueProvider>() is { IsReadOnly: false } provider)
        {
            provider.SetValue(request.Value);
            return new AgentInputResult(
                "已通过 AutomationPeer.IValueProvider 写入（对象属性写入，不模拟键盘、不改变焦点；该控件未暴露可提交的绑定属性）。",
                false, null, null, AgentOutcome.Dispatched);
        }

        throw new AgentOperationException(AgentOutcome.Unsupported,
            $"该控件不支持写值（{control.GetType().Name} 未暴露 Text/Value 或 IValueProvider）。");
    }

    private static bool TryResolveValueTarget(
        Control control, string text, out AvaloniaProperty property, out object value, out string label)
    {
        switch (control)
        {
            case TextBox:
                property = TextBox.TextProperty; value = text; label = "Text"; return true;
            case NumericUpDown:
                if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                    throw new AgentOperationException(AgentOutcome.Rejected, $"值「{text}」不是有效数字（该控件需要数值）。");
                property = NumericUpDown.ValueProperty; value = (decimal?)number; label = "Value"; return true;
            case RangeBase range:
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    throw new AgentOperationException(AgentOutcome.Rejected, $"值「{text}」不是有效数字（该控件需要数值）。");
                property = RangeBase.ValueProperty; value = d; label = "Value"; return true;
            default:
                property = null!; value = null!; label = ""; return false;
        }
    }

    private static IReadOnlyList<string>? ValidationErrors(Control control)
    {
        try
        {
            var errors = DataValidationErrors.GetErrors(control)?
                .Select(e => e?.ToString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .ToList();
            return errors is { Count: > 0 } ? errors! : null;
        }
        catch (Exception) { return null; }
    }

    // ===== 读取 =====

    public AgentGetResult Get(AgentGetRequest request)
    {
        var element = _registry.Get(request.NodeId);
        var what = (request.What ?? "").Trim().ToLowerInvariant();
        return what switch
        {
            "value" => new AgentGetResult(ValueOf(element), null),
            "name" => new AgentGetResult(DisplayNameOf(element), null),
            "toggle" => new AgentGetResult(RequireValue(ToggleValue(element),
                "该控件不支持 toggle（无 TogglePattern，也不是 ToggleButton）。"), null),
            "selected" => new AgentGetResult(RequireValue(SelectedValue(element),
                "该控件不支持 selected（无 SelectionItemPattern，也不是列表/树/页签项或 Selector）。"), null),
            "expandstate" => new AgentGetResult(RequireValue(ExpandValue(element),
                "该控件不支持 expandstate（无 ExpandCollapsePattern，也不是可展开控件）。"), null),
            "rangevalue" => new AgentGetResult(RequireValue(RangeValueOf(element),
                "该控件不支持 rangevalue（不是 RangeBase，也没有 IRangeValueProvider）。"), null),
            "enabled" => new AgentGetResult(IsEnabled(element) ? "True" : "False", null),
            "offscreen" => new AgentGetResult(IsVisible(element) ? "False" : "True", null),
            "rect" => new AgentGetResult(RectText(element), null),
            "helptext" => new AgentGetResult(SafeHelpText(element as StyledElement), null),
            "binding" => new AgentGetResult(BindingValue(element as Control), null),
            _ => throw new AgentException($"what 无效：{request.What}（可选 value/name/toggle/selected/expandstate/rangevalue/enabled/offscreen/rect/helptext/binding）。"),
        };
    }

    /// <summary>UIA 语义的 Name：可访问名优先，其次是可见文本，最后才回退到 x:Name。</summary>
    private static string DisplayNameOf(Visual element)
    {
        if (element is StyledElement styled)
        {
            try
            {
                var automationName = AutomationProperties.GetName(styled);
                if (!string.IsNullOrEmpty(automationName)) return automationName;
            }
            catch (Exception) { }
        }
        return TextOf(element) ?? NameOf(element as StyledElement) ?? "";
    }

    private static string ValueOf(Visual element) => element switch
    {
        TextBox tb => tb.Text ?? "",
        TextBlock tb => tb.Text ?? "",
        NumericUpDown nud => nud.Value?.ToString(CultureInfo.InvariantCulture) ?? "",
        RangeBase rb => Invariant(rb.Value),
        ComboBox { SelectedItem: { } item } => item.ToString() ?? "",
        ContentControl { Content: string s } => s,
        Control control when CreatePeer(control)?.GetProvider<IValueProvider>() is { } provider => provider.Value ?? "",
        _ => "",
    };

    private static string? ToggleValue(Visual element)
    {
        if (element is ToggleButton tb) return tb.IsChecked?.ToString() ?? "Indeterminate";
        return CreatePeer(element as Control)?.GetProvider<IToggleProvider>() is { } provider
            ? provider.ToggleState.ToString()
            : null;
    }

    private static string? SelectedValue(Visual element)
    {
        if (element is ListBoxItem lbi) return lbi.IsSelected ? "True" : "False"; // ListViewItem 派生自 ListBoxItem
        if (element is TreeViewItem tvi) return tvi.IsSelected ? "True" : "False";
        if (element is TabItem ti) return ti.IsSelected ? "True" : "False";
        // SelectingItemsControl 无选中项是合法状态，空字符串不等于“不支持”。
        if (element is SelectingItemsControl selecting) return selecting.SelectedItem?.ToString() ?? "";
        return CreatePeer(element as Control)?.GetProvider<ISelectionItemProvider>() is { } provider
            ? (provider.IsSelected ? "True" : "False")
            : null;
    }

    private static string? ExpandValue(Visual element) => element switch
    {
        Expander e => e.IsExpanded ? "Expanded" : "Collapsed",
        TreeViewItem t => t.IsExpanded ? "Expanded" : "Collapsed",
        ComboBox c => c.IsDropDownOpen ? "Expanded" : "Collapsed",
        MenuItem m => m.IsSubMenuOpen ? "Expanded" : "Collapsed",
        Control control => CreatePeer(control)?.GetProvider<IExpandCollapseProvider>() is { } provider
            ? provider.ExpandCollapseState.ToString()
            : null,
        _ => null,
    };

    private static string? RangeValueOf(Visual element)
    {
        if (element is RangeBase range) return Invariant(range.Value);
        return CreatePeer(element as Control)?.GetProvider<IRangeValueProvider>() is { } provider
            ? Invariant(provider.Value)
            : null;
    }

    private static string RequireValue(string? value, string unsupportedMessage)
        => value ?? throw new AgentOperationException(AgentOutcome.Unsupported, unsupportedMessage);

    private static string RectText(Visual element)
    {
        var top = TopLevel.GetTopLevel(element);
        if (top is null) return "";
        var p = element.TranslatePoint(default, top);
        var scaling = top.RenderScaling;
        return p is { } point
            ? $"{Invariant(point.X * scaling)},{Invariant(point.Y * scaling)},"
              + $"{Invariant(element.Bounds.Width * scaling)},{Invariant(element.Bounds.Height * scaling)}"
            : "";
    }

    private static string SafeHelpText(StyledElement? element)
    {
        if (element is null) return "";
        try { return AutomationProperties.GetHelpText(element) ?? ""; }
        catch (Exception) { return ""; }
    }

    private static string BindingValue(Control? control)
    {
        if (control is null) return "（该节点不是 Control）";
        var property = control switch
        {
            TextBox => TextBox.TextProperty,
            NumericUpDown => NumericUpDown.ValueProperty,
            RangeBase => RangeBase.ValueProperty,
            _ => (AvaloniaProperty?)null,
        };
        if (property is null) return "（该控件未暴露可检查的 Text/Value 绑定）";
        var binding = BindingOperations.GetBindingExpressionBase(control, property);
        if (binding is null) return "（无绑定）";
        var errors = ValidationErrors(control);
        return $"property={property.Name}"
               + (errors is { Count: > 0 } ? $" errors={string.Join("；", errors)}" : "");
    }

    // ===== 命令槽 =====

    /// <summary>
    /// 发现路径（树名录、能力标记与 Phase 02 command-inspect 共用）：只读公开 StyledProperty 的
    /// 框架值存储，不执行业务代码。DirectProperty、参数槽非存储槽、以及 ICommandSource 未暴露
    /// 同名注册属性的自定义 CLR 槽只登记候选（值不读取）。
    /// </summary>
    private static List<CommandSlot> FindCommandSlots(AvaloniaObject? element)
    {
        var slots = new List<CommandSlot>();
        if (element is null) return slots;

        var properties = AvaloniaPropertyRegistry.Instance.GetRegistered(element.GetType());
        foreach (var property in properties)
        {
            if (!typeof(ICommand).IsAssignableFrom(property.PropertyType)) continue;
            if (slots.Any(s => s.Name == property.Name)) continue;
            var parameterProperty = properties.FirstOrDefault(p =>
                p.OwnerType == property.OwnerType && p.Name == property.Name + "Parameter");

            // DirectProperty 的 GetValue 走 getter 委托（可能执行业务代码）：只登记候选、值不读取。
            if (property.IsDirect)
            {
                slots.Add(new CommandSlot(property.Name, null, null, property, parameterProperty, "DirectProperty"));
                continue;
            }
            if (element.GetValue(property) is not ICommand command) continue;
            if (parameterProperty is { IsDirect: true })
            {
                // 命令值可读但参数槽不可安全读取：无法携带真实参数，按候选保留。
                slots.Add(new CommandSlot(property.Name, null, null, property, parameterProperty, "ParameterNotStored"));
                continue;
            }
            slots.Add(new CommandSlot(property.Name, command,
                parameterProperty is null ? null : element.GetValue(parameterProperty),
                property, parameterProperty));
        }

        // ICommandSource 未暴露同名注册属性时只给候选：读取接口属性可能执行任意业务 getter。
        if (element is ICommandSource && slots.All(s => s.Name != "Command"))
            slots.Add(new CommandSlot("Command", null, null, null, null, "ICommandSourceClr"));

        return slots;
    }

    /// <summary>
    /// 显式执行路径（仅 ui_action verb=command）：保留原能力，读取 ICommandSource 与全部注册槽
    /// （含 DirectProperty）。执行本身即业务交互，读取风险由该显式请求承担；所有槽都带实际命令值。
    /// </summary>
    private static List<CommandSlot> FindCommandSlotsForExecution(AvaloniaObject? element)
    {
        var slots = new List<CommandSlot>();
        if (element is null) return slots;

        if (element is ICommandSource { Command: { } sourceCommand } source)
            slots.Add(new CommandSlot("Command", sourceCommand, source.CommandParameter));

        var properties = AvaloniaPropertyRegistry.Instance.GetRegistered(element.GetType());
        foreach (var property in properties)
        {
            if (!typeof(ICommand).IsAssignableFrom(property.PropertyType)) continue;
            if (slots.Any(s => s.Name == property.Name)) continue;
            if (element.GetValue(property) is not ICommand command) continue;
            var parameterProperty = properties.FirstOrDefault(p =>
                p.OwnerType == property.OwnerType && p.Name == property.Name + "Parameter");
            slots.Add(new CommandSlot(property.Name, command,
                parameterProperty is null ? null : element.GetValue(parameterProperty)));
        }
        return slots;
    }

    private static IReadOnlyList<string>? CommandNamesOf(AvaloniaObject? element)
    {
        var slots = FindCommandSlots(element);
        return slots.Count == 0
            ? null
            : slots.Select(s => s.IsCandidate ? $"{s.Name}（候选，未读取）" : s.Name).ToList();
    }

    private static string StateOf(Visual element)
    {
        var text = TextOf(element);
        return text is null ? UiaTypeName(element) : $"{UiaTypeName(element)} text=\"{text}\"";
    }

    /// <summary>ComboBox 展开/折叠会打开下拉层并可能移动键盘焦点，默认拒绝。</summary>
    private static bool NeedsForegroundChange(Visual element, string verb)
        => verb is "focus" or "windowstate"
           || (verb is "expand" or "collapse" && element is ComboBox);

    private static void EnsureOperable(Visual element)
    {
        if (element is InputElement { IsEffectivelyEnabled: false })
            throw new AgentOperationException(AgentOutcome.Rejected, "目标控件已禁用（IsEffectivelyEnabled=false），真实用户也无法操作。");
        if (!element.IsEffectivelyVisible)
            throw new AgentOperationException(AgentOutcome.Rejected, "目标控件不可见（IsEffectivelyVisible=false）。");
        if (CommandAttachmentRoot(element) is null)
            throw new AgentOperationException(AgentOutcome.Rejected, "目标控件已脱离有效 TopLevel，请重新 ui_find。");
    }

    private const int MaxScrollCandidates = 2000;

    /// <summary>只接受控件模板内唯一的内建 ScrollViewer；不改用其它子/父视图。</summary>
    private static ScrollViewer ResolveScrollViewer(Visual visual)
    {
        if (visual is ScrollViewer self) return self;

        var candidates = CollectTemplateScrollViewers(visual);
        if (candidates.Count == 1) return candidates[0];
        if (candidates.Count > 1)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"目标模板内有 {candidates.Count} 个 ScrollViewer，无法确定唯一内建滚动视图；请直接对具体 ScrollViewer 执行 scroll。");

        throw new AgentOperationException(AgentOutcome.Unsupported,
            "该控件不支持滚动（无 ScrollPattern，也没有唯一的模板内建 ScrollViewer）；不会改用其它子/父视图。");
    }

    private static List<ScrollViewer> CollectTemplateScrollViewers(Visual visual)
    {
        var found = new List<ScrollViewer>();
        var stack = new Stack<Visual>();
        stack.Push(visual);
        var visited = 0;
        while (stack.Count > 0 && visited++ < MaxScrollCandidates)
        {
            var node = stack.Pop();
            if (!ReferenceEquals(node, visual) && node is ScrollViewer viewer && ReferenceEquals(viewer.TemplatedParent, visual))
            {
                found.Add(viewer);
                continue;   // 模板内嵌的更深层 ScrollViewer 由该内建视图负责
            }
            foreach (var child in VisualChildren(node)) stack.Push(child);
        }
        return found;
    }
}
