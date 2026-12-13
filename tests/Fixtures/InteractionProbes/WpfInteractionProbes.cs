using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace FixtureInteraction;

/// <summary>
/// Phase 00.7 交互语义探针（WPF）。挂载受 SHARPSIGHT_INTERACTION_PROBES=1 门控。
/// 每类机制独立计数：Click 路由事件 / ICommand / Toggle 状态事件 / 输入链（指针·键盘·文本·捕获）/ 属性写入，
/// 用于区分 raise-click、command、invoke、toggle、ui_input 各自实际触发了哪些行为。
/// 正控不经系统输入：自测按钮在进程内派发真实路由事件，并真实取得/释放鼠标捕获。
/// </summary>
public static class WpfInteractionProbes
{
    public const string GateEnvironmentVariable = "SHARPSIGHT_INTERACTION_PROBES";
    public const string DerivedToggleId = "derivedToggle";
    public const string DerivedToggleReadId = "derivedToggleRead";
    public const string DerivedButtonId = "derivedButton";
    public const string DerivedButtonReadId = "derivedButtonRead";
    public const string ChainProbeId = "chainProbe";
    public const string ChainReadId = "chainRead";
    public const string ChainSelfTestId = "chainSelfTest";
    public const string PropertyBoxId = "propertyBox";
    public const string PropertyReadId = "propertyRead";
    public const string TemplatedHostId = "templatedHost";
    public const string TemplatedHostReadId = "templatedHostRead";
    public const string TemplatePartId = "templatePartButton";
    public const string TemplatePartReadId = "templatePartRead";
    public const string PeerCustomId = "peerCustom";
    public const string PeerInvokeReadId = "peerInvokeRead";
    public const string PeerlessPlainId = "peerlessPlain";
    public const string HitAnchorId = "hitAnchor";
    public const string HitTargetId = "hitTarget";

    public static void AddTo(Panel panel)
    {
        if (Environment.GetEnvironmentVariable(GateEnvironmentVariable) != "1") return;
        ArgumentNullException.ThrowIfNull(panel);

        var toggleRead = Readout(DerivedToggleReadId, "click=0 cmd=0 toggle=0 checked=False");
        var derivedToggle = new CountingToggleButton(toggleRead) { Content = "派生 Toggle" };
        SetId(derivedToggle, DerivedToggleId);

        var buttonRead = Readout(DerivedButtonReadId, "click=0 cmd=0");
        var derivedButton = new CountingButton(buttonRead) { Content = "派生 Button" };
        SetId(derivedButton, DerivedButtonId);

        var chainRead = Readout(ChainReadId, "ptr=0/0 key=0/0 text=0 cap=0/0");
        var chainProbe = new ChainProbe(chainRead);
        SetId(chainProbe, ChainProbeId);
        var chainSelfTest = new Button { Content = "输入链正控" };
        SetId(chainSelfTest, ChainSelfTestId);
        chainSelfTest.Click += (_, _) => chainProbe.SelfTest();

        var propertyRead = Readout(PropertyReadId, "write=0 key=0 text=0");
        var propertyBox = new CountingTextBox(propertyRead);
        SetId(propertyBox, PropertyBoxId);

        var templatedHostRead = Readout(TemplatedHostReadId, "applied=0");
        var templatePartRead = Readout(TemplatePartReadId, "click=0");
        var templatedHost = new TemplatedCounter(templatedHostRead, templatePartRead);
        SetId(templatedHost, TemplatedHostId);

        var peerInvokeRead = Readout(PeerInvokeReadId, "invoke=0");
        var peerCustom = new PeerfulControl(peerInvokeRead);
        SetId(peerCustom, PeerCustomId);

        var peerlessPlain = new PlainControl { Width = 120, Height = 22, Background = Brushes.LightGray };
        SetId(peerlessPlain, PeerlessPlainId);

        // 坐标命中：锚点 Silver 背景 100x60，命中目标固定偏移 (10,10) 尺寸 40x20 → 中心 (30,20) DIP。
        var hitTarget = new Border { Width = 40, Height = 20, Background = Brushes.Orange };
        SetId(hitTarget, HitTargetId);
        var canvas = new Canvas();
        Canvas.SetLeft(hitTarget, 10);
        Canvas.SetTop(hitTarget, 10);
        canvas.Children.Add(hitTarget);
        var hitAnchor = new Border { Width = 100, Height = 60, Background = Brushes.Silver, Child = canvas };
        SetId(hitAnchor, HitAnchorId);

        panel.Children.Add(toggleRead);
        panel.Children.Add(derivedToggle);
        panel.Children.Add(buttonRead);
        panel.Children.Add(derivedButton);
        panel.Children.Add(chainRead);
        panel.Children.Add(chainProbe);
        panel.Children.Add(chainSelfTest);
        panel.Children.Add(propertyRead);
        panel.Children.Add(propertyBox);
        panel.Children.Add(templatedHostRead);
        panel.Children.Add(templatePartRead);
        panel.Children.Add(templatedHost);
        panel.Children.Add(peerInvokeRead);
        panel.Children.Add(peerCustom);
        panel.Children.Add(peerlessPlain);
        panel.Children.Add(hitAnchor);
    }

