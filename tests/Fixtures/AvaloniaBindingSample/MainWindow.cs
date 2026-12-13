using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Styling;

namespace AvaloniaBindingSample;

/// <summary>
/// Phase 01 绑定诊断探针（代码构建，无 XAML）：
/// nameBox=TwoWay+Explicit 绑定；nameBlock=OneWay 源侧读数；plainBox/plainBlock=无绑定本地值；
/// multiBox=MultiBinding 表达式（不覆盖 UpdateSource/UpdateTarget）；silentBlock=静默源（验证 UpdateTarget）；
/// tempBox=可脱离树的绑定目标；secretBox=PasswordChar 敏感目标；passwordNameBox=Name 敏感；
/// convBox=回写抛错转换器（绑定日志证据）；colorLocal/colorStyled=本地蓝与样式红；
/// bumpButton=改名触发 PropertyChanged；removeButton=把 tempBox 移出视觉树但保持节点存活。
/// rebindBox=观察期重绑（Name↔Secret 切换、可解除绑定），验证敏感判定按变化时点重新求值；
/// dynamicPwdBox/dynamicAutoIdBox=观察期动态开启 PasswordChar/AutomationId（Name 入树后不可改，见 WPF 夹具）；
/// secondBox=第二窗口绑定目标（多窗口与窗口关闭）；popupBox=Popup 内绑定目标（弹层正常场景）。
/// Phase 02 运行时对象探针：dc* 节点=DataContext 值来源与父级比较（继承/局部/样式/绑定/弹层/祖先敏感），
/// save/reject/throw/secretParam/dual/direct/clr 命令目标=命令槽发现、参数证据与执行（见 RuntimeProbeControls）；
/// counting/ticketDetach/actionDetach/migrate/popupSave=命令附件（根）判定（真实 IPC 计数、CanExecute 内脱树、
/// 迁移新 TopLevel、弹层与独立对象命令保留）。
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly SampleViewModel _vm = new();
    private TextBox? _detached;
    private Button? _detachedCommand;
    private Window? _secondWindow;
    // 脱树后夹具必须保持强引用：节点注册表只持弱引用，否则节点会失效。
    private DualCommandControl? _detachedCounting;
    private DualCommandControl? _detachedTicketProbe;
    private DualCommandControl? _detachedActionProbe;
    private Window? _migratedWindow;

    public MainWindow()
    {
        Title = "Avalonia 绑定诊断探针";
        Width = 520;
        Height = 820;
        // 测试台面不主动抢前台。
        ShowActivated = false;

        // 样式来源的红色背景（无本地 setter）：有效值应是可读颜色摘要，局部值应为 Unset。
        Styles.Add(new Style(x => x.OfType<Button>().Class("red-bg"))
        {
            Setters = { new Setter(Button.BackgroundProperty, Brushes.Red) },
        });

        // Phase 02：样式来源的 DataContext（Style 优先级证据，无本地 setter）。
        Styles.Add(new Style(x => x.OfType<TextBlock>().Class("dc-styled"))
        {
            Setters = { new Setter(StyledElement.DataContextProperty, "styled-context") },
        });

        var nameBox = new TextBox();
        SetId(nameBox, "nameBox");
        nameBox.Bind(TextBox.TextProperty, new Binding(nameof(SampleViewModel.Name))
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.Explicit,
        });

        var nameBlock = new TextBlock();
        SetId(nameBlock, "nameBlock");
        nameBlock.Bind(TextBlock.TextProperty, new Binding(nameof(SampleViewModel.Name)));

        // 无绑定、本地 Text、继承 DataContext：未观察到表达式，但 DataContext 仍在。
        var plainBox = new TextBox { Text = "local-plain" };
        SetId(plainBox, "plainBox");

        // TextBlock 的纯本地 Text：未被 current value 覆盖，用于正向验证 Local 证据。
        var plainBlock = new TextBlock { Text = "plain-text" };
        SetId(plainBlock, "plainBlock");

        // MultiBinding 表达式不覆盖 UpdateSource/UpdateTarget：显式更新必须 Unsupported。
        var multiBox = new TextBox();
        SetId(multiBox, "multiBox");
        multiBox.Bind(TextBox.TextProperty, new MultiBinding
        {
            Bindings =
            {
                new Binding(nameof(SampleViewModel.Name)),
                new Binding(nameof(SampleViewModel.Profile) + "." + nameof(ProfileInfo.City)),
            },
            Converter = new JoinMultiConverter(),
        });

        // 源静默变化（不触发通知）的目标：UpdateTarget 必须真实重新读取源。
        var silentBlock = new TextBlock();
        SetId(silentBlock, "silentBlock");
        silentBlock.Bind(TextBlock.TextProperty, new Binding(nameof(SampleViewModel.SilentName)));

        // 普通控件绑定 Secret：可见的敏感描述必须参与有效值脱敏（无 PasswordChar/敏感控件名）。
        var secretBlock = new TextBlock();
        SetId(secretBlock, "secretBlock");
        secretBlock.Bind(TextBlock.TextProperty, new Binding(nameof(SampleViewModel.Secret)));

        var tempBox = new TextBox();
        SetId(tempBox, "tempBox");
        tempBox.Bind(TextBox.TextProperty, new Binding(nameof(SampleViewModel.Name)));

        // 敏感目标（PasswordChar）：Inspect/Watch/Probe 必须进程内屏蔽明文。
        var secretBox = new TextBox { PasswordChar = '●' };
        SetId(secretBox, "secretBox");
        secretBox.Bind(TextBox.TextProperty, new Binding(nameof(SampleViewModel.Secret))
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.Explicit,
        });

        // 控件名命中敏感名单（Name="Password"），与 PasswordChar 无关：验证 name 参与判定。
        var passwordNameBox = new TextBox { Name = "Password" };
        SetId(passwordNameBox, "passwordNameBox");
        passwordNameBox.Bind(TextBox.TextProperty, new Binding(nameof(SampleViewModel.Name)));

        // 回写/转换抛错的更新场景由 logBox 覆盖（见下）。

        // 初始转换成功、源变为 Beta 后 Convert 抛错：显式 UpdateTarget 的真实框架错误路径留下日志证据。
        var logBox = new TextBox();
        SetId(logBox, "logBox");
        logBox.Bind(TextBox.TextProperty, new Binding(nameof(SampleViewModel.SilentName))
        {
            Converter = new ThrowOnBetaConverter(),
        });

        var colorLocal = new Button { Content = "本地蓝", Background = Brushes.Blue };
        SetId(colorLocal, "colorLocalButton");

        // Border 无主题绑定：真正的纯本地值（Button 主题可能带低优先级模板/主题绑定）。
        var colorLocalBorder = new Border { Background = Brushes.Blue, Width = 40, Height = 20 };
        SetId(colorLocalBorder, "colorLocalBorder");

        var colorStyled = new Button { Content = "样式红", Classes = { "red-bg" } };
        SetId(colorStyled, "colorStyledButton");

        var errorButton = new Button { Content = "切换名称错误" };
        SetId(errorButton, "errorButton");
        errorButton.Click += (_, _) => _vm.ToggleNameError();

        var errorRead = new TextBlock { Text = "错误:0" };
        SetId(errorRead, "errorRead");
        _vm.ErrorsChanged += (_, _) => errorRead.Text = $"错误:{(_vm.HasErrors ? 1 : 0)}";

        var bumpCount = 0;
        var bumpButton = new Button { Content = "改名" };
        SetId(bumpButton, "bumpButton");
        bumpButton.Click += (_, _) => _vm.Name = $"Name-{++bumpCount}";

        var silentButton = new Button { Content = "静默改名" };
        SetId(silentButton, "silentButton");
        silentButton.Click += (_, _) => _vm.ChangeSilentName();

        var mcpHistoryTarget = new TextBlock();
        SetId(mcpHistoryTarget, "mcpHistoryTarget");
        var mcpHistoryTrigger = new Button { Content = "触发无效绑定" };
        SetId(mcpHistoryTrigger, "mcpBindingHistoryTrigger");
        mcpHistoryTrigger.Click += (_, _) => mcpHistoryTarget.Bind(TextBlock.TextProperty, new Binding("MissingHistoryMember"));

        var removeButton = new Button { Content = "移出 tempBox" };
        SetId(removeButton, "removeButton");

        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(12) };
        panel.Children.Add(mcpHistoryTrigger);
        panel.Children.Add(mcpHistoryTarget);
        panel.Children.Add(nameBox);
        panel.Children.Add(nameBlock);
        panel.Children.Add(plainBox);
        panel.Children.Add(plainBlock);
        panel.Children.Add(multiBox);
        panel.Children.Add(silentBlock);
        panel.Children.Add(secretBlock);
        panel.Children.Add(tempBox);
        panel.Children.Add(secretBox);
        panel.Children.Add(passwordNameBox);
        panel.Children.Add(logBox);
        panel.Children.Add(colorLocal);
        panel.Children.Add(colorLocalBorder);
        panel.Children.Add(colorStyled);
        panel.Children.Add(errorButton);
        panel.Children.Add(errorRead);
        panel.Children.Add(bumpButton);
        panel.Children.Add(silentButton);
        panel.Children.Add(removeButton);
        // 移出视觉树但保持强引用：节点注册表仍可解析，IsAttachedToVisualTree=false。
        removeButton.Click += (_, _) =>
        {
            panel.Children.Remove(tempBox);
            _detached = tempBox;
        };

        // ===== 观察期动态脱敏（P1-03）：重绑、PasswordChar/Name/AutomationId 动态开启 =====

        var rebindBox = new TextBox();
        SetId(rebindBox, "rebindBox");
        IDisposable rebindSubscription = rebindBox.Bind(TextBox.TextProperty,
            new Binding(nameof(SampleViewModel.Name)) { Mode = BindingMode.TwoWay });
        var rebindSensitive = false;
        var rebindButton = new Button { Content = "切换敏感绑定" };
        SetId(rebindButton, "rebindButton");
        rebindButton.Click += (_, _) =>
        {
            rebindSensitive = !rebindSensitive;
            rebindSubscription = rebindBox.Bind(TextBox.TextProperty,
                new Binding(rebindSensitive ? nameof(SampleViewModel.Secret) : nameof(SampleViewModel.Name))
                { Mode = BindingMode.TwoWay });
        };
        var unbindButton = new Button { Content = "解除绑定并写本地值" };
        SetId(unbindButton, "unbindButton");
        unbindButton.Click += (_, _) =>
        {
            // 解除后无可读表达式描述：观察到的敏感旧值必须按缺证据保守继续屏蔽。
            rebindSubscription.Dispose();
            rebindBox.Text = "local-after-unbind";
        };

        var dynamicPwdBox = new TextBox();
        SetId(dynamicPwdBox, "dynamicPwdBox");
        dynamicPwdBox.Bind(TextBox.TextProperty, new Binding(nameof(SampleViewModel.Name)));
        var pwdCharButton = new Button { Content = "开启 PasswordChar" };
        SetId(pwdCharButton, "pwdCharButton");
        pwdCharButton.Click += (_, _) => dynamicPwdBox.PasswordChar = '●';

        // 注：Avalonia 的 StyledElement.Name 一旦入树（styles applied）即禁止修改，
        // 动态 Name 敏感场景由 WPF 夹具覆盖；此处用可动态修改的 AutomationId 等价验证。
        var dynamicAutoIdBox = new TextBox();
        SetId(dynamicAutoIdBox, "dynamicAutoIdBox");
        dynamicAutoIdBox.Bind(TextBox.TextProperty, new Binding(nameof(SampleViewModel.Name)));
        var autoIdToggleButton = new Button { Content = "AutomationId 改为 token" };
        SetId(autoIdToggleButton, "autoIdToggleButton");
        autoIdToggleButton.Click += (_, _) =>
            AutomationProperties.SetAutomationId(dynamicAutoIdBox, "token");

        // ===== 第二窗口与 Popup：更新/观察的多窗口与弹层正常场景、窗口关闭失效 =====

        var openSecond = new Button { Content = "打开第二窗口" };
        SetId(openSecond, "openSecondButton");
        openSecond.Click += (_, _) =>
        {
            if (_secondWindow is { IsVisible: true }) return;
            var second = new Window
            {
                Title = "第二窗口", Width = 320, Height = 200, ShowActivated = false, DataContext = _vm,
            };
            var secondBox = new TextBox();
            SetId(secondBox, "secondBox");
            secondBox.Bind(TextBox.TextProperty,
                new Binding(nameof(SampleViewModel.Name)) { Mode = BindingMode.TwoWay });
            second.Content = secondBox;
            _secondWindow = second;
            second.Show(this);
        };
        var closeSecond = new Button { Content = "关闭第二窗口" };
        SetId(closeSecond, "closeSecondButton");
        closeSecond.Click += (_, _) => _secondWindow?.Close();

        var popupBox = new TextBox();
        SetId(popupBox, "popupBox");
        popupBox.Bind(TextBox.TextProperty,
            new Binding(nameof(SampleViewModel.Name)) { Mode = BindingMode.TwoWay });
        // Phase 02：弹层内层容器给出节点，用于验证 Popup 声明链上的父级比较证据。
        var popupPanel = new StackPanel { Children = { popupBox } };
        SetId(popupPanel, "popupPanel");
        var popup = new Popup { Child = popupPanel };
        var openPopup = new Button { Content = "打开弹层" };
        SetId(openPopup, "openPopupButton");
        openPopup.Click += (_, _) => popup.IsOpen = true;
        var closePopup = new Button { Content = "关闭弹层" };
        SetId(closePopup, "closePopupButton");
        closePopup.Click += (_, _) => popup.IsOpen = false;

        // Phase 02-R1：弹层内命令目标（Popup 根上的有效命令保留执行）；读数留在主面板便于 ui_get。
        var popupCommandRead = new TextBlock { Text = "popup:0" };
        SetId(popupCommandRead, "popupCommandRead");
        var popupSaveButton = new Button { Content = "弹层保存", CommandParameter = "popup-parameter" };
        SetId(popupSaveButton, "popupSaveButton");
        var popupSaveCount = 0;
        popupSaveButton.Command = new ProbeCommand(p => popupCommandRead.Text = $"popup:{++popupSaveCount}:{p}");
        popupPanel.Children.Add(popupSaveButton);

        // ===== 不可证实描述的重绑（复审中危）：MultiBinding/Observable 常量描述不含路径 =====

        var observableSource = new TextObservable("obs-initial");
        var observableBox = new TextBox();
        SetId(observableBox, "observableBox");
        observableBox.Bind(TextBox.TextProperty, observableSource);
        var observableButton = new Button { Content = "Observable 推值" };
        SetId(observableButton, "observableButton");
        observableButton.Click += (_, _) => observableSource.Set("obs-arbitrary-text");

        var multiSensitiveBox = new TextBox();
        SetId(multiSensitiveBox, "multiSensitiveBox");
        multiSensitiveBox.Bind(TextBox.TextProperty, new MultiBinding
        {
            Bindings =
            {
                new Binding(nameof(SampleViewModel.Name)),
                new Binding(nameof(SampleViewModel.Secret)),
            },
            Converter = new JoinMultiConverter(),
        });

        // 多段路径描述格式探针（复核单段/多段描述是否都是框架路径构建产物）。
        var pathProbe = new TextBlock();
        SetId(pathProbe, "pathProbe");
        pathProbe.Bind(TextBlock.TextProperty,
            new Binding(nameof(SampleViewModel.Profile) + "." + nameof(ProfileInfo.City)));

        // rebindBox 上把绑定切到「子路径不可公开读」的 MultiBinding / Observable，
        // 再切回可证实路径的 Name：验证只有可证实路径描述才能解除屏蔽。
        var unverifiableStep = 0;
        var unverifiableButton = new Button { Content = "切到不可证实绑定" };
        SetId(unverifiableButton, "unverifiableButton");
        unverifiableButton.Click += (_, _) =>
        {
            unverifiableStep = (unverifiableStep + 1) % 3;
            rebindSubscription = unverifiableStep switch
            {
                1 => rebindBox.Bind(TextBox.TextProperty, new MultiBinding
                {
                    Bindings =
                    {
                        new Binding(nameof(SampleViewModel.Name)),
                        new Binding(nameof(SampleViewModel.Secret)),
                    },
                    Converter = new JoinMultiConverter(),
                }),
                2 => rebindBox.Bind(TextBox.TextProperty, observableSource),
                _ => rebindBox.Bind(TextBox.TextProperty,
                    new Binding(nameof(SampleViewModel.Name)) { Mode = BindingMode.TwoWay }),
            };
        };

        panel.Children.Add(rebindBox);
        panel.Children.Add(rebindButton);
        panel.Children.Add(unbindButton);
        panel.Children.Add(dynamicPwdBox);
        panel.Children.Add(pwdCharButton);
        panel.Children.Add(dynamicAutoIdBox);
        panel.Children.Add(autoIdToggleButton);
        panel.Children.Add(openSecond);
        panel.Children.Add(closeSecond);
        panel.Children.Add(openPopup);
        panel.Children.Add(closePopup);
        panel.Children.Add(popup);
        panel.Children.Add(observableBox);
        panel.Children.Add(observableButton);
        panel.Children.Add(multiSensitiveBox);
        panel.Children.Add(unverifiableButton);
        panel.Children.Add(pathProbe);

        // ===== Phase 02：DataContext 父级比较与值来源证据 =====

        // 继承来源（Inherited）：panel 内不设本地值，父级比较应为 SameReference。
        var dcChild = new TextBlock { Text = "dc-child" };
        SetId(dcChild, "dcChildBlock");

        // 局部覆盖：本地 DataContext 指向另一对象（LocalValue + Different）。
        var dcOverride = new TextBlock { Text = "dc-override", DataContext = new ProfileInfo() };
        SetId(dcOverride, "dcOverrideBlock");

        // 局部 null：LocalValue 优先级 + Null 证据，父级非空 → Different。
        var dcNull = new TextBlock { Text = "dc-null" };
        SetId(dcNull, "dcNullBlock");
        dcNull.DataContext = null;

        // 样式来源（Style 优先级）与绑定来源（LocalValue+Expression）的 DataContext。
        var dcStyled = new TextBlock { Text = "dc-styled", Classes = { "dc-styled" } };
        SetId(dcStyled, "dcStyledBlock");
        var dcBound = new TextBlock { Text = "dc-bound" };
        SetId(dcBound, "dcBoundBlock");
        dcBound.Bind(StyledElement.DataContextProperty,
            new Binding(nameof(SampleViewModel.Name)) { Source = _vm });

        // 切换子节点本地 DataContext：SameReference ↔ Different 的复检与变化观察。
        var dcToggleButton = new Button { Content = "切换子上下文" };
        SetId(dcToggleButton, "dcToggleButton");
        var dcToggled = false;
        dcToggleButton.Click += (_, _) =>
        {
            dcToggled = !dcToggled;
            dcChild.DataContext = dcToggled ? new ProfileInfo() : _vm;
        };

        // 祖先敏感防护：宿主把 DataContext 绑定到敏感段（Token，普通自由文本），
        // Inherited 的子级必须沿父链保守屏蔽同一对象，不能当普通文本返回。
        var sensitiveDcHost = new StackPanel();
        SetId(sensitiveDcHost, "sensitiveDcHost");
        sensitiveDcHost.Bind(StyledElement.DataContextProperty,
            new Binding(nameof(SampleViewModel.Token)) { Source = _vm });
        var sensitiveDcChild = new TextBlock { Text = "dc-sensitive-child" };
        SetId(sensitiveDcChild, "sensitiveDcChildBlock");
        sensitiveDcHost.Children.Add(sensitiveDcChild);

        // ===== Phase 02：命令槽、参数与执行证据 =====

        var saveRead = new TextBlock { Text = "保存:0" };
        SetId(saveRead, "saveRead");
        var saveCount = 0;
        var saveButton = new Button { Content = "保存", CommandParameter = "save-parameter" };
        SetId(saveButton, "saveButton");
        saveButton.Command = new ProbeCommand(p => saveRead.Text = $"保存:{++saveCount}:{p}");
        var detachCommandButton = new Button { Content = "移除命令控件" };
        SetId(detachCommandButton, "detachCommandButton");
        detachCommandButton.Click += (_, _) =>
        {
            _detachedCommand = saveButton;
            panel.Children.Remove(saveButton);
        };
        var reattachCommandButton = new Button { Content = "重新挂载命令控件" };
        SetId(reattachCommandButton, "reattachCommandButton");
        reattachCommandButton.Click += (_, _) =>
        {
            if (_detachedCommand is { } detached && !panel.Children.Contains(detached)) panel.Children.Add(detached);
        };

        // 准备票据后更换控件参数：关联失效证据（AssociationChanged）与业务计数不变。
        var changeParamButton = new Button { Content = "更换命令参数" };
        SetId(changeParamButton, "changeParamButton");
        changeParamButton.Click += (_, _) => saveButton.CommandParameter = "replacement-parameter";

        var rejectButton = new Button { Content = "拒绝命令", CommandParameter = "reject-parameter" };
        SetId(rejectButton, "rejectButton");
        var rejectCommand = new ProbeCommand(_ => rejectButton.Content = "不应执行");
        rejectCommand.Allowed = false;
        rejectButton.Command = rejectCommand;

        var throwButton = new Button { Content = "抛错命令" };
        SetId(throwButton, "throwButton");
        throwButton.Command = new ProbeCommand(_ => throw new InvalidOperationException("phase02-secret-probe"));

        // CommandParameter 绑定敏感段（Token）：普通自由文本按表达式描述证据整槽屏蔽。
        var secretParamRead = new TextBlock { Text = "token:未执行" };
        SetId(secretParamRead, "secretParamRead");
        var secretParamButton = new Button { Content = "敏感参数命令" };
        SetId(secretParamButton, "secretParamButton");
        secretParamButton.Command = new ProbeCommand(p => secretParamRead.Text = $"token:{p}");
        secretParamButton.Bind(Button.CommandParameterProperty, new Binding(nameof(SampleViewModel.Token)));

        var dualRead = new TextBlock { Text = "dual:0" };
        SetId(dualRead, "dualRead");
        var dual = new DualCommandControl();
        SetId(dual, "dualCommandTarget");
        dual.LeftCommand = new ProbeCommand(p => dualRead.Text = $"左:{p}");
        dual.LeftCommandParameter = "left-parameter";
        dual.RightCommand = new ProbeCommand(p => dualRead.Text = $"右:{p}");
        dual.RightCommandParameter = "right-parameter";

        var directRead = new TextBlock { Text = "direct:0" };
        SetId(directRead, "directRead");
        var direct = new DirectCommandControl();
        SetId(direct, "directCommandTarget");
        direct.DirectCommand = new ProbeCommand(p => directRead.Text = $"direct:{p}");

        var clrRead = new TextBlock { Text = "clr:0" };
        SetId(clrRead, "clrRead");
        var clrSource = new ClrCommandSourceControl();
        SetId(clrSource, "clrSourceTarget");
        clrSource.Command = new ProbeCommand(p => clrRead.Text = $"clr:{p}");
        clrSource.CommandParameter = "clr-parameter";

        // 无可安全读取的参数槽：发现给出 ParameterKnown=false，执行须显式参数形式。
        var bareRead = new TextBlock { Text = "bare:0" };
        SetId(bareRead, "bareRead");
        var bare = new BareCommandControl();
        SetId(bare, "bareCommandTarget");
        bare.BareCommand = new ProbeCommand(p => bareRead.Text = $"bare:{p ?? "null"}");

        // ===== Phase 02-R1：命令附件（根）判定探针 =====

        // 非按钮命令目标：框架不会自动查询 CanExecute，读数只来自真实 IPC 调用。
        var countingProbeRead = new TextBlock { Text = "can:0,exec:0" };
        SetId(countingProbeRead, "countingProbeRead");
        var countingRead = new TextBlock { Text = "count:0" };
        SetId(countingRead, "countingRead");
        var countingTarget = new DualCommandControl();
        SetId(countingTarget, "countingCommandTarget");
        var countingCommand = new CountingCommand(
            (can, exec) => countingProbeRead.Text = $"can:{can},exec:{exec}",
            (exec, parameter) => countingRead.Text = $"count:{exec}:{parameter}");
        countingTarget.LeftCommand = countingCommand;
        countingTarget.LeftCommandParameter = "count-parameter";
        var armCountingBlock = new Button { Content = "阻塞计数命令 CanExecute" };
        SetId(armCountingBlock, "armCountingBlock");
        armCountingBlock.Click += (_, _) => countingCommand.BlockNextCanExecuteMilliseconds = 4000;
        var detachCountingButton = new Button { Content = "移除计数命令控件" };
        SetId(detachCountingButton, "detachCountingButton");
        detachCountingButton.Click += (_, _) =>
        {
            _detachedCounting = countingTarget;
            panel.Children.Remove(countingTarget);
        };

        // CanExecute 内脱树的票据：消费时 Agent 的 CanExecute 查询触发脱树，Execute 不得再被调用。
        var ticketDetachRead = new TextBlock { Text = "can:0,exec:0" };
        SetId(ticketDetachRead, "ticketDetachRead");
        var ticketDetachTarget = new DualCommandControl();
        SetId(ticketDetachTarget, "ticketDetachTarget");
        ticketDetachTarget.LeftCommand = new DetachingCommand(
            () =>
            {
                _detachedTicketProbe = ticketDetachTarget;
                panel.Children.Remove(ticketDetachTarget);
            },
            (can, exec) => ticketDetachRead.Text = $"can:{can},exec:{exec}");
        ticketDetachTarget.LeftCommandParameter = "detach-parameter";

        // CanExecute 内脱树的 ui_action：执行路径的 CanExecute 触发脱树后必须拒绝。
        var actionDetachRead = new TextBlock { Text = "can:0,exec:0" };
        SetId(actionDetachRead, "actionDetachRead");
        var actionDetachTarget = new DualCommandControl();
        SetId(actionDetachTarget, "actionDetachTarget");
        actionDetachTarget.LeftCommand = new DetachingCommand(
            () =>
            {
                _detachedActionProbe = actionDetachTarget;
                panel.Children.Remove(actionDetachTarget);
            },
            (can, exec) => actionDetachRead.Text = $"can:{can},exec:{exec}");
        actionDetachTarget.LeftCommandParameter = "detach-parameter";

        // 迁移到新 TopLevel：旧票据按操作检查点的根比较拒绝；新根上的票据照常执行。
        var migrateCommandButton = new Button { Content = "迁移到新窗口" };
        SetId(migrateCommandButton, "migrateCommandButton");
        migrateCommandButton.Click += (_, _) =>
        {
            if (_migratedWindow is { IsVisible: true }) return;
            var window = new Window
            {
                Title = "命令迁移目标窗口",
                Width = 320,
                Height = 200,
                ShowActivated = false,
                DataContext = _vm,
            };
            panel.Children.Remove(saveButton);
            window.Content = new StackPanel { Spacing = 6, Margin = new Thickness(12), Children = { saveButton } };
            _migratedWindow = window;
            window.Show(this);
        };

        panel.Children.Add(dcChild);
        panel.Children.Add(dcOverride);
        panel.Children.Add(dcNull);
        panel.Children.Add(dcStyled);
        panel.Children.Add(dcBound);
        panel.Children.Add(dcToggleButton);
        panel.Children.Add(sensitiveDcHost);
        panel.Children.Add(saveButton);
        panel.Children.Add(saveRead);
        panel.Children.Add(detachCommandButton);
        panel.Children.Add(reattachCommandButton);
        panel.Children.Add(changeParamButton);
        panel.Children.Add(rejectButton);
        panel.Children.Add(throwButton);
        panel.Children.Add(secretParamButton);
        panel.Children.Add(secretParamRead);
        panel.Children.Add(dual);
        panel.Children.Add(dualRead);
        panel.Children.Add(direct);
        panel.Children.Add(directRead);
        panel.Children.Add(clrSource);
        panel.Children.Add(clrRead);
        panel.Children.Add(bare);
        panel.Children.Add(bareRead);
        panel.Children.Add(countingTarget);
        panel.Children.Add(countingProbeRead);
        panel.Children.Add(countingRead);
        panel.Children.Add(armCountingBlock);
        panel.Children.Add(detachCountingButton);
        panel.Children.Add(ticketDetachTarget);
        panel.Children.Add(ticketDetachRead);
        panel.Children.Add(actionDetachTarget);
        panel.Children.Add(actionDetachRead);
        panel.Children.Add(migrateCommandButton);
        panel.Children.Add(popupCommandRead);

        panel.DataContext = _vm;
        AddErrorProbe(panel);
        // Phase 03 视觉诊断副作用探针：SHARPSIGHT_VISUAL_PROBES=1 时挂载，未设置不改既有布局。
        FixtureProbes.AvaloniaVisualProbes.AddTo(panel);
        Content = new ScrollViewer { Content = panel };
    }

    private static void SetId(Control control, string id)
        => AutomationProperties.SetAutomationId(control, id);

    /// <summary>最小可推送 Observable：绑定表达式的公开描述不含任何路径成分。</summary>
    private sealed class TextObservable : IObservable<object?>
    {
        private IObserver<object?>? _observer;
        private object? _value;

        public TextObservable(object? value) => _value = value;

        public IDisposable Subscribe(IObserver<object?> observer)
        {
            _observer = observer;
            observer.OnNext(_value);
            return new Subscription(this);
        }

        public void Set(object? value)
        {
            _value = value;
            _observer?.OnNext(value);
        }

        private sealed class Subscription(TextObservable owner) : IDisposable
        {
            public void Dispose() => owner._observer = null;
        }
    }
}
