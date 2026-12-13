using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace AvaloniaBindingSample;

/// <summary>Phase 02 可数执行的最小 ICommand：执行回写读数，测试经 ui_get 核验真实参数与次数。</summary>
public sealed class ProbeCommand(Action<object?> execute) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool Allowed { get; set; } = true;

    public bool CanExecute(object? parameter) => Allowed;

    public void Execute(object? parameter) => execute(parameter);
}

/// <summary>
/// 可数 CanExecute/Execute 的最小 ICommand：计数与业务读数分离。放在非按钮自定义控件上，
/// 框架不会自动查询 CanExecute，读数只反映真实 IPC 触发的调用。
/// </summary>
public sealed class CountingCommand(Action<int, int> onCall, Action<int, object?> onExecute) : ICommand
{
    private int _canExecuteCalls;
    private int _executeCalls;

    public event EventHandler? CanExecuteChanged { add { } remove { } }

    /// <summary>下一次 CanExecute 在 UI 线程停留指定时长：验证截止检查点先于 Execute。</summary>
    public int BlockNextCanExecuteMilliseconds { get; set; }

    public bool CanExecute(object? parameter)
    {
        onCall(++_canExecuteCalls, _executeCalls);
        if (BlockNextCanExecuteMilliseconds is var milliseconds and > 0)
        {
            BlockNextCanExecuteMilliseconds = 0;
            Thread.Sleep(milliseconds);
        }
        return true;
    }

    public void Execute(object? parameter)
    {
        onCall(_canExecuteCalls, ++_executeCalls);
        onExecute(_executeCalls, parameter);
    }
}

/// <summary>CanExecute 即把宿主移出树的命令：验证票据消费与 ui_action 在调用 Execute 前按当前根中止。</summary>
public sealed class DetachingCommand(Action detach, Action<int, int> onCall) : ICommand
{
    private int _canExecuteCalls;
    private int _executeCalls;

    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter)
    {
        onCall(++_canExecuteCalls, _executeCalls);
        detach();
        return true;
    }

    public void Execute(object? parameter)
    {
        onCall(_canExecuteCalls, ++_executeCalls);
    }
}

/// <summary>两个公开 StyledProperty 命令槽（各带参数槽）：多槽消歧与按名检查。</summary>
public sealed class DualCommandControl : Control
{
    public static readonly StyledProperty<ICommand?> LeftCommandProperty =
        AvaloniaProperty.Register<DualCommandControl, ICommand?>(nameof(LeftCommand));
    public static readonly StyledProperty<object?> LeftCommandParameterProperty =
        AvaloniaProperty.Register<DualCommandControl, object?>(nameof(LeftCommandParameter));
    public static readonly StyledProperty<ICommand?> RightCommandProperty =
        AvaloniaProperty.Register<DualCommandControl, ICommand?>(nameof(RightCommand));
    public static readonly StyledProperty<object?> RightCommandParameterProperty =
        AvaloniaProperty.Register<DualCommandControl, object?>(nameof(RightCommandParameter));

    public ICommand? LeftCommand
    {
        get => GetValue(LeftCommandProperty);
        set => SetValue(LeftCommandProperty, value);
    }

    public object? LeftCommandParameter
    {
        get => GetValue(LeftCommandParameterProperty);
        set => SetValue(LeftCommandParameterProperty, value);
    }

    public ICommand? RightCommand
    {
        get => GetValue(RightCommandProperty);
        set => SetValue(RightCommandProperty, value);
    }

    public object? RightCommandParameter
    {
        get => GetValue(RightCommandParameterProperty);
        set => SetValue(RightCommandParameterProperty, value);
    }
}

/// <summary>
/// DirectProperty 命令槽：读取 GetValue 会执行 getter 委托，发现路径只登记候选（值不读取），
/// 显式 ui_action(verb=command) 保留原执行能力。
/// </summary>
public sealed class DirectCommandControl : Control
{
    private ICommand? _directCommand;

    public static readonly DirectProperty<DirectCommandControl, ICommand?> DirectCommandProperty =
        AvaloniaProperty.RegisterDirect<DirectCommandControl, ICommand?>(
            nameof(DirectCommand), o => o.DirectCommand, (o, v) => o.DirectCommand = v);

    public ICommand? DirectCommand
    {
        get => _directCommand;
        set => SetAndRaise(DirectCommandProperty, ref _directCommand, value);
    }
}

/// <summary>
/// ICommandSource 用普通 CLR 属性暴露 Command（没有任何注册的 ICommand 属性）：
/// 读取接口属性即执行业务 getter，发现路径只登记候选「Command」。
/// </summary>
public sealed class ClrCommandSourceControl : Control, ICommandSource
{
    private ICommand? _command;
    private object? _commandParameter;

    public ICommand? Command
    {
        get => _command;
        set => _command = value;
    }

    public object? CommandParameter
    {
        get => _commandParameter;
        set => _commandParameter = value;
    }

    public void CanExecuteChanged(object sender, EventArgs e) { }
}

/// <summary>只有命令槽、没有参数槽的自定义控件：参数不可安全读取（ParameterKnown=false）。</summary>
public sealed class BareCommandControl : Control
{
    public static readonly StyledProperty<ICommand?> BareCommandProperty =
        AvaloniaProperty.Register<BareCommandControl, ICommand?>(nameof(BareCommand));

    public ICommand? BareCommand
    {
        get => GetValue(BareCommandProperty);
        set => SetValue(BareCommandProperty, value);
    }
}
