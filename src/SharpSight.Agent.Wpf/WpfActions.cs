using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

public sealed partial class WpfAgentTarget
{
    internal sealed record CommandSlot(string Name, ICommand Command, object? Parameter, IInputElement? Target = null);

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
            "focus" => Focus(element),
            "scroll" => Scroll(element, request),
            "scrollintoview" => ScrollIntoView(element),
            "command" => ExecuteCommand(element, request, deadlineUtc, cancellationToken),
            "raise-click" => RaiseClickEvent(element),
            _ => throw new AgentOperationException(AgentOutcome.Unsupported,
                $"当前 Agent 不支持 verb={request.Verb}。"),
        };

        // 同步排空 Dispatcher 会引入嵌套消息循环/重入，且不能证明业务完成；动作只表达「已派发」，
        // 业务结果由调用方用 ui_get/ui_wait 验证。
        return result with { State = StateOf(element) };
    }

    private AgentActionResult Invoke(DependencyObject element)
    {
        var peer = CreatePeer(element);
        if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke)
        {
            invoke.Invoke();
            return new AgentActionResult(
                "已调用 AutomationPeer.IInvokeProvider（操作已派发；业务完成请用 ui_get/ui_wait 验证）。",
                "peer:IInvokeProvider", null, AgentOutcome.Dispatched);
        }

        throw new AgentOperationException(AgentOutcome.Unsupported,
            "该控件没有 IInvokeProvider（AutomationPeer invoke 语义）。invoke 只使用控件/peer 语义，"
            + "不会回退到 ICommand、Click 事件或指针事件；请改用 command（执行命令）/ raise-click（仅派发 Click）。");
    }

    private AgentActionResult Toggle(DependencyObject element)
    {
        var peer = CreatePeer(element);
        if (peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle)
        {
            toggle.Toggle();
            return new AgentActionResult("已调用 AutomationPeer.IToggleProvider（操作已派发；状态请用 ui_get 验证）。", "peer:IToggleProvider", null, AgentOutcome.Dispatched);
        }
        // 直接改 IsChecked 是对象状态操作，不等价于 TogglePattern（不触发控件的切换语义/命令/事件）；
        // 标准 ToggleButton 均有 peer，无 peer 时明确 Unsupported，不保留属性降级。
        throw new AgentOperationException(AgentOutcome.Unsupported,
            "该控件不支持 toggle（无 TogglePattern）。Agent 不直接改 IsChecked 冒充切换。");
    }

    private AgentActionResult Select(DependencyObject element)
    {
        var peer = CreatePeer(element);
        if (peer?.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider item)
        {
            item.Select();
            return new AgentActionResult("已调用 AutomationPeer.ISelectionItemProvider（操作已派发；状态请用 ui_get 验证）。", "peer:ISelectionItemProvider", null, AgentOutcome.Dispatched);
        }
        // 直接改 IsSelected 绕过 Selector/TreeView 的选择协调，不等价于 SelectionItemPattern。
        throw new AgentOperationException(AgentOutcome.Unsupported,
            "该控件不支持 select（无 SelectionItemPattern）。Agent 不直接改 IsSelected 冒充选择。");
    }

    private AgentActionResult ExpandCollapse(DependencyObject element, bool expand)
    {
        var peer = CreatePeer(element);
        if (peer?.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider provider)
        {
            if (expand) provider.Expand(); else provider.Collapse();
            return new AgentActionResult(expand ? "已派发展开请求。" : "已派发折叠请求。",
                "peer:IExpandCollapseProvider", null, AgentOutcome.Dispatched);
        }
        // 直接改 IsExpanded/IsSubmenuOpen 会绕过控件的展开交互（ComboBox 还会取鼠标捕获/改焦点），不等价。
        throw new AgentOperationException(AgentOutcome.Unsupported,
            expand ? "该控件不支持 expand（无 ExpandCollapsePattern）。" : "该控件不支持 collapse（无 ExpandCollapsePattern）。");
    }

    private static AgentActionResult Focus(DependencyObject element)
    {
        if (element is not UIElement ui)
            throw new AgentOperationException(AgentOutcome.Unsupported, "该节点不是可聚焦的 UIElement。");
        // 只尝试一次 UIElement.Focus()。Keyboard.Focus 作为第二次尝试会绕过 Focusable 校验并可能
        // 把“未聚焦目标”误报为成功（它返回当前焦点元素），因此不得串联。
        if (!ui.Focus())
            throw new AgentOperationException(AgentOutcome.Rejected,
                "控件拒绝获得焦点（可能 Focusable=false、未附加到活动窗口或不可见）。");
        return new AgentActionResult(
            "已请求应用内键盘焦点（会改变键盘焦点，可能影响用户当前输入；已由 allowForegroundChange 授权）。",
            "input:Focus", null, ui.IsKeyboardFocused ? AgentOutcome.Completed : AgentOutcome.Dispatched);
    }

    private static AgentActionResult Scroll(DependencyObject element, AgentActionRequest request)
    {
        var direction = (request.Direction ?? "").Trim().ToLowerInvariant();
        if (direction is not ("up" or "down"))
            throw new AgentOperationException(AgentOutcome.Rejected, $"direction 无效：{request.Direction}（可选 up / down）。");
        var lines = Math.Clamp(request.Lines <= 0 ? 3 : request.Lines, 1, 100);

        var peer = CreatePeer(element);
        if (peer?.GetPattern(PatternInterface.Scroll) is IScrollProvider provider)
        {
            var large = lines > 5;
            var amount = large
                ? (direction == "up" ? ScrollAmount.LargeDecrement : ScrollAmount.LargeIncrement)
                : (direction == "up" ? ScrollAmount.SmallDecrement : ScrollAmount.SmallIncrement);
            var count = large ? Math.Max(1, lines / 5) : lines;
            for (var i = 0; i < count; i++) provider.Scroll(ScrollAmount.NoAmount, amount);
            return new AgentActionResult(
                $"已请求滚动 {count} 次（{(large ? "large" : "small")} {(direction == "up" ? "decrement" : "increment")}；"
                + "每次步长由控件决定，不是固定行数。",
                "peer:IScrollProvider", null, AgentOutcome.Dispatched);
        }

        var viewer = ResolveScrollViewer(element);
        for (var i = 0; i < lines; i++)
        {
            if (direction == "up") viewer.LineUp(); else viewer.LineDown();
        }
        return new AgentActionResult(
            $"已调用 ScrollViewer.{(direction == "up" ? "LineUp" : "LineDown")} {lines} 次"
            + "（步长由控件 small change 决定，不是固定行数；不派发滚轮事件，不改变焦点）。",
            "control:ScrollViewer", null, AgentOutcome.Dispatched);
    }

    private static AgentActionResult ScrollIntoView(DependencyObject element)
    {
        if (element is FrameworkElement fe) fe.BringIntoView();
        else throw new AgentOperationException(AgentOutcome.Unsupported, "该节点不是 FrameworkElement，无法 BringIntoView。");
        return new AgentActionResult(
            "已请求滚入视野（BringIntoView；可能滚动祖先 ScrollViewer，不改变键盘焦点）。",
            "control:BringIntoView", null, AgentOutcome.Dispatched);
    }

    private AgentActionResult SetWindowState(DependencyObject element, AgentActionRequest request)
    {
        var state = (request.WindowState ?? "").Trim().ToLowerInvariant();
        if (state is not ("normal" or "maximized" or "minimized"))
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"windowstate 无效：{request.WindowState}（可选 normal / maximized / minimized）。");

        // 只作用于目标所属窗口；不得用无关的 MainWindow 替代（例如 Popup 内容没有 Window 祖先）。
        var window = element as Window ?? WindowOf(element)
            ?? throw new AgentOperationException(AgentOutcome.Rejected,
                "目标不在任何窗口内，windowstate 不适用（不会改用主窗口替代）；请对 Window 节点执行。");
        var wasMinimized = window.WindowState == WindowState.Minimized;
        window.SetCurrentValue(Window.WindowStateProperty, state switch
        {
            "maximized" => WindowState.Maximized,
            "minimized" => WindowState.Minimized,
            _ => WindowState.Normal,
        });
        var note = state == "normal" && wasMinimized
            ? "（已还原最小化窗口；该操作可能改变前台窗口，不属于零打扰路径）"
            : "";
        return new AgentActionResult($"已设置窗口状态 {state}{note}。", "window:WindowState", null, AgentOutcome.Completed);
    }

    private static AgentActionResult ExecuteCommand(DependencyObject element, AgentActionRequest request,
        DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
            "请求在进入命令查询前已取消或超过绝对截止时间，未调用 CanExecute 与 Execute。");
        var attachmentRoot = CommandAttachmentRoot(element);
        if (attachmentRoot is null)
            throw new AgentOperationException(AgentOutcome.Rejected, "命令控件尚未处于有效 PresentationSource（可能已脱离、窗口未呈现或已关闭）；恢复有效根后再查找。");
        var name = string.IsNullOrWhiteSpace(request.CommandName) ? null : request.CommandName.Trim();
        var slots = FindCommandSlots(element, name, () =>
        {
            EnsureCommandAttachment(element, attachmentRoot);
            AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
                "请求在读取命令属性前已取消或超过绝对截止时间，未调用 CanExecute 与 Execute。");
        });
        if (slots.Count == 0)
            throw new AgentOperationException(AgentOutcome.Unsupported,
                "该控件没有匹配的可执行 ICommand。");
        if (slots.Count > 1)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"该控件有多个命令槽：{string.Join("、", slots.Select(s => s.Name))}；请用 commandName 指定。");

        var slot = slots[0];
        object? parameter = slot.Parameter;
        var target = slot.Target ?? element as IInputElement;
        EnsureCommandAttachment(element, attachmentRoot);
        var routeSource = slot.Command is RoutedCommand && target is DependencyObject targetElement
            ? CommandAttachmentRoot(targetElement) : null;
        if (slot.Command is RoutedCommand && HasSupportedRoutingTarget(target) && routeSource is null)
            throw new AgentOperationException(AgentOutcome.Rejected, "RoutedCommand 目标已脱离有效 UI 根。");
        try
        {
            AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
                "请求在进入 CanExecute 前已取消或超过绝对截止时间，未调用 CanExecute 与 Execute。");
            if (!QueryCommandCanExecute(slot.Command, parameter, target))
                throw new AgentOperationException(AgentOutcome.Rejected, slot.Command is RoutedCommand
                    ? $"RoutedCommand {slot.Name}.CanExecute 返回 false（CommandTarget 可能缺失或不可用），未执行。"
                    : $"命令 {slot.Name}.CanExecute 返回 false，未执行。");
            AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
                "CanExecute 后请求已取消或超过绝对截止时间，未调用 Execute；CanExecute 可能已有业务副作用。");
            EnsureCommandAttachment(element, attachmentRoot);
            if (routeSource is not null && target is DependencyObject currentTarget
                && !ReferenceEquals(routeSource, CommandAttachmentRoot(currentTarget)))
                throw new AgentOperationException(AgentOutcome.Rejected, "CanExecute 后路由目标已脱离或迁移 UI 根，未调用 Execute。");
            if (routeSource is not null && slot.Name == "Command" && element is ICommandSource source
                && !ReferenceEquals(target, source.CommandTarget ?? element as IInputElement))
                throw new AgentOperationException(AgentOutcome.Rejected, "CanExecute 后路由目标关联已改变，未调用 Execute。");
            InvokeCommand(slot.Command, parameter, target);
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

    private static void EnsureCommandAttachment(DependencyObject element, PresentationSource expected)
    {
        if (!ReferenceEquals(expected, CommandAttachmentRoot(element)))
            throw new AgentOperationException(AgentOutcome.Rejected, "命令控件已脱离或迁移 UI 根，未调用 Execute。");
    }

    private const string RoutedTargetMissingText =
        "RoutedCommand 需要受支持的路由目标（UIElement/ContentElement/UIElement3D）；为避免隐式键盘焦点回退，未查询、未执行。";

    /// <summary>目标是否为 WPF 公开支持的路由目标类型（与 RoutedCommand 自身的校验一致）。</summary>
    internal static bool HasSupportedRoutingTarget(object? target)
        => target is UIElement or ContentElement or UIElement3D;

    /// <summary>查询命令可用性；RoutedCommand 缺受支持目标时抛 Unsupported，绝不退回键盘焦点路由。</summary>
    internal static bool QueryCommandCanExecute(ICommand command, object? parameter, object? target)
    {
        if (command is RoutedCommand routed)
        {
            if (!HasSupportedRoutingTarget(target))
                throw new AgentOperationException(AgentOutcome.Unsupported, RoutedTargetMissingText);
            return routed.CanExecute(parameter, (IInputElement)target!);
        }
        return command.CanExecute(parameter);
    }

    /// <summary>执行已通过可用性检查的命令；业务异常原样抛出，由调用方按各自通道收敛。</summary>
    internal static void InvokeCommand(ICommand command, object? parameter, object? target)
    {
        if (command is RoutedCommand routed)
        {
            if (!HasSupportedRoutingTarget(target))
                throw new AgentOperationException(AgentOutcome.Unsupported, RoutedTargetMissingText);
            routed.Execute(parameter, (IInputElement)target!);
            return;
        }
        command.Execute(parameter);
    }

    private static AgentActionResult RaiseClickEvent(DependencyObject element)
    {
        if (element is ButtonBase button)
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            return new AgentActionResult(
                "已派发 ButtonBase.Click 路由事件。处理器可能改变应用状态或焦点，请用 ui_get/ui_wait 核验。",
                "event:Click", null, AgentOutcome.Dispatched);
        }
        if (element is MenuItem menu)
        {
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
            return new AgentActionResult(
                "已派发 MenuItem.Click 路由事件。处理器可能改变应用状态或焦点，请用 ui_get/ui_wait 核验。",
                "event:Click", null, AgentOutcome.Dispatched);
        }
        throw new AgentOperationException(AgentOutcome.Unsupported,
            $"raise-click 仅支持 ButtonBase（Button/CheckBox/RadioButton 等）与 MenuItem；{element.GetType().Name} 不支持。");
    }

    // ===== 写值与绑定 =====

    public AgentInputResult Input(AgentInputRequest request)
    {
        var element = _registry.Get(request.NodeId);
        EnsureOperable(element);
        if (element is TextBox { IsReadOnly: true })
            throw new AgentOperationException(AgentOutcome.Rejected, "该文本框为只读，无法写入。");

        if (element is PasswordBox passwordBox)
        {
            passwordBox.Password = request.Value;   // PasswordBox.Password 不是依赖属性，无法绑定/提交
            return new AgentInputResult(
                "已写入 Password（对象属性写入，不模拟键盘、不改变焦点；PasswordBox.Password 不是依赖属性，无法提交绑定）。",
                false, null, null, AgentOutcome.Completed);
        }
        if (TryResolveValueTarget(element, request.Value, out var property, out var value, out var label))
        {
            if (request.Commit && BindingOperations.GetBindingExpressionBase(element, property)
                is MultiBindingExpression or PriorityBindingExpression)
                throw new AgentOperationException(AgentOutcome.Unsupported,
                    "不支持显式提交 MultiBinding/PriorityBinding；未写入目标属性。可用 commit=false 单独写入。");
            element.SetCurrentValue(property, value);
            var binding = BindingOperations.GetBindingExpressionBase(element, property);
            var errors = ValidationErrors(element);
            if (!request.Commit)
                return new AgentInputResult(
                    $"已写入 {label}（对象属性写入，不模拟键盘、不改变焦点；仅目标属性；PropertyChanged/TwoWay 绑定可能已更新源，不能承诺源不变）。",
                    false, BindingPath(binding), errors, AgentOutcome.Dispatched);

            if (binding is null)
                return new AgentInputResult(
                    $"已写入 {label}（对象属性写入，不模拟键盘、不改变焦点；该属性没有绑定，无需提交）。",
                    false, null, errors, AgentOutcome.Completed);

            if (binding is MultiBindingExpression or PriorityBindingExpression)
                throw new AgentOperationException(AgentOutcome.Failed,
                    "目标属性已写入，但属性回调更换了绑定，无法显式提交；源值未确认。");

            var bindingInfo = binding is BindingExpression simple
                ? $"mode={simple.ParentBinding.Mode}, trigger={simple.ParentBinding.UpdateSourceTrigger}"
                : "binding-kind=unknown";
            if (binding is BindingExpression { ParentBinding.Mode: BindingMode.OneWay or BindingMode.OneTime })
                return new AgentInputResult(
                    $"已写入 {label}（对象属性写入，不模拟键盘；{bindingInfo}；OneWay/OneTime 不会写回源）。",
                    false, BindingPath(binding), errors, AgentOutcome.Dispatched);

            try { binding.UpdateSource(); }
            catch (Exception ex)
            {
                throw new AgentOperationException(AgentOutcome.Failed,
                    $"已写入 {label}，但绑定提交失败：{ex.GetType().Name}: {ex.Message}");
            }

            var after = ValidationErrors(element);
            var path = BindingPath(binding);
            var suffix = after is { Count: > 0 }
                ? $"；绑定校验错误：{string.Join("；", after)}"
                : "";
            return new AgentInputResult(
                $"已写入 {label} 并请求提交绑定（对象属性写入 + BindingExpression.UpdateSource()，不模拟键盘、不改变焦点；"
                + $"{bindingInfo}{(path is null ? "" : $", path={path}")}）；UpdateSource 完成不等于源值已确认{suffix}。",
                after is not { Count: > 0 }, path, after,
                after is { Count: > 0 } ? AgentOutcome.Failed : AgentOutcome.Dispatched);
        }

        // 没有已知文本/数值属性：退回 AutomationPeer 的 ValuePattern（无法保证绑定提交）。
        var peer = CreatePeer(element);
        if (peer?.GetPattern(PatternInterface.Value) is IValueProvider provider && !provider.IsReadOnly)
        {
            provider.SetValue(request.Value);
            return new AgentInputResult(
                "已通过 AutomationPeer.IValueProvider 写入（对象属性写入，不模拟键盘、不改变焦点；该控件未暴露可提交的绑定属性）。",
                false, null, null, AgentOutcome.Dispatched);
        }

        throw new AgentOperationException(AgentOutcome.Unsupported,
            $"该控件不支持写值（{element.GetType().Name} 未暴露 Text/Value 或 IValueProvider）。");
    }

    private static bool TryResolveValueTarget(
        DependencyObject element, string text, out DependencyProperty property, out object value, out string label)
    {
        switch (element)
        {
            case TextBox:
                property = TextBox.TextProperty; value = text; label = "Text"; return true;
            case ComboBox:
                property = ComboBox.TextProperty; value = text; label = "Text"; return true;
            case DatePicker:
                property = DatePicker.TextProperty; value = text; label = "Text"; return true;
            case RangeBase range:
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    throw new AgentOperationException(AgentOutcome.Rejected, $"值「{text}」不是有效数字（该控件需要数值）。");
                property = RangeBase.ValueProperty; value = number; label = "Value"; return true;
            default:
                property = null!; value = null!; label = ""; return false;
        }
    }

    private static string? BindingPath(BindingExpressionBase? binding) => binding switch
    {
        BindingExpression simple => simple.ParentBinding.Path?.Path,
        MultiBindingExpression => "(multi-binding)",
        PriorityBindingExpression => "(priority-binding)",
        null => null,
        _ => null,
    };

    private static IReadOnlyList<string>? ValidationErrors(DependencyObject element)
    {
        try
        {
            var errors = Validation.GetErrors(element)
                .Select(e => e.ErrorContent?.ToString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .ToList();
            return errors.Count == 0 ? null : errors;
        }
        catch (Exception)
        {
            return null;
        }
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
            "helptext" => new AgentGetResult(SafeAutomationText(element), null),
            "binding" => new AgentGetResult(BindingValue(element), null),
            _ => throw new AgentException($"what 无效：{request.What}（可选 value/name/toggle/selected/expandstate/rangevalue/enabled/offscreen/rect/helptext/binding）。"),
        };
    }

    /// <summary>UIA 语义的 Name：可访问名优先，其次是可见文本，最后才回退到 x:Name。</summary>
    private static string DisplayNameOf(DependencyObject element)
    {
        try
        {
            var automationName = System.Windows.Automation.AutomationProperties.GetName(element);
            if (!string.IsNullOrEmpty(automationName)) return automationName;
        }
        catch (Exception) { }
        return TextOf(element) ?? NameOf(element) ?? "";
    }

    private static string ValueOf(DependencyObject element) => element switch
    {
        TextBox tb => tb.Text ?? "",
        PasswordBox pb => pb.Password ?? "",
        ComboBox cb => cb.Text ?? "",
        RangeBase rb => Invariant(rb.Value),
        TextBlock tb => tb.Text ?? "",
        ContentControl { Content: string s } => s,
        _ => element is UIElement ui && CreatePeer(ui)?.GetPattern(PatternInterface.Value) is IValueProvider { } p
            ? p.Value
            : "",
    };

    private static string? ToggleValue(DependencyObject element)
    {
        if (element is ToggleButton tb) return tb.IsChecked?.ToString() ?? "Indeterminate";
        return CreatePeer(element)?.GetPattern(PatternInterface.Toggle) is IToggleProvider p
            ? p.ToggleState.ToString()
            : null;
    }

    private static string? SelectedValue(DependencyObject element)
    {
        if (element is ListBoxItem lbi) return lbi.IsSelected ? "True" : "False"; // ListViewItem 派生自 ListBoxItem
        if (element is TreeViewItem tvi) return tvi.IsSelected ? "True" : "False";
        if (element is TabItem ti) return ti.IsSelected ? "True" : "False";
        // Selector 无选中项是合法状态，空字符串不等于“不支持”。
        if (element is Selector selector) return selector.SelectedItem?.ToString() ?? "";
        return CreatePeer(element)?.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider p
            ? (p.IsSelected ? "True" : "False")
            : null;
    }

    private static string? ExpandValue(DependencyObject element) => element switch
    {
        Expander e => e.IsExpanded ? "Expanded" : "Collapsed",
        TreeViewItem t => t.IsExpanded ? "Expanded" : "Collapsed",
        ComboBox c => c.IsDropDownOpen ? "Expanded" : "Collapsed",
        MenuItem m => m.IsSubmenuOpen ? "Expanded" : "Collapsed",
        _ => CreatePeer(element)?.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider p
            ? p.ExpandCollapseState.ToString()
            : null,
    };

    private static string? RangeValueOf(DependencyObject element)
    {
        if (element is RangeBase range) return Invariant(range.Value);
        return CreatePeer(element)?.GetPattern(PatternInterface.RangeValue) is IRangeValueProvider provider
            ? Invariant(provider.Value)
            : null;
    }

    private static string RequireValue(string? value, string unsupportedMessage)
        => value ?? throw new AgentOperationException(AgentOutcome.Unsupported, unsupportedMessage);

    private static string RectText(DependencyObject element)
    {
        if (element is not FrameworkElement fe || PresentationSource.FromVisual(fe) is not { } source
            || source.RootVisual is not Visual root)
            return "";
        try
        {
            var rect = ((Visual)fe).TransformToAncestor(root)
                .TransformBounds(new Rect(new Point(0, 0), fe.RenderSize));
            var dpi = VisualTreeHelper.GetDpi(fe);
            return $"{Invariant(rect.X * dpi.DpiScaleX)},{Invariant(rect.Y * dpi.DpiScaleY)},"
                   + $"{Invariant(rect.Width * dpi.DpiScaleX)},{Invariant(rect.Height * dpi.DpiScaleY)}";
        }
        catch (Exception) { return ""; }
    }

    private static string SafeAutomationText(DependencyObject element)
    {
        try { return System.Windows.Automation.AutomationProperties.GetHelpText(element) ?? ""; }
        catch (Exception) { return ""; }
    }

    private static string BindingValue(DependencyObject element)
    {
        if (element is PasswordBox)
            return "（PasswordBox.Password 不是依赖属性，不支持绑定检查）";
        var property = element switch
        {
            TextBox => TextBox.TextProperty,
            ComboBox => ComboBox.TextProperty,
            RangeBase => RangeBase.ValueProperty,
            _ => (DependencyProperty?)null,
        };
        if (property is null) return "（该控件未暴露可检查的 Text/Value 绑定）";
        var binding = BindingOperations.GetBindingExpressionBase(element, property);
        if (binding is null) return "（无绑定）";
        var path = BindingPath(binding) ?? "(未知)";
        var status = (binding as BindingExpression)?.Status.ToString() ?? "unknown";
        var errors = ValidationErrors(element);
        return $"path={path} status={status}" + (errors is { Count: > 0 } ? $" errors={string.Join("；", errors)}" : "");
    }

    // ===== 命令槽 =====

    private static List<CommandSlot> FindCommandSlots(DependencyObject element, string? name, Action beforeGetter)
    {
        var slots = new List<CommandSlot>();
        if ((name is null or "Command") && element is ICommandSource { Command: { } sourceCommand } source)
            slots.Add(new CommandSlot("Command", sourceCommand, source.CommandParameter, source.CommandTarget));

        foreach (var property in element.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.PropertyType != typeof(ICommand) || property.GetIndexParameters().Length != 0) continue;
            if (name is not null && !string.Equals(property.Name, name, StringComparison.Ordinal)) continue;
            if (slots.Any(s => s.Name == property.Name)) continue;
            beforeGetter();
            if (TryReadCommandProperty(property, element, out var command))
                slots.Add(new CommandSlot(property.Name, command, null));
        }
        return slots;
    }

    private static IReadOnlyList<string>? CommandNamesOf(DependencyObject element)
        => CommandCandidateNames(element);

    private static string StateOf(DependencyObject element)
    {
        var text = TextOf(element);
        return text is null ? UiaTypeName(element) : $"{UiaTypeName(element)} text=\"{text}\"";
    }

    /// <summary>ComboBox 展开/折叠由框架捕获鼠标并可能移动键盘焦点（ComboBox.OnIsDropDownOpenChanged），默认拒绝。</summary>
    private static bool NeedsForegroundChange(DependencyObject element, string verb)
        => verb is "focus" or "windowstate"
           || (verb is "expand" or "collapse" && element is ComboBox);

    private static void EnsureOperable(DependencyObject element)
    {
        if (element is not UIElement ui)
            throw new AgentOperationException(AgentOutcome.Unsupported, "目标不是 UIElement。");
        if (!ui.IsEnabled)
            throw new AgentOperationException(AgentOutcome.Rejected, "目标控件已禁用（IsEnabled=false），真实用户也无法操作。");
        if (!ui.IsVisible)
            throw new AgentOperationException(AgentOutcome.Rejected, "目标控件不可见（IsVisible=false）。");
        if (PresentationSource.FromVisual(ui) is null)
            throw new AgentOperationException(AgentOutcome.Rejected, "目标控件已脱离有效应用可视根，请重新 ui_find。");
    }

    private const int MaxScrollCandidates = 2000;

    /// <summary>只接受控件模板内唯一的内建 ScrollViewer；不改用其它子/父视图。</summary>
    private static ScrollViewer ResolveScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer self) return self;

        var candidates = CollectTemplateScrollViewers(element);
        if (candidates.Count == 1) return candidates[0];
        if (candidates.Count > 1)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"目标模板内有 {candidates.Count} 个 ScrollViewer，无法确定唯一内建滚动视图；请直接对具体 ScrollViewer 执行 scroll。");

        throw new AgentOperationException(AgentOutcome.Unsupported,
            "该控件不支持滚动（无 ScrollPattern，也没有唯一的模板内建 ScrollViewer）；不会改用其它子/父视图。");
    }

    private static List<ScrollViewer> CollectTemplateScrollViewers(DependencyObject element)
    {
        var found = new List<ScrollViewer>();
        var stack = new Stack<DependencyObject>();
        stack.Push(element);
        var visited = 0;
        while (stack.Count > 0 && visited++ < MaxScrollCandidates)
        {
            var node = stack.Pop();
            if (!ReferenceEquals(node, element) && node is ScrollViewer viewer && ReferenceEquals(viewer.TemplatedParent, element))
            {
                found.Add(viewer);
                continue;   // 模板内嵌的更深层 ScrollViewer 由该内建视图负责
            }
            foreach (var child in VisualChildren(node)) stack.Push(child);
        }
        return found;
    }
}