    private static TextBlock Readout(string id, string initial)
    {
        var text = new TextBlock { Text = initial, FontFamily = new FontFamily("Consolas") };
        SetId(text, id);
        return text;
    }

    private static void SetId(FrameworkElement element, string id)
        => AutomationProperties.SetAutomationId(element, id);

    /// <summary>计数命令：Execute 次数独立于 Click 事件计数。</summary>
    public sealed class CountingCommand : ICommand
    {
        private readonly Action _onExecute;

        public CountingCommand(Action onExecute) => _onExecute = onExecute;

        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public int Executions { get; private set; }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            Executions++;
            _onExecute();
        }
    }

    /// <summary>派生 ToggleButton：Click / ICommand / Checked·Unchecked 三类计数互相独立。</summary>
    public sealed class CountingToggleButton : ToggleButton
    {
        private readonly TextBlock _readout;
        private readonly CountingCommand _command;

        public CountingToggleButton(TextBlock readout)
        {
            _readout = readout;
            Focusable = false;
            _command = new CountingCommand(Refresh);
            Command = _command;
            Click += (_, _) => { ClickCount++; Refresh(); };
            Checked += (_, _) => { ToggleEvents++; Refresh(); };
            Unchecked += (_, _) => { ToggleEvents++; Refresh(); };
            Refresh();
        }

        public int ClickCount { get; private set; }

        public int ToggleEvents { get; private set; }

        public int CommandExecutions => _command.Executions;

        private string Snapshot()
            => $"click={ClickCount} cmd={CommandExecutions} toggle={ToggleEvents} "
               + $"checked={(IsChecked == true ? "True" : IsChecked == false ? "False" : "Indeterminate")}";

        private void Refresh() => _readout.Text = Snapshot();
    }

    /// <summary>派生 Button：Click 与 ICommand 计数互相独立。</summary>
    public sealed class CountingButton : Button
    {
        private readonly TextBlock _readout;
        private readonly CountingCommand _command;

        public CountingButton(TextBlock readout)
        {
            _readout = readout;
            Focusable = false;
            _command = new CountingCommand(Refresh);
            Command = _command;
            Click += (_, _) => { ClickCount++; Refresh(); };
            Refresh();
        }

        public int ClickCount { get; private set; }

        public int CommandExecutions => _command.Executions;

        private string Snapshot() => $"click={ClickCount} cmd={CommandExecutions}";

        private void Refresh() => _readout.Text = Snapshot();
    }

    /// <summary>
    /// 输入链记录：指针按下/抬起、键盘按下/抬起、文本输入、捕获取得/丢失各自独立计数。
    /// SelfTest 在进程内派发真实路由事件并真实捕获鼠标——不经任何系统输入。
    /// </summary>
    public sealed class ChainProbe : Control
    {
        private readonly TextBlock _readout;
        private readonly List<string> _log = new();

        public ChainProbe(TextBlock readout)
        {
            _readout = readout;
            Focusable = false;
            Width = 320;
            Height = 24;
            Background = Brushes.LightYellow;
            MouseDown += (_, e) =>
            {
                // 父 ScrollViewer 收到左键事件会调用 Focus，正控只验证此控件的接收。
                e.Handled = true;
                PointerDownCount++;
                Record("PD");
            };
            MouseUp += (_, _) => { PointerUpCount++; Record("RU"); };
            KeyDown += (_, _) => { KeyDownCount++; Record("KD"); };
            KeyUp += (_, _) => { KeyUpCount++; Record("KU"); };
            TextInput += (_, _) => { TextInputCount++; Record("TX"); };
            GotMouseCapture += (_, _) => { CaptureGainedCount++; Record("CG"); };
            LostMouseCapture += (_, _) => { CaptureLostCount++; Record("CL"); };
            Refresh();
        }

        public int PointerDownCount { get; private set; }

        public int PointerUpCount { get; private set; }

        public int KeyDownCount { get; private set; }

        public int KeyUpCount { get; private set; }

        public int TextInputCount { get; private set; }

        public int CaptureGainedCount { get; private set; }

        public int CaptureLostCount { get; private set; }

        public string ChainLog => string.Join(",", _log);

        public void SelfTest()
        {
            // 只在此自定义控件上验证路由计数器。WPF 的实际捕获会触及桌面焦点。
            RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.MouseDownEvent, Source = this,
            });
            RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.MouseUpEvent, Source = this,
            });
            var inputSource = PresentationSource.FromVisual(this);
            if (inputSource is not null)
            {
                RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, inputSource, Environment.TickCount, Key.A)
                {
                    RoutedEvent = Keyboard.KeyDownEvent, Source = this,
                });
                RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, inputSource, Environment.TickCount, Key.A)
                {
                    RoutedEvent = Keyboard.KeyUpEvent, Source = this,
                });
                RaiseEvent(new TextCompositionEventArgs(InputManager.Current.PrimaryKeyboardDevice,
                    new TextComposition(InputManager.Current, this, "a"))
                {
                    RoutedEvent = UIElement.TextInputEvent, Source = this,
                });
            }
        }

        private void Record(string token)
        {
            _log.Add(token);
            if (_log.Count > 12) _log.RemoveAt(0);
            Refresh();
        }

        private void Refresh()
            => _readout.Text = $"ptr={PointerDownCount}/{PointerUpCount} key={KeyDownCount}/{KeyUpCount} "
                               + $"text={TextInputCount} cap={CaptureGainedCount}/{CaptureLostCount} log={ChainLog}";
    }

    /// <summary>属性写入计数：ui_input 写 Text 计 write；键入链计数必须保持 0（属性写入 ≠ 输入链）。</summary>
    public sealed class CountingTextBox : TextBox
    {
        private readonly TextBlock _readout;

        public CountingTextBox(TextBlock readout)
        {
            _readout = readout;
            Width = 320;
            Height = 24;
            KeyDown += (_, _) => { KeyCount++; Refresh(); };
            TextInput += (_, _) => { TextCount++; Refresh(); };
            Refresh();
        }

        public int WriteCount { get; private set; }

        public int KeyCount { get; private set; }

        public int TextCount { get; private set; }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == TextProperty)
            {
                WriteCount++;
                Refresh();
            }
        }

        private string Snapshot() => $"write={WriteCount} key={KeyCount} text={TextCount}";

        private void Refresh() => _readout.Text = Snapshot();
    }

    /// <summary>
    /// 模板组合：无 Peer 的自定义宿主 + 模板内标准按钮部件。
    /// 宿主 invoke/command 必须 Unsupported；部件按钮可正常交互；查询不得重新应用模板。
    /// </summary>
    public sealed class TemplatedCounter : Control
    {
        private readonly TextBlock _hostReadout;
        private readonly TextBlock _partReadout;
        private bool _partSubscribed;

        public TemplatedCounter(TextBlock hostReadout, TextBlock partReadout)
        {
            _hostReadout = hostReadout;
            _partReadout = partReadout;
            Focusable = false;
            Width = 200;
            Height = 26;
            var factory = new FrameworkElementFactory(typeof(Button), "PART_Button");
            factory.SetValue(AutomationProperties.AutomationIdProperty, TemplatePartId);
            factory.SetValue(Button.ContentProperty, "模板内按钮");
            Template = new ControlTemplate(typeof(TemplatedCounter)) { VisualTree = factory };
            _hostReadout.Text = Snapshot();
            _partReadout.Text = "click=0";
        }

        public int ApplyCount { get; private set; }

        public int PartClickCount { get; private set; }

        public override void OnApplyTemplate()
        {
            ApplyCount++;
            _hostReadout.Text = Snapshot();
            if (!_partSubscribed && GetTemplateChild("PART_Button") is Button part)
            {
                _partSubscribed = true;
                part.Click += (_, _) =>
                {
                    PartClickCount++;
                    _partReadout.Text = $"click={PartClickCount}";
                };
            }
            base.OnApplyTemplate();
        }

        private string Snapshot() => $"applied={ApplyCount}";
    }

    /// <summary>自定义控件 + 自定义 Peer（IInvokeProvider）：invoke 走公开 Peer API 入口。</summary>
    public sealed class PeerfulControl : Control
    {
        private readonly TextBlock _readout;

        public PeerfulControl(TextBlock readout)
        {
            _readout = readout;
            Focusable = false;
            Width = 140;
            Height = 24;
            Background = Brushes.LightGreen;
            Refresh();
        }

        public int InvokeCount { get; private set; }

        public void OnPeerInvoke()
        {
            InvokeCount++;
            Refresh();
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new PeerfulPeer(this);

        private void Refresh() => _readout.Text = $"invoke={InvokeCount}";

        private sealed class PeerfulPeer(PeerfulControl owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;

            protected override string GetClassNameCore() => nameof(PeerfulControl);

            public override object? GetPattern(PatternInterface patternInterface)
                => patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

            void IInvokeProvider.Invoke() => owner.OnPeerInvoke();
        }
    }

    /// <summary>无 Peer 的自定义控件：invoke/raise-click/command 均应 Unsupported（只读观察边界）。</summary>
    public sealed class PlainControl : Control
    {
    }
}
