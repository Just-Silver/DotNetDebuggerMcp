using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SharpSight.Agent.Wpf;

namespace WpfBindingDiagnosticSample;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        BindingErrorFixture.ConfigureTrace();
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.UseSharpSightAgent();
        var state = new FixtureState();
        var panel = MakePanel(state);
        BindingErrorFixture.AttachProbe(panel);
        var window = new Window
        {
            Title = "WPF Binding Diagnostics",
            Width = 520,
            Height = 1500,
            ShowActivated = false,
            Content = panel,
        };
        state.Window = window;
        state.Panel = panel;
        window.Loaded += (_, _) => MarkNodeLevelValidation(panel);
        application.Run(window);
    }

    private sealed class FixtureState
    {
        public Model Model { get; } = new();
        public Window? Child { get; set; }
        public Window Window { get; set; } = null!;
        public StackPanel Panel { get; set; } = null!;
    }

    private static StackPanel MakePanel(FixtureState state)
    {
        var model = state.Model;
        var stack = new StackPanel { DataContext = model };
        NameScope.SetNameScope(stack, new NameScope());
        var editor = Named(new TextBox(), "editor");
        var editBinding = new Binding(nameof(Model.Name))
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.Explicit,
            ValidatesOnExceptions = true,
            ValidatesOnDataErrors = true,
            ValidatesOnNotifyDataErrors = true,
        };
        editBinding.ValidationRules.Add(new BlockedNameRule());
        editor.SetBinding(TextBox.TextProperty, editBinding);
        stack.Children.Add(editor);
        stack.Children.Add(Text("mirror", new Binding(nameof(Model.Name))));
        stack.Children.Add(Text("nested", new Binding("Profile.Name")));
        stack.Children.Add(Text("indexed", new Binding("Rows[0].Name")));
        stack.Children.Add(Text("fallback", new Binding("Profile.Naem") { FallbackValue = "fallback value" }));
        stack.Children.Add(Text("nullValue", new Binding(nameof(Model.Optional)) { TargetNullValue = "null value" }));
        stack.Children.Add(Text("snapshot", new Binding(nameof(Model.Name)) { Mode = BindingMode.OneTime }));
        var overridden = Text("overridden", new Binding(nameof(Model.Name)));
        overridden.DataContext = new Model { Name = "local context" };
        stack.Children.Add(overridden);
        stack.Children.Add(Text("explicit", new Binding(nameof(Model.Name)) { Source = new Model { Name = "explicit source" } }));
        stack.Children.Add(Text("emptySource", new Binding(nameof(Model.Name)) { Source = null, FallbackValue = "empty source" }));

        var reference = Named(new TextBlock { Text = "element value", Name = "reference" }, "reference");
        stack.RegisterName(reference.Name, reference);
        stack.Children.Add(reference);
        stack.Children.Add(Text("byName", new Binding(nameof(TextBlock.Text)) { ElementName = reference.Name }));
        var self = Text("self", new Binding(nameof(TextBlock.Tag)) { RelativeSource = RelativeSource.Self });
        self.Tag = "self value";
        stack.Children.Add(self);
        stack.Tag = "ancestor value";
        stack.Children.Add(Text("ancestor", new Binding(nameof(StackPanel.Tag))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(StackPanel), 1),
        }));
        AddDiagnosticControls(stack, state);
        AddRuntimeInspectionControls(stack, state);
        // 末尾追加（不改首个子项语义）：Phase 03 视觉诊断副作用探针，SHARPSIGHT_VISUAL_PROBES=1 时挂载。
        FixtureProbes.WpfVisualProbes.AddTo(stack);
        return stack;
    }

    private static void AddDiagnosticControls(StackPanel panel, FixtureState state)
    {
        var model = state.Model;
        var converted = Named(new TextBox(), "converted");
        converted.SetBinding(TextBox.TextProperty, new Binding(nameof(Model.Name))
        {
            Converter = new TestConverter(), Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.Explicit,
            ConverterParameter = "prefix",
        });
        panel.Children.Add(converted);
        var styled = Named(new TextBlock { Text = "style" }, "styled");
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.BackgroundProperty, Brushes.Blue));
        styled.Style = style;
        panel.Children.Add(styled);
        var animated = Named(new Border { Height = 18, Opacity = 0.2, Background = Brushes.Red }, "animated");
        animated.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.75, 0.75, TimeSpan.FromSeconds(2)));
        panel.Children.Add(animated);
        var coerced = Named(new CoercedBorder { Height = 18, Value = 25 }, "coerced");
        panel.Children.Add(coerced);
        var templatePart = new FrameworkElementFactory(typeof(Border));
        templatePart.SetValue(AutomationProperties.AutomationIdProperty, "templatePart");
        templatePart.SetValue(Border.BackgroundProperty, Brushes.Gold);
        panel.Children.Add(new Control { Height = 18, Template = new ControlTemplate(typeof(Control)) { VisualTree = templatePart } });

        // 有效红 / 本地蓝：动画优先于本地值，覆盖 IsAnimated 与颜色摘要链路。
        var color = Named(new Border { Height = 18, Background = Brushes.Blue }, "colorProbe");
        var colorAnimation = new ObjectAnimationUsingKeyFrames { FillBehavior = FillBehavior.HoldEnd };
        colorAnimation.KeyFrames.Add(new DiscreteObjectKeyFrame(Brushes.Red, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(50))));
        color.BeginAnimation(Border.BackgroundProperty, colorAnimation);
        panel.Children.Add(color);

        // 敏感名：readSourceValue 不得执行 getter，passwordReads 留证。
        var password = Named(new TextBox(), "passwordBox");
        password.SetBinding(TextBox.TextProperty, new Binding(nameof(Model.Password)) { Mode = BindingMode.OneWay });
        panel.Children.Add(password);
        panel.Children.Add(Text("passwordReads", new Binding(nameof(Model.PasswordReads)) { StringFormat = "reads:{0}" }));

        // 复合绑定含敏感成员：目标属性是非敏感 Text，但整条表达式必须按敏感处理。
        var multiSensitive = Named(new TextBlock(), "multiSensitive");
        var sensitiveBinding = new MultiBinding { StringFormat = "{0}|{1}" };
        sensitiveBinding.Bindings.Add(new Binding(nameof(Model.Name)));
        sensitiveBinding.Bindings.Add(new Binding(nameof(Model.Password)));
        multiSensitive.SetBinding(TextBlock.TextProperty, sensitiveBinding);
        panel.Children.Add(multiSensitive);

        var multiText = Named(new TextBlock(), "multiText");
        var plainBinding = new MultiBinding { StringFormat = "{0}/{1}" };
        plainBinding.Bindings.Add(new Binding(nameof(Model.Name)));
        plainBinding.Bindings.Add(new Binding(nameof(Model.WatchValue)));
        multiText.SetBinding(TextBlock.TextProperty, plainBinding);
        panel.Children.Add(multiText);

        // getter 抛异常：只报类型，不泄露消息。
        panel.Children.Add(Text("boomText", new Binding(nameof(Model.Boom)) { FallbackValue = "boom-fallback" }));

        var middleSensitive = Named(new TextBlock(), "middleSensitive");
        middleSensitive.SetBinding(TextBlock.TextProperty, new Binding("Section.Token.Key"));
        panel.Children.Add(middleSensitive);

        var watchBox = Named(new TextBox(), "watchBox");
        watchBox.SetBinding(TextBox.TextProperty, new Binding(nameof(Model.WatchValue)));
        panel.Children.Add(watchBox);
        panel.Children.Add(Text("watchRead", new Binding(nameof(Model.WatchValue))));

        var detachHost = new StackPanel();
        var detachBox = Named(new TextBlock { Text = "detach-target" }, "detachBox");
        detachHost.Children.Add(detachBox);
        panel.Children.Add(detachHost);
        var detach = Named(new Button { Content = "Detach" }, "detach");
        detach.Click += (_, _) => detachHost.Children.Remove(detachBox);
        panel.Children.Add(detach);

        var dual = Named(new TextBlock(), "dualBox");
        dual.SetBinding(TextBlock.TextProperty, new Binding(nameof(Model.Name)));
        dual.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(Model.Name)));
        panel.Children.Add(dual);

        var silent = Named(new Button { Content = "Silent name" }, "silentName");
        silent.Click += (_, _) => model.SetNameSilently("silent-set");
        panel.Children.Add(silent);

        var openChild = Named(new Button { Content = "Open child" }, "openChild");
        openChild.Click += (_, _) =>
        {
            if (state.Child is { IsLoaded: true }) return;
            state.Child = MakeChild(state);
            state.Child.Owner = state.Window;
            state.Child.Show();
        };
        panel.Children.Add(openChild);

        var remove = Named(new Button { Content = "Remove" }, "remove");
        remove.Click += (_, _) =>
        {
            if (state.Panel.Children.Count > 0 && state.Panel.Children[0] is UIElement editor)
                state.Panel.Children.Remove(editor);
        };
        panel.Children.Add(remove);

        // Popup 打开后子内容位于独立 PresentationSource：更新的弹层正常场景。
        var popupBox = Named(new TextBox(), "popupBox");
        popupBox.SetBinding(TextBox.TextProperty, new Binding(nameof(Model.Name)));
        var popup = new System.Windows.Controls.Primitives.Popup
        {
            Child = new StackPanel { Children = { popupBox } },
        };
        var openPopup = Named(new Button { Content = "Open popup" }, "openPopup");
        openPopup.Click += (_, _) => popup.IsOpen = true;
        panel.Children.Add(openPopup);
        panel.Children.Add(popup);

        // 弹层内真实命令：Popup 根上签发并消费；关闭弹层后按脱树拒绝。
        var popupCommandRead = Named(new TextBlock { Text = "popup:0" }, "popupCommandRead");
        panel.Children.Add(popupCommandRead);
        var popupCount = 0;
        var popupSave = Named(new Button { Content = "Popup save" }, "popupSaveButton");
        popupSave.Command = new ProbeCommand(_ => popupCommandRead.Text = $"popup:{++popupCount}");
        popupSave.CommandParameter = "popup-parameter";
        ((StackPanel)popup.Child).Children.Add(popupSave);

        // 观察期动态改名（WPF Name 可随时修改；Avalonia 入树后禁止修改）：Name 敏感条件的动态验证。
        var dynamicName = Named(new TextBox(), "dynamicNameBox");
        dynamicName.SetBinding(TextBox.TextProperty, new Binding(nameof(Model.Name)));
        var rename = Named(new Button { Content = "Rename to Password" }, "renameButton");
        rename.Click += (_, _) => dynamicName.Name = "Password";
        panel.Children.Add(dynamicName);
        panel.Children.Add(rename);

        // 关闭 Popup：子内容随之脱离独立 PresentationSource，更新必须拒绝。
        var closePopup = Named(new Button { Content = "Close popup" }, "closePopup");
        closePopup.Click += (_, _) => popup.IsOpen = false;
        panel.Children.Add(closePopup);

        // 观察中轮换绑定：敏感 Binding → 含敏感子绑定的 MultiBinding → 干净 MultiBinding。
        // WPF 按子绑定路径判定整条表达式，与描述常量无关（对照 Avalonia 的可证实路径降级）。
        var switchBox = Named(new TextBox(), "switchBox");
        var switchStep = 0;
        var cycle = Named(new Button { Content = "Cycle binding" }, "cycleButton");
        cycle.Click += (_, _) =>
        {
            switchStep = (switchStep + 1) % 3;
            switchBox.SetBinding(TextBox.TextProperty, switchStep switch
            {
                1 => Multi(nameof(Model.Password), nameof(Model.Name)),
                2 => Multi(nameof(Model.Name), nameof(Model.WatchValue)),
                _ => new Binding(nameof(Model.Password)) { Mode = BindingMode.OneWay },
            });
        };
        switchBox.SetBinding(TextBox.TextProperty, new Binding(nameof(Model.Password)) { Mode = BindingMode.OneWay });
        panel.Children.Add(switchBox);
        panel.Children.Add(cycle);

        static MultiBinding Multi(string first, string second)
        {
            // 子绑定必须显式 OneWay：Password 是只读属性，TwoWay 会在 Attach 时抛异常终止进程。
            var multi = new MultiBinding { StringFormat = "{0}|{1}", Mode = BindingMode.OneWay };
            multi.Bindings.Add(new Binding(first) { Mode = BindingMode.OneWay });
            multi.Bindings.Add(new Binding(second) { Mode = BindingMode.OneWay });
            return multi;
        }
    }

    // ===== Phase02：DataContext 与命令证据 =====

    private static void AddRuntimeInspectionControls(StackPanel panel, FixtureState state)
    {
        var model = state.Model;

        // DataContext 来源证据：局部 null / 继承 null / 绑定 / 样式（父级身份比较与来源分开）。
        var localNull = Named(new TextBlock { Text = "local-null" }, "localNull");
        localNull.DataContext = null;
        panel.Children.Add(localNull);

        var inheritedNullHost = new StackPanel { DataContext = null };
        var inheritedNull = Named(new TextBlock { Text = "inherited-null" }, "inheritedNull");
        inheritedNullHost.Children.Add(inheritedNull);
        panel.Children.Add(inheritedNullHost);

        var boundContext = Named(new TextBlock { Text = "bound-context" }, "boundContext");
        boundContext.SetBinding(FrameworkElement.DataContextProperty,
            new Binding(nameof(Model.Profile)) { Mode = BindingMode.OneWay });
        panel.Children.Add(boundContext);

        var styledContext = Named(new TextBlock { Text = "styled-context" }, "styledContext");
        var contextStyle = new Style(typeof(TextBlock));
        contextStyle.Setters.Add(new Setter(FrameworkElement.DataContextProperty, model));
        styledContext.Style = contextStyle;
        panel.Children.Add(styledContext);

        // 敏感路径绑定在祖先、子级继承：子级自身没有表达式，只能凭父链来源证据保守传播。
        var sensitiveHost = Named(new StackPanel(), "sensitiveContextHost");
        sensitiveHost.SetBinding(FrameworkElement.DataContextProperty,
            new Binding(nameof(Model.ApiKey)) { Mode = BindingMode.OneWay });
        var inheritedSecret = Named(new TextBlock { Text = "inherited-secret" }, "inheritedSecretContext");
        sensitiveHost.Children.Add(inheritedSecret);
        panel.Children.Add(sensitiveHost);
        panel.Children.Add(Text("apiKeyReads", new Binding(nameof(Model.ApiKeyReads)) { StringFormat = "reads:{0}" }));

        // object-watch(datacontext)：观察期由 Agent 触发的真实 DataContext 切换。
        var watchContext = Named(new TextBlock { Text = "watch-context" }, "watchContextBox");
        panel.Children.Add(watchContext);
        var switchContext = Named(new Button { Content = "Switch context" }, "switchContextButton");
        var switched = false;
        switchContext.Click += (_, _) =>
        {
            switched = !switched;
            watchContext.DataContext = switched ? new Model { Name = "switched" } : model;
        };
        panel.Children.Add(switchContext);

        // 普通 ICommand 槽：本地参数；执行留证到 saveRead。
        var saveRead = Named(new TextBlock { Text = "save:none" }, "saveRead");
        panel.Children.Add(saveRead);
        var saveButton = Named(new Button
        {
            Content = "Save",
            Command = new ProbeCommand(count => saveRead.Text = $"save:{count}"),
            CommandParameter = "save-parameter",
        }, "saveButton");
        panel.Children.Add(saveButton);
        var detachSaveButton = Named(new Button { Content = "Detach command target" }, "detachCommandTargetButton");
        detachSaveButton.Click += (_, _) => panel.Children.Remove(saveButton);
        panel.Children.Add(detachSaveButton);
        var reattachSaveButton = Named(new Button { Content = "Reattach command target" }, "reattachCommandTargetButton");
        reattachSaveButton.Click += (_, _) =>
        {
            if (!panel.Children.Contains(saveButton)) panel.Children.Add(saveButton);
        };
        panel.Children.Add(reattachSaveButton);
        var migrateToChild = Named(new Button { Content = "Move save to child" }, "migrateToChildButton");
        migrateToChild.Click += (_, _) =>
        {
            if (state.Child is not { IsLoaded: true }) return;
            if (panel.Children.Contains(saveButton)) panel.Children.Remove(saveButton);
            if (state.Child.Content is StackPanel childPanel && !childPanel.Children.Contains(saveButton))
                childPanel.Children.Add(saveButton);
        };
        panel.Children.Add(migrateToChild);

        var detachDuringCanExecute = Named(new Button { Content = "Detach during CanExecute" }, "detachDuringCanExecuteButton");
        var detachDuringRead = Named(new TextBlock { Text = "detach-during:0" }, "detachDuringCanExecuteRead");
        var detachDuringCommand = new DetachingCommand(
            () => panel.Children.Remove(detachDuringCanExecute),
            () => detachDuringRead.Text = "detach-during:executed");
        detachDuringCanExecute.Command = detachDuringCommand;
        detachDuringCanExecute.Click += (_, _) => { };
        panel.Children.Add(detachDuringCanExecute);
        panel.Children.Add(detachDuringRead);

        // QA §18：prepare 后由应用改变 CommandParameter → 关联失效。
        var paramRead = Named(new TextBlock { Text = "param:none" }, "paramRead");
        panel.Children.Add(paramRead);
        var parameterButton = Named(new Button
        {
            Content = "Parameter",
            Command = new ProbeCommand(count => paramRead.Text = $"param:{count}"),
            CommandParameter = "param-0",
        }, "parameterButton");
        panel.Children.Add(parameterButton);
        var changeParameter = Named(new Button { Content = "Change parameter" }, "changeParameterButton");
        changeParameter.Click += (_, _) => parameterButton.CommandParameter = "param-1";
        panel.Children.Add(changeParameter);

        // 业务异常带类型与有界消息（覆写 Message 的异常只报类型）。
        var throwButton = Named(new Button { Content = "Throw", Command = new ThrowingCommand() }, "throwButton");
        panel.Children.Add(throwButton);

        // 标准 RoutedCommand：显式 CommandTarget。
        var routedRead = Named(new TextBlock { Text = "routed:none" }, "routedRead");
        panel.Children.Add(routedRead);
        var targetBox = Named(new TextBox(), "commandTargetBox");
        var routed = new RoutedCommand("ProbeRouted", typeof(Program));
        targetBox.CommandBindings.Add(new CommandBinding(routed,
            (sender, args) => { routedRead.Text = "routed:executed"; args.Handled = true; },
            (sender, args) => args.CanExecute = true));
        panel.Children.Add(targetBox);
        var routedButton = Named(new Button
        {
            Content = "Routed",
            Command = routed,
            CommandTarget = targetBox,
        }, "routedButton");
        panel.Children.Add(routedButton);

        // 真实路由：prepare 后由应用改变 CommandTarget → 路由目标关联失效。
        var otherTarget = Named(new TextBox(), "otherCommandTargetBox");
        panel.Children.Add(otherTarget);
        var changeTarget = Named(new Button { Content = "Change target" }, "changeTargetButton");
        changeTarget.Click += (_, _) => routedButton.CommandTarget = otherTarget;
        panel.Children.Add(changeTarget);

        // 标准 RoutedCommand：无 CommandTarget，以控件自身为默认路由目标。
        var defaultRead = Named(new TextBlock { Text = "default:none" }, "defaultRoutedRead");
        panel.Children.Add(defaultRead);
        var defaultRouted = new RoutedCommand("ProbeDefaultRouted", typeof(Program));
        var defaultButton = Named(new Button { Content = "Default routed" }, "defaultRoutedButton");
        defaultButton.Command = defaultRouted;
        defaultButton.CommandBindings.Add(new CommandBinding(defaultRouted,
            (sender, args) => { defaultRead.Text = "default:executed"; args.Handled = true; },
            (sender, args) => args.CanExecute = true));
        panel.Children.Add(defaultButton);
        AddRoutingLifecycleControls(panel);

        // 敏感参数绑定：路径敏感、内容普通（ApiKey），发现只能凭路径屏蔽。
        var apiKeyButton = Named(new Button { Content = "Api key" }, "apiKeyButton");
        apiKeyButton.Command = new ProbeCommand(_ => { });
        apiKeyButton.SetBinding(System.Windows.Controls.Primitives.ButtonBase.CommandParameterProperty,
            new Binding(nameof(Model.ApiKey)) { Mode = BindingMode.OneWay });
        panel.Children.Add(apiKeyButton);

        // 非 DP 命令属性 getter：树枚举不得读它；命令检查读取必须留证（probeReads）。
        var probeReads = Named(new TextBlock { Text = "getter:0" }, "probeReads");
        panel.Children.Add(probeReads);
        var probeExecRead = Named(new TextBlock { Text = "probe-exec:0" }, "probeExecRead");
        panel.Children.Add(probeExecRead);
        var probeCanRead = Named(new TextBlock { Text = "probe-can:0" }, "probeCanRead");
        panel.Children.Add(probeCanRead);
        var probe = Named(new ProbeCommandButton { Content = "Probe" }, "probeButton");
        probe.ReadsRead = probeReads;
        probe.AttemptRead = Named(new TextBlock { Text = "attempt:0" }, "probeAttemptRead");
        panel.Children.Add(probe.AttemptRead);
        probe.ExecuteRead = probeExecRead;
        probe.CanExecuteRead = probeCanRead;
        probe.Command = new ProbeCommand(_ => { });
        probe.CommandParameter = "probe-parameter";
        panel.Children.Add(probe);
        var detachProbe = Named(new Button { Content = "Detach probe" }, "detachProbeButton");
        detachProbe.Click += (_, _) => panel.Children.Remove(probe);
        panel.Children.Add(detachProbe);

        // 候选存在但 DP 当前无值：不构成已确认槽。
        panel.Children.Add(Named(new Button { Content = "No command" }, "nullCommandButton"));

        // 候选槽：prepare 后由应用替换自定义命令属性实例 → 候选关联失效。
        var swapCounting = Named(new Button { Content = "Swap counting" }, "swapCountingButton");
        swapCounting.Click += (_, _) => probe.SwapCounting();
        panel.Children.Add(swapCounting);

        // 武装 getter 抛错/阻塞/脱树与 CanExecute 内换实例：异常、超时、顺序与关联语义的可控触发。
        var armThrow = Named(new Button { Content = "Arm getter throw" }, "probeArmThrowButton");
        armThrow.Click += (_, _) => probe.ArmThrow();
        panel.Children.Add(armThrow);
        var armBlock = Named(new Button { Content = "Arm getter block" }, "probeArmBlockButton");
        armBlock.Click += (_, _) => probe.ArmBlock(4000);
        panel.Children.Add(armBlock);
        var armDetachRead = Named(new Button { Content = "Arm getter detach" }, "probeArmDetachReadButton");
        armDetachRead.Click += (_, _) => probe.ArmDetachOnRead(() => panel.Children.Remove(probe));
        panel.Children.Add(armDetachRead);
        var armCanExecuteSwap = Named(new Button { Content = "Arm CanExecute swap" }, "probeArmCanExecuteSwapButton");
        armCanExecuteSwap.Click += (_, _) => probe.ArmCanExecuteSwap();
        panel.Children.Add(armCanExecuteSwap);
        var armCanExecuteDetach = Named(new Button { Content = "Arm CanExecute detach" }, "probeArmCanExecuteDetachButton");
        armCanExecuteDetach.Click += (_, _) => probe.ArmCanExecuteDetach(() => panel.Children.Remove(probe));
        panel.Children.Add(armCanExecuteDetach);

        // CanExecute=false：查询如实为 false，消费按 CanExecuteRejected 拒绝，业务不执行。
        var rejectRead = Named(new TextBlock { Text = "reject:none" }, "rejectCommandRead");
        panel.Children.Add(rejectRead);
        var rejectButton = Named(new Button { Content = "Reject command" }, "rejectCommandButton");
        rejectButton.Command = new ProbeCommand(_ => rejectRead.Text = "reject:executed") { Allowed = false };
        rejectButton.CommandParameter = "reject-parameter";
        panel.Children.Add(rejectButton);
    }

    private static void AddRoutingLifecycleControls(StackPanel panel)
    {
        var counts = Named(new TextBlock { Text = "route:0:0" }, "routeLifecycleRead");
        var target = new System.Windows.Documents.Run("Route target");
        var host = new TextBlock(target);
        var command = new RoutedCommand("ProbeRouteLifecycle", typeof(Program));
        var queries = 0;
        var executions = 0;
        var removeDuringQuery = false;
        target.CommandBindings.Add(new CommandBinding(command,
            (_, args) =>
            {
                counts.Text = $"route:{queries}:{++executions}";
                args.Handled = true;
            },
            (_, args) =>
            {
                counts.Text = $"route:{++queries}:{executions}";
                if (removeDuringQuery) host.Inlines.Remove(target);
                args.CanExecute = true;
                args.Handled = true;
            }));
        var owner = Named(new RouteCommandControl { Command = command, CommandTarget = target, Height = 10 }, "routeLifecycleOwner");
        panel.Children.Add(owner);
        panel.Children.Add(host);
        panel.Children.Add(counts);

        var detach = Named(new Button(), "detachRouteLifecycleTarget");
        detach.Click += (_, _) => host.Inlines.Remove(target);
        panel.Children.Add(detach);
        var arm = Named(new Button(), "armRouteLifecycleDetach");
        arm.Click += (_, _) => removeDuringQuery = true;
        panel.Children.Add(arm);
    }

    private sealed class RouteCommandControl : FrameworkElement, ICommandSource
    {
        public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(nameof(Command),
            typeof(ICommand), typeof(RouteCommandControl));
        public static readonly DependencyProperty CommandParameterProperty = DependencyProperty.Register(nameof(CommandParameter),
            typeof(object), typeof(RouteCommandControl));
        public static readonly DependencyProperty CommandTargetProperty = DependencyProperty.Register(nameof(CommandTarget),
            typeof(IInputElement), typeof(RouteCommandControl));

        public ICommand? Command
        {
            get => (ICommand?)GetValue(CommandProperty);
            set => SetValue(CommandProperty, value);
        }

        public object? CommandParameter => GetValue(CommandParameterProperty);

        public IInputElement? CommandTarget
        {
            get => (IInputElement?)GetValue(CommandTargetProperty);
            set => SetValue(CommandTargetProperty, value);
        }
    }

    private sealed class ProbeCommand(Action<int> notify, Action? onCanExecute = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public int Executions { get; private set; }

        public bool Allowed { get; set; } = true;

        public bool CanExecute(object? parameter)
        {
            onCanExecute?.Invoke();
            return Allowed;
        }

        public void Execute(object? parameter)
        {
            Executions++;
            notify(Executions);
        }
    }

    private sealed class ThrowingCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
            => throw new InvalidOperationException("business-secret-message");
    }

    private sealed class DetachingCommand(Action detach, Action execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public int Executions { get; private set; }

        public bool CanExecute(object? parameter)
        {
            detach();
            return true;
        }

        public void Execute(object? parameter)
        {
            Executions++;
            execute();
        }
    }

    private sealed class ProbeCommandButton : Button
    {
        private ProbeCommand _counting;
        private int _reads;
        private int _attempts;
        private int _canExecuteCalls;
        private bool _throwOnRead;
        private bool _swapOnCanExecute;
        private int _blockMilliseconds;
        private Action? _detachOnRead;
        private Action? _detachOnCanExecute;

        public ProbeCommandButton() => _counting = new ProbeCommand(OnCountingExecuted, OnCountingCanExecute);

        public TextBlock? ReadsRead { get; set; }

        public TextBlock? AttemptRead { get; set; }

        public TextBlock? ExecuteRead { get; set; }

        public TextBlock? CanExecuteRead { get; set; }

        /// <summary>非 DP 命令属性 getter 的执行计数：树枚举不得读它，命令检查读取必须留证。</summary>
        public int CommandPropertyReads => _reads;

        public ICommand CountingCommand
        {
            get
            {
                // 尝试计数先于成败入账：抛错的尝试可见，但不改动成功读数。
                _attempts++;
                if (AttemptRead is not null) AttemptRead.Text = $"attempt:{_attempts}";
                if (_throwOnRead)
                {
                    _throwOnRead = false;
                    throw new InvalidOperationException("probe-getter-secret");
                }
                if (_detachOnRead is { } detach)
                {
                    _detachOnRead = null;
                    detach();
                }
                if (_blockMilliseconds > 0)
                {
                    var milliseconds = _blockMilliseconds;
                    _blockMilliseconds = 0;
                    System.Threading.Thread.Sleep(milliseconds);
                }
                _reads++;
                if (ReadsRead is not null) ReadsRead.Text = $"getter:{_reads}";
                return _counting;
            }
        }

        /// <summary>武装 getter 抛错：下次读取失败，失败读取不计入成功读数。</summary>
        public void ArmThrow() => _throwOnRead = true;

        /// <summary>武装 getter 内脱树：下次读取先把宿主移出树，再返回命令。</summary>
        public void ArmDetachOnRead(Action detach) => _detachOnRead = detach;

        /// <summary>武装 getter 阻塞：下次读取在 UI 线程停留指定时长，用于超时语义验证。</summary>
        public void ArmBlock(int milliseconds) => _blockMilliseconds = milliseconds;

        /// <summary>武装 CanExecute 内替换候选实例：Execute 前的重核必须按关联变化拒绝。</summary>
        public void ArmCanExecuteSwap() => _swapOnCanExecute = true;

        /// <summary>武装 CanExecute 内脱树：ui_action 的执行路径必须在 Execute 前中止。</summary>
        public void ArmCanExecuteDetach(Action detach) => _detachOnCanExecute = detach;

        /// <summary>应用侧替换候选命令实例：prepare 后的票据必须因关联变化被拒绝。</summary>
        public void SwapCounting() => _counting = new ProbeCommand(OnCountingExecuted, OnCountingCanExecute);

        private void OnCountingCanExecute()
        {
            _canExecuteCalls++;
            if (CanExecuteRead is not null) CanExecuteRead.Text = $"probe-can:{_canExecuteCalls}";
            if (_swapOnCanExecute)
            {
                _swapOnCanExecute = false;
                _counting = new ProbeCommand(OnCountingExecuted, OnCountingCanExecute);
            }
            if (_detachOnCanExecute is { } detach)
            {
                _detachOnCanExecute = null;
                detach();
            }
        }

        private void OnCountingExecuted(int count)
        {
            if (ExecuteRead is not null) ExecuteRead.Text = $"probe-exec:{count}";
        }
    }

    private static Window MakeChild(FixtureState state)
    {
        var stack = new StackPanel { DataContext = state.Model };
        var childBox = Named(new TextBox(), "childBox");
        childBox.SetBinding(TextBox.TextProperty, new Binding(nameof(Model.Name)));
        stack.Children.Add(childBox);
        var window = new Window { Title = "child", Width = 320, Height = 160, ShowActivated = false, Content = stack };
        var close = Named(new Button { Content = "Close child" }, "closeChild");
        close.Click += (_, _) => window.Close();
        stack.Children.Add(close);

        // 子窗口（独立 PresentationSource）内的真实命令：读数留在主面板，窗口关闭后仍可核验。
        var childCommandRead = Named(new TextBlock { Text = "child:0" }, "childCommandRead");
        state.Panel.Children.Add(childCommandRead);
        var childCount = 0;
        var childCommandButton = Named(new Button { Content = "Child command" }, "childCommandButton");
        childCommandButton.Command = new ProbeCommand(_ => childCommandRead.Text = $"child:{++childCount}");
        childCommandButton.CommandParameter = "child-parameter";
        stack.Children.Add(childCommandButton);
        return window;
    }

    private static void MarkNodeLevelValidation(StackPanel panel)
    {
        var dual = panel.Children.OfType<TextBlock>().FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "dualBox");
        if (dual is null) return;
        var tooltip = BindingOperations.GetBindingExpression(dual, FrameworkElement.ToolTipProperty);
        if (tooltip is null) return;
        Validation.MarkInvalid(tooltip, new ValidationError(new ExceptionValidationRule(), tooltip, "节点级错误", null));
    }

    private static TextBlock Text(string id, Binding binding)
    {
        var target = Named(new TextBlock(), id);
        target.SetBinding(TextBlock.TextProperty, binding);
        return target;
    }

    private static T Named<T>(T element, string id) where T : DependencyObject
    {
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }
}
