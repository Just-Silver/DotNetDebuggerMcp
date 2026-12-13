using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;

namespace AvaloniaSample;

public sealed class ProbeViewModel : INotifyPropertyChanged
{
    private string _name = "";

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class RelayCommand(Action execute) : ICommand
{
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute();
    public event EventHandler? CanExecuteChanged { add { } remove { } }
}

/// <summary>无 AutomationPeer 的自定义控件：验证进程内路由指针事件。</summary>
public sealed class ProbeControl : Border
{
    public int Count { get; private set; }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Count++;
        base.OnPointerPressed(e);
    }
}

/// <summary>只暴露 ICommand、没有 Invoke/Toggle 等 peer 语义的控件。</summary>
public sealed class CommandOnlyControl : Border
{
    public static readonly StyledProperty<ICommand?> CommandProperty =
        AvaloniaProperty.Register<CommandOnlyControl, ICommand?>(nameof(Command));

    public ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }
}

/// <summary>标准控件但强制无 AutomationPeer：验证 toggle 不再直接改 IsChecked。</summary>
public sealed class PeerlessToggleButton : ToggleButton
{
    protected override AutomationPeer OnCreateAutomationPeer() => null!;
}

/// <summary>标准控件但强制无 AutomationPeer：验证 expand/collapse 不再直接改属性。</summary>
public sealed class PeerlessExpander : Expander
{
    protected override AutomationPeer OnCreateAutomationPeer() => null!;
}

/// <summary>标准控件但强制无 AutomationPeer：验证 select 不再直接改 IsSelected。</summary>
public sealed class PeerlessListBoxItem : ListBoxItem
{
    protected override AutomationPeer OnCreateAutomationPeer() => null!;
}

public sealed class MainWindow : Window
{
    private readonly ProbeViewModel _vm = new();
    private int _commandCount;
    private int _invokeCommandCount;

