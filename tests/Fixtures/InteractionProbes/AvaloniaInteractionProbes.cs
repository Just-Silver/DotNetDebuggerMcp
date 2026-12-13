using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using ICommand = System.Windows.Input.ICommand;

namespace FixtureInteraction;

/// <summary>
/// Phase 00.7 交互语义探针（Avalonia）。挂载受 SHARPSIGHT_INTERACTION_PROBES=1 门控。
/// 每类机制独立计数：Click 路由事件 / ICommand / IsCheckedChanged / 输入链（指针·键盘·文本·捕获丢失）/ 属性写入，
/// 用于区分 raise-click、command、invoke、toggle、ui_input 各自实际触发了哪些行为。
/// 正控不经系统输入：自测按钮在进程内派发真实 Key/TextInput 路由事件；指针段无系统输入时拿不到 Pointer 实例，
/// 只能经共享记录谓词正控（边界见 CUSTOM_CONTROL_VALIDATION.md）。
/// </summary>
public static class AvaloniaInteractionProbes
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

        var chainRead = Readout(ChainReadId, "ptr=0/0 key=0/0 text=0 caplost=0");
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

        var peerlessPlain = new PlainControl { Width = 120, Height = 22 };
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

    private static void SetId(StyledElement element, string id)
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

    /// <summary>派生 ToggleButton：Click / ICommand / IsCheckedChanged 三类计数互相独立。</summary>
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
            IsCheckedChanged += (_, _) => { ToggleEvents++; Refresh(); };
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
    /// Avalonia 无「捕获取得」路由事件，只有 CaptureLost；SelfTest 无系统输入时拿不到 Pointer 实例。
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
            PointerPressed += (_, _) => { PointerDownCount++; Record("PD"); };
            PointerReleased += (_, _) => { PointerUpCount++; Record("RU"); };
            KeyDown += (_, _) => { KeyDownCount++; Record("KD"); };
            KeyUp += (_, _) => { KeyUpCount++; Record("KU"); };
            TextInput += (_, _) => { TextInputCount++; Record("TX"); };
            AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => { CaptureLostCount++; Record("CL"); });
            Refresh();
        }

        public int PointerDownCount { get; private set; }

        public int PointerUpCount { get; private set; }

        public int KeyDownCount { get; private set; }

        public int KeyUpCount { get; private set; }

        public int TextInputCount { get; private set; }

        public int CaptureLostCount { get; private set; }

        public string ChainLog => string.Join(",", _log);

        public void SelfTest()
        {
            // 指针段：无系统输入时没有 Pointer 实例，只能经共享记录谓词正控（报告记边界）。
            PointerDownCount++;
            Record("PD");
            PointerUpCount++;
            Record("RU");
            // 键盘/文本段：进程内派发真实路由事件——处理器接线与计数器存活的正控；不产生系统输入。
            RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A });
            RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.A });
            RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "a" });
        }

        private void Record(string token)
        {
            _log.Add(token);
            if (_log.Count > 12) _log.RemoveAt(0);
            Refresh();
        }

        private void Refresh()
            => _readout.Text = $"ptr={PointerDownCount}/{PointerUpCount} key={KeyDownCount}/{KeyUpCount} "
                               + $"text={TextInputCount} caplost={CaptureLostCount} log={ChainLog}";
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

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == TextProperty)
            {
                WriteCount++;
                Refresh();
            }
        }

        private string Snapshot() => $"write={WriteCount} key={KeyCount} text={TextCount}";

        private void Refresh() => _readout.Text = Snapshot();
    }

    /// <summary>
    /// 模板组合：无 Invoke/命令槽的自定义宿主 + 模板内标准按钮部件。
    /// 宿主 invoke/command 必须 Unsupported；部件按钮可正常交互；查询不得重新应用模板。
    /// </summary>
    public sealed class TemplatedCounter : TemplatedControl
    {
        private readonly TextBlock _hostReadout;
        private readonly TextBlock _partReadout;

        public TemplatedCounter(TextBlock hostReadout, TextBlock partReadout)
        {
            _hostReadout = hostReadout;
            _partReadout = partReadout;
            Focusable = false;
            Width = 200;
            Height = 26;
            Template = new FuncControlTemplate((_, _) =>
            {
                var part = new Button { Content = "模板内按钮" };
                AutomationProperties.SetAutomationId(part, TemplatePartId);
                part.Click += (_, _) =>
                {
                    PartClickCount++;
                    _partReadout.Text = $"click={PartClickCount}";
                };
                return part;
            });
            _hostReadout.Text = Snapshot();
            _partReadout.Text = "click=0";
        }

        public int ApplyCount { get; private set; }

        public int PartClickCount { get; private set; }

        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            ApplyCount++;
            _hostReadout.Text = Snapshot();
            base.OnApplyTemplate(e);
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

        private sealed class PeerfulPeer(PeerfulControl owner) : ControlAutomationPeer(owner), IInvokeProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;

            public void Invoke() => owner.OnPeerInvoke();
        }
    }

    /// <summary>无自定义 Peer 的自定义控件（默认 NoneAutomationPeer）：invoke/raise-click/command 均应 Unsupported。</summary>
    public sealed class PlainControl : Control
    {
    }
}
