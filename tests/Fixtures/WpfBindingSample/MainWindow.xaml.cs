using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace WpfBindingSample;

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

/// <summary>无 AutomationPeer 的自定义控件：验证进程内路由事件路径。</summary>
public sealed class ProbeControl : Border
{
    public int Count { get; private set; }
    public event EventHandler? Probed;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Count++;
        Probed?.Invoke(this, EventArgs.Empty);
        base.OnMouseLeftButtonDown(e);
    }
}

/// <summary>只暴露 ICommand、没有 Invoke/Toggle 等 peer 语义的控件。</summary>
public sealed class CommandOnlyControl : Border
{
    public ICommand? Command { get; set; }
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

public sealed class RelayCommand(Action execute) : ICommand
{
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute();
    public event EventHandler? CanExecuteChanged { add { } remove { } }
}

public partial class MainWindow : Window
{
    private readonly ProbeViewModel _vm = new();
    private readonly Popup _actionPopup;
    private int _commandCount;
    private int _invokeCommandCount;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        CommandButton.Command = new RelayCommand(() =>
        {
            _commandCount++;
            CommandRead.Text = $"命令:{_commandCount}";
        });
        InvokeCommandOnly.Command = new RelayCommand(() =>
        {
            _invokeCommandCount++;
            InvokeCommandRead.Text = $"独有命令:{_invokeCommandCount}";
        });
        Probe.Probed += (_, _) => ProbeRead.Text = $"探针:{Probe.Count}";
        PasswordProbe.Password = "secret-value";
        StateChanged += (_, _) => WindowStateRead.Text = $"窗口:{WindowState}";

        // 刻意不挂进窗口的逻辑/视觉树：Popup 内容没有 Window 祖先，用于验证 windowstate 不得回退到主窗口。
        var popupButton = new Button { Content = "弹窗按钮" };
        AutomationProperties.SetAutomationId(popupButton, "popupActionButton");
        _actionPopup = new Popup
        {
            PlacementTarget = OpenPopupButton,
            StaysOpen = true,
            Child = new Border
            {
                Background = System.Windows.Media.Brushes.White,
                BorderBrush = System.Windows.Media.Brushes.Gray,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8),
                Child = popupButton,
            },
        };

        // Phase 03 视觉诊断副作用探针：SHARPSIGHT_VISUAL_PROBES=1 时挂载，未设置不改既有布局。
        FixtureProbes.WpfVisualProbes.AddTo((StackPanel)Content);
    }

    private void OnOpenPopup(object sender, RoutedEventArgs e) => _actionPopup.IsOpen = true;

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        => ScrollRead.Text = $"滚动:{(int)(ScrollA.VerticalOffset + ScrollB.VerticalOffset)}";

    private void OnSubmit(object sender, RoutedEventArgs e)
        => SubmitRead.Text = $"提交读到: {_vm.Name}";

    private void OnEnabledChanged(object sender, RoutedEventArgs e)
        => CheckRead.Text = $"勾选:{EnabledBox.IsChecked}";

    private int _counter;

    private void OnSleep(object sender, RoutedEventArgs e)
        => Dispatcher.BeginInvoke(new Action(() => Thread.Sleep(2500)));

    private void OnCounter(object sender, RoutedEventArgs e)
    {
        _counter++;
        CounterRead.Text = $"计数:{_counter}";
    }
}