    public MainWindow()
    {
        Title = "Avalonia 运行时探针";
        Width = 560;
        Height = 760;
        // 测试夹具不主动激活前台，避免干扰共享桌面上的其他测试。
        ShowActivated = false;

        var nameBox = new TextBox { Height = 28 };
        AutomationProperties.SetAutomationId(nameBox, "nameBox");
        nameBox.Bind(TextBox.TextProperty, new Binding(nameof(ProbeViewModel.Name))
        {
            Source = _vm,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
        });

        var submitButton = new Button { Content = "提交（读 ViewModel）", Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(submitButton, "submitButton");
        var vmName = new TextBlock { Text = "ViewModel: " };
        AutomationProperties.SetAutomationId(vmName, "vmName");
        vmName.Bind(TextBlock.TextProperty, new Binding(nameof(ProbeViewModel.Name))
        {
            Source = _vm,
            StringFormat = "ViewModel: {0}",
        });
        var submitRead = new TextBlock { Text = "提交读到: " };
        AutomationProperties.SetAutomationId(submitRead, "submitRead");
        submitButton.Click += (_, _) => OnSubmitClicked(submitRead);

        var enabledBox = new CheckBox { Content = "启用" };
        AutomationProperties.SetAutomationId(enabledBox, "enabledBox");
        var checkRead = new TextBlock { Text = "勾选:False" };
        AutomationProperties.SetAutomationId(checkRead, "checkRead");
        enabledBox.IsCheckedChanged += (_, _) => checkRead.Text = $"勾选:{enabledBox.IsChecked}";

        var commandButton = new Button { Content = "命令", Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(commandButton, "commandButton");
        var commandRead = new TextBlock { Text = "命令:0" };
        AutomationProperties.SetAutomationId(commandRead, "commandRead");
        commandButton.Command = new RelayCommand(() =>
        {
            _commandCount++;
            commandRead.Text = $"命令:{_commandCount}";
        });

        var probe = new ProbeControl { Height = 40, Background = Avalonia.Media.Brushes.LightGray };
        AutomationProperties.SetAutomationId(probe, "probeControl");
        var probeRead = new TextBlock { Text = "探针:0" };
        AutomationProperties.SetAutomationId(probeRead, "probeRead");
        probe.PointerPressed += (_, _) => probeRead.Text = $"探针:{probe.Count}";

        var colorProbe = new Border { Height = 24, Background = Avalonia.Media.Brushes.Red };
        AutomationProperties.SetAutomationId(colorProbe, "colorProbe");

        // 禁用命中探针：下层启用 Border 作命中锚点，上层禁用 Button 完全覆盖它；无背景则不参与命中。
        var disabledUnderlay = new Border { Background = Avalonia.Media.Brushes.LightGreen };
        AutomationProperties.SetAutomationId(disabledUnderlay, "disabledUnderlay");
        var disabledProbe = new Button { Content = "禁用探针", IsEnabled = false, Background = Avalonia.Media.Brushes.LightGray };
        AutomationProperties.SetAutomationId(disabledProbe, "disabledProbe");
        var disabledHost = new Grid { Height = 40, Margin = new Thickness(0, 8, 0, 0) };
        disabledHost.Children.Add(disabledUnderlay);
        disabledHost.Children.Add(disabledProbe);
        AutomationProperties.SetAutomationId(disabledHost, "disabledHost");
        var password = new TextBox { Text = "secret-value", PasswordChar = '●' };
        AutomationProperties.SetAutomationId(password, "password");

        var sleepButton = new Button { Content = "阻塞UI", Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(sleepButton, "sleepButton");
        sleepButton.Click += (_, _) => Dispatcher.UIThread.Post(() => Thread.Sleep(2500));

        var counterButton = new Button { Content = "计数", Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(counterButton, "counterButton");
        var counterRead = new TextBlock { Text = "计数:0" };
        AutomationProperties.SetAutomationId(counterRead, "counterRead");
        var counter = 0;
        counterButton.Click += (_, _) =>
        {
            counter++;
            counterRead.Text = $"计数:{counter}";
        };

        var invokeCommandOnly = new CommandOnlyControl { Height = 30, Background = Avalonia.Media.Brushes.LightGray };
        AutomationProperties.SetAutomationId(invokeCommandOnly, "invokeCommandOnly");
        var invokeCommandRead = new TextBlock { Text = "独有命令:0" };
        AutomationProperties.SetAutomationId(invokeCommandRead, "invokeCommandRead");
        invokeCommandOnly.Command = new RelayCommand(() =>
        {
            _invokeCommandCount++;
            invokeCommandRead.Text = $"独有命令:{_invokeCommandCount}";
        });

        var openPopupButton = new Button { Content = "打开弹窗", Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(openPopupButton, "openPopupButton");
        var popupActionButton = new Button { Content = "弹窗按钮" };
        AutomationProperties.SetAutomationId(popupActionButton, "popupActionButton");
        var actionPopup = new Popup
        {
            PlacementTarget = openPopupButton,
            Child = popupActionButton,
            IsLightDismissEnabled = true,
        };
        openPopupButton.Click += (_, _) => actionPopup.IsOpen = true;

        var windowStateRead = new TextBlock { Text = "窗口:Normal" };
        AutomationProperties.SetAutomationId(windowStateRead, "windowStateRead");
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) windowStateRead.Text = $"窗口:{WindowState}";
        };

        var scrollA = new ScrollViewer
        {
            Height = 36,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Height = 200, Text = "A" },
        };
        var scrollB = new ScrollViewer
        {
            Height = 36,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Height = 200, Text = "B" },
        };
        var scrollRead = new TextBlock { Text = "滚动:0" };
        AutomationProperties.SetAutomationId(scrollRead, "scrollRead");
        scrollA.ScrollChanged += (_, _) => scrollRead.Text = $"滚动:{(int)(scrollA.Offset.Y + scrollB.Offset.Y)}";
        scrollB.ScrollChanged += (_, _) => scrollRead.Text = $"滚动:{(int)(scrollA.Offset.Y + scrollB.Offset.Y)}";
        var scrollAmbiguous = new Border
        {
            Height = 80,
            Child = new StackPanel { Children = { scrollA, scrollB } },
        };
        AutomationProperties.SetAutomationId(scrollAmbiguous, "scrollAmbiguous");

        var peerlessToggle = new PeerlessToggleButton { Content = "无 peer 勾选" };
        AutomationProperties.SetAutomationId(peerlessToggle, "peerlessToggle");
        var peerlessExpander = new PeerlessExpander
        {
            Header = "无 peer 展开",
            Content = new TextBlock { Text = "内容" },
        };
        AutomationProperties.SetAutomationId(peerlessExpander, "peerlessExpander");
        var peerlessItem = new PeerlessListBoxItem { Content = "无 peer 项" };
        AutomationProperties.SetAutomationId(peerlessItem, "peerlessItem");

        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = "TextBox.Text 默认失焦提交；Agent 写值后调用 BindingExpression.UpdateSource()，不抢焦点。",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                },
                nameBox, submitButton, vmName, submitRead,
                enabledBox, checkRead,
                commandButton, commandRead,
                probe, probeRead, colorProbe, disabledHost, password,
                sleepButton, counterButton, counterRead,
                invokeCommandOnly, invokeCommandRead,
                openPopupButton, windowStateRead, actionPopup,
                scrollAmbiguous, scrollRead,
                peerlessToggle, peerlessExpander, peerlessItem,
            },
        };

        // Phase 03 视觉诊断副作用探针：SHARPSIGHT_VISUAL_PROBES=1 时挂载，未设置不改既有布局。
        FixtureProbes.AvaloniaVisualProbes.AddTo((StackPanel)Content);
    }

    // 供 CLR 暂停/恢复测试下断点（方法入口）。
    private void OnSubmitClicked(TextBlock read) => read.Text = $"提交读到: {_vm.Name}";
}
