using System.Collections;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Threading;
using SharpSight.Agent.Avalonia;

namespace AvaloniaBindingSample;

/// <summary>
/// Phase 01 绑定错误采集探针（独立新文件，不改既有诊断场景）：
/// 每个触发按钮在采集启动后制造一类真实框架绑定日志（路径/源链断裂、索引器、转换、回写、敏感路径、异步）；
/// <c>errSink*</c> 验证原 sink 过滤的接受/拒绝分支与应用包装、替换、恢复；
/// setter 抛错与 INotifyDataErrorInfo 验证框架不发日志的边界。
/// </summary>
public sealed partial class MainWindow
{
    private ILogSink? _sinkUndo;

    private void AddErrorProbe(StackPanel panel)
    {
        // 应用自己的常驻 sink：只启用绑定 Warning（对 Binding Error 走拒绝分支），转发原链。
        Logger.Sink = new AppErrorSink(Logger.Sink, ownFilter: true, count: true);

        // 探针控件用独立子面板挂自己的 VM：不与既有诊断场景共享 SampleViewModel DataContext。
        var probe = new ProbeViewModel();
        var probePanel = new StackPanel { Spacing = 6, DataContext = probe };
        probePanel.Children.Add(new TextBlock { Text = "—— 绑定错误采集探针 ——", FontWeight = FontWeight.Bold });
        AddErrorTriggerControls(probePanel, probe);
        AddSinkControls(probePanel);
        panel.Children.Add(probePanel);
    }

    private void AddErrorTriggerControls(StackPanel panel, ProbeViewModel probe)
    {
        // 恒定可复现的错误源：每次点击换新 Holder（100 项→1 项），Names[99] 必抛索引异常，
        // 随后 FallbackValue 转换失败再留一条 Error 级日志。
        var triggerSlider = new Slider { IsEnabled = false, Width = 240 };
        SetId(triggerSlider, "errTriggerSlider");
        triggerSlider.Bind(RangeBase.ValueProperty,
            new Binding("Holder.Names[99]") { FallbackValue = "fallback-marker-77ae" });

        var triggerButton = new Button { Content = "触发索引错误" };
        SetId(triggerButton, "errTriggerButton");
        triggerButton.Click += (_, _) => probe.Holder = HolderInfo.Short();

        var nullBox = new TextBox();
        SetId(nullBox, "errNullBox");
        nullBox.Bind(TextBox.TextProperty, new Binding("Child.Name"));

        var nullButton = new Button { Content = "切换空子项" };
        SetId(nullButton, "errNullButton");
        nullButton.Click += (_, _) => probe.Child = probe.Child is null ? new ChildInfo("已恢复子项") : null;

        var convBox = new TextBox();
        SetId(convBox, "errConvBox");
        convBox.Bind(TextBox.TextProperty, new Binding(nameof(ProbeViewModel.ConvSource))
        {
            Converter = new ProbeThrowConverter(),
        });

        var convButton = new Button { Content = "切换抛错转换" };
        SetId(convButton, "errConvButton");
        convButton.Click += (_, _) => probe.ConvSource = probe.ConvSource == "Boom" ? "Ok" : "Boom";

        // 静默源（只读属性、不发通知）：按钮只改字段不推送目标，错误的首次发生被推迟到
        // 显式 UpdateTarget 作用域内——三版一致、不依赖重复失败是否被框架抑制。
        var convSilentBox = new TextBox();
        SetId(convSilentBox, "errConvSilentBox");
        convSilentBox.Bind(TextBox.TextProperty, new Binding(nameof(ProbeViewModel.SilentConvSource))
        {
            Converter = new ProbeThrowConverter(),
        });

        var convSilentButton = new Button { Content = "静默装填转换错误" };
        SetId(convSilentButton, "errConvSilentButton");
        convSilentButton.Click += (_, _) => probe.ChangeSilentConvSource();

        var sourceSlider = new Slider { Width = 240 };
        SetId(sourceSlider, "errSourceSlider");
        // 源写入用数值目标：TwoWay 回写时 ConvertBack 抛错 → 框架按 Unset→double 走默认值转换；
        // 字符串目标在此路径会命中 Avalonia ReflectionConverter 的 Unset→string 反射构造限制。
        sourceSlider.Bind(RangeBase.ValueProperty, new Binding(nameof(ProbeViewModel.SourceNumber))
        {
            Mode = BindingMode.TwoWay,
            Converter = new ProbeBackThrowConverter(),
        });

        var credBox = new TextBox();
        SetId(credBox, "errCredBox");
        credBox.Bind(TextBox.TextProperty, new Binding("Credentials.Name"));

        var credButton = new Button { Content = "切换空凭据" };
        SetId(credButton, "errCredButton");
        credButton.Click += (_, _) => probe.Credentials = probe.Credentials is null ? new CredentialInfo() : null;

        var asyncButton = new Button { Content = "异步触发空子项" };
        SetId(asyncButton, "errAsyncButton");
        asyncButton.Click += (_, _) => _ = Task.Run(async () =>
        {
            await Task.Delay(150);
            await Dispatcher.UIThread.InvokeAsync(() => probe.Child = null);
        });

        var validBox = new TextBox();
        SetId(validBox, "errValidBox");
        validBox.Bind(TextBox.TextProperty, new Binding(nameof(ProbeViewModel.ValidatedText))
        {
            Mode = BindingMode.TwoWay,
        });

        var validButton = new Button { Content = "切换业务校验" };
        SetId(validButton, "errValidButton");
        validButton.Click += (_, _) => probe.ToggleValidation();

        var setterBox = new TextBox();
        SetId(setterBox, "errSetterBox");
        setterBox.Bind(TextBox.TextProperty, new Binding(nameof(ProbeViewModel.SetterText))
        {
            Mode = BindingMode.TwoWay,
            // 显式提交：ui_input(commit) 的 SetCurrentValue 不触发自动回写，只有 UpdateSource
            // 这一次写入尝试——setter 尝试次数可被精确断言为 1。
            UpdateSourceTrigger = UpdateSourceTrigger.Explicit,
        });

        // setter 尝试次数与源值只读展示：证实恰好一次写入尝试被执行、且源值保持不变。
        var setterAttemptsRead = new TextBlock();
        SetId(setterAttemptsRead, "errSetterAttemptsRead");
        setterAttemptsRead.Bind(TextBlock.TextProperty, new Binding(nameof(ProbeViewModel.SetterAttempts)));

        var setterSourceRead = new TextBlock();
        SetId(setterSourceRead, "errSetterSourceRead");
        setterSourceRead.Bind(TextBlock.TextProperty, new Binding(nameof(ProbeViewModel.SetterText)));

        foreach (Control control in new Control[]
        {
            triggerSlider, triggerButton, nullBox, nullButton, convBox, convButton,
            convSilentBox, convSilentButton, sourceSlider,
            credBox, credButton, asyncButton, validBox, validButton, setterBox,
            setterAttemptsRead, setterSourceRead,
        })
            panel.Children.Add(control);
    }

    private void AddSinkControls(StackPanel panel)
    {
        var state = ErrorProbeState.Instance;

        var sinkRead = new TextBlock();
        SetId(sinkRead, "errSinkRead");
        sinkRead.Bind(TextBlock.TextProperty, new Binding(nameof(ErrorProbeState.AppSinkCount))
        {
            Source = state,
        });

        var wrapButton = new Button { Content = "包装 sink" };
        SetId(wrapButton, "errSinkWrapButton");
        wrapButton.Click += (_, _) =>
        {
            _sinkUndo = Logger.Sink;
            Logger.Sink = new AppErrorSink(_sinkUndo, ownFilter: false, count: false);
        };

        var replaceButton = new Button { Content = "替换 sink（切断）" };
        SetId(replaceButton, "errSinkReplaceButton");
        replaceButton.Click += (_, _) =>
        {
            _sinkUndo = Logger.Sink;
            Logger.Sink = new AppErrorSink(previous: null, ownFilter: true, count: true);
        };

        var restoreButton = new Button { Content = "恢复上次 sink 写入" };
        SetId(restoreButton, "errSinkRestoreButton");
        // 只撤销最近一次应用写入（非叠加）：测试按 恢复→再写入 的顺序保证确定性。
        restoreButton.Click += (_, _) =>
        {
            if (_sinkUndo is null) return;
            Logger.Sink = _sinkUndo;
            _sinkUndo = null;
        };

        // 状态型单次采样 sink 证明：IsEnabled(Warning,Binding) 只在第一次询问时放行——
        // 包装器若对同一事件二次询问原 sink，第一条告警会被自己的第二次拒绝丢掉。
        var statefulButton = new Button { Content = "安装单次采样 sink" };
        SetId(statefulButton, "errSinkStatefulButton");
        statefulButton.Click += (_, _) =>
        {
            _sinkUndo = Logger.Sink;
            Logger.Sink = new OneShotSink(Logger.Sink);
        };

        var statefulEnabledRead = new TextBlock();
        SetId(statefulEnabledRead, "errStatefulEnabledRead");
        statefulEnabledRead.Bind(TextBlock.TextProperty,
            new Binding(nameof(ErrorProbeState.StatefulEnabled)) { Source = state });

        var statefulReceivedRead = new TextBlock();
        SetId(statefulReceivedRead, "errStatefulReceivedRead");
        statefulReceivedRead.Bind(TextBlock.TextProperty,
            new Binding(nameof(ErrorProbeState.StatefulReceived)) { Source = state });

        // 停采后探测公开 Logger.IsEnabled 的实际语义：惰性包装器应委托原 sink（单次已耗尽 → False）。
        var probeButton = new Button { Content = "探测 IsEnabled" };
        SetId(probeButton, "errSinkProbeButton");
        probeButton.Click += (_, _) =>
            state.ProbeEnabled = Logger.IsEnabled(LogEventLevel.Warning, LogArea.Binding);

        var probeRead = new TextBlock();
        SetId(probeRead, "errSinkProbeRead");
        probeRead.Bind(TextBlock.TextProperty,
            new Binding(nameof(ErrorProbeState.ProbeEnabled)) { Source = state });

        // 探测槽位是否为空：置空 Logger.Sink 后读取，用于验证诊断通道“不安装新消费者”。
        var nullButton = new Button { Content = "置空 sink" };
        SetId(nullButton, "errSinkNullButton");
        nullButton.Click += (_, _) =>
        {
            _sinkUndo = Logger.Sink;
            Logger.Sink = null;
        };

        var nullRead = new TextBlock();
        SetId(nullRead, "errSinkNullRead");
        nullRead.Bind(TextBlock.TextProperty,
            new Binding(nameof(ErrorProbeState.ProbeSinkNull)) { Source = state });

        var nullProbeButton = new Button { Content = "探测 sink 是否为空" };
        SetId(nullProbeButton, "errSinkNullProbeButton");
        nullProbeButton.Click += (_, _) => state.ProbeSinkNull = Logger.Sink is null;

        // 真实生命周期重启：先停旧代（异步释放旧服务端与采集器），稍候再从 Hook 入口起新代次。
        var genButton = new Button { Content = "重启 Agent 代次" };
        SetId(genButton, "errGenRestartButton");
        genButton.Click += (_, _) => _ = Task.Run(async () =>
        {
            AvaloniaAgentExtensions.StopSharpSightAgent();
            await Task.Delay(800);
            AvaloniaAgentExtensions.TryStartFromStartupHook();
        });

        foreach (Control control in new Control[]
        {
            sinkRead, wrapButton, replaceButton, restoreButton, statefulButton,
            statefulEnabledRead, statefulReceivedRead, probeButton, probeRead, genButton,
            nullButton, nullRead, nullProbeButton,
        })
            panel.Children.Add(control);
    }
}

/// <summary>探针共享状态：sink 计数与探测结果（INPC 供只读文本绑定实时刷新）。</summary>
internal sealed class ErrorProbeState : INotifyPropertyChanged
{
    private int _appSinkCount;
    private int _statefulEnabled;
    private int _statefulReceived;
    private bool _probeEnabled;
    private bool _probeSinkNull;

    public static ErrorProbeState Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public int AppSinkCount
    {
        get => _appSinkCount;
        set { _appSinkCount = value; Raise(nameof(AppSinkCount)); }
    }

    /// <summary>单次采样 sink 被询问 IsEnabled(Warning,Binding) 的次数。</summary>
    public int StatefulEnabled
    {
        get => _statefulEnabled;
        set { _statefulEnabled = value; Raise(nameof(StatefulEnabled)); }
    }

    /// <summary>单次采样 sink 实际收到的绑定 Warning 条数。</summary>
    public int StatefulReceived
    {
        get => _statefulReceived;
        set { _statefulReceived = value; Raise(nameof(StatefulReceived)); }
    }

    /// <summary>最近一次 errSinkProbeButton 对 Logger.IsEnabled(Warning,Binding) 的探测结果。</summary>
    public bool ProbeEnabled
    {
        get => _probeEnabled;
        set { _probeEnabled = value; Raise(nameof(ProbeEnabled)); }
    }

    /// <summary>最近一次 errSinkNullProbeButton 对 Logger.Sink 是否为空的探测结果。</summary>
    public bool ProbeSinkNull
    {
        get => _probeSinkNull;
        set { _probeSinkNull = value; Raise(nameof(ProbeSinkNull)); }
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 状态型单次采样 sink：<c>IsEnabled(Warning, Binding)</c> 只在第一次询问时放行，之后一律拒绝。
/// 用于真实证明包装器对状态型原 sink 每事件只询问一次、且原裁决被原样保留。
/// </summary>
internal sealed class OneShotSink(ILogSink? previous) : ILogSink
{
    public bool IsEnabled(LogEventLevel level, string area)
    {
        if (area == LogArea.Binding && level == LogEventLevel.Warning)
        {
            var call = ErrorProbeState.Instance.StatefulEnabled + 1;
            ErrorProbeState.Instance.StatefulEnabled = call;
            return call == 1;
        }
        return previous?.IsEnabled(level, area) == true;
    }

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        => LogCore(level, area, source, messageTemplate, null);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        => LogCore(level, area, source, messageTemplate, propertyValues);

    private void LogCore(LogEventLevel level, string area, object? source, string messageTemplate, object?[]? propertyValues)
    {
        if (area == LogArea.Binding && level == LogEventLevel.Warning)
            ErrorProbeState.Instance.StatefulReceived++;

        if (previous is null) return;
        if (area == LogArea.Binding)
        {
            // IsEnabled 的单次裁决只管“这条要不要”，转发给下家前仍要按下家自己的过滤询问一次。
            if (!previous.IsEnabled(level, area)) return;
        }
        if (propertyValues is null) previous.Log(level, area, source, messageTemplate);
        else previous.Log(level, area, source, messageTemplate, propertyValues);
    }
}

/// <summary>
/// 应用侧简单 sink：<c>ownFilter</c> 时在槽位启用自己的过滤（绑定 Warning 接受、Binding Error 拒绝），
/// 链中转发时全委托原 sink；<c>count</c> 统计收到的绑定 Warning。
/// </summary>
internal sealed class AppErrorSink(ILogSink? previous, bool ownFilter, bool count) : ILogSink
{
    public bool IsEnabled(LogEventLevel level, string area)
    {
        if (ownFilter && area == LogArea.Binding) return level == LogEventLevel.Warning;
        return previous?.IsEnabled(level, area) == true;
    }

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        => LogCore(level, area, source, messageTemplate, null);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        => LogCore(level, area, source, messageTemplate, propertyValues);

    private void LogCore(LogEventLevel level, string area, object? source, string messageTemplate, object?[]? propertyValues)
    {
        if (count && area == LogArea.Binding && level == LogEventLevel.Warning)
            ErrorProbeState.Instance.AppSinkCount++;

        if (previous is null) return;
        if (ownFilter && area == LogArea.Binding)
        {
            // IsEnabled 走了自己的过滤、没问过原 sink：转发前按原 sink 的 IsEnabled 过滤一次。
            if (!previous.IsEnabled(level, area)) return;
        }
        // 其余路径 IsEnabled 已全链委托过，这里原样透传，不二次调用原 sink。
        if (propertyValues is null) previous.Log(level, area, source, messageTemplate);
        else previous.Log(level, area, source, messageTemplate, propertyValues);
    }
}

internal sealed class ChildInfo(string name)
{
    public string Name { get; } = name;
}

internal sealed class CredentialInfo
{
    public string Name { get; set; } = "凭据名称";
}

internal sealed class HolderInfo(IReadOnlyList<double> names)
{
    public IReadOnlyList<double> Names { get; } = names;

    public static HolderInfo Long() => new(Enumerable.Range(0, 100).Select(i => (double)i).ToList());

    public static HolderInfo Short() => new([1.0]);
}

/// <summary>目标方向抛错转换器：值为 Boom 时抛错（异常消息含标记，验证原文绝不入库）。</summary>
internal sealed class ProbeThrowConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value as string == "Boom"
            ? throw new InvalidOperationException("conv-marker-4d2b 转换失败")
            : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value;
}

/// <summary>回写方向抛错转换器：目标值为 42.5 时 ConvertBack 抛错（源写入路径的日志证据）。</summary>
internal sealed class ProbeBackThrowConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double number && Math.Abs(number - 42.5) < 0.001
            ? throw new InvalidOperationException("back-marker-9c5e 回写失败")
            : value;
}

/// <summary>探针业务视图模型：每个成员对应一类可触发/可恢复的绑定错误场景。</summary>
internal sealed class ProbeViewModel : INotifyPropertyChanged, INotifyDataErrorInfo
{
    private readonly Dictionary<string, List<string>> _errors = new();
    private ChildInfo? _child = new("初始子项");
    private HolderInfo _holder = HolderInfo.Long();
    private CredentialInfo? _credentials = new();
    private string _convSource = "Ok";
    private double _sourceNumber = 1.0;
    private string _setterText = "只读源";
    private int _setterAttempts;
    private string _validatedText = "正常";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public ChildInfo? Child
    {
        get => _child;
        set { _child = value; Raise(nameof(Child)); }
    }

    public HolderInfo Holder
    {
        get => _holder;
        set { _holder = value; Raise(nameof(Holder)); }
    }

    public CredentialInfo? Credentials
    {
        get => _credentials;
        set { _credentials = value; Raise(nameof(Credentials)); }
    }

    public string ConvSource
    {
        get => _convSource;
        set { _convSource = value; Raise(nameof(ConvSource)); }
    }

    private string _silentConvSource = "Ok";

    /// <summary>静默源：只读属性、无通知——目标不会被推送，错误推迟到显式 UpdateTarget。</summary>
    public string SilentConvSource => _silentConvSource;

    public void ChangeSilentConvSource() => _silentConvSource = "Boom";

    public double SourceNumber
    {
        get => _sourceNumber;
        set { _sourceNumber = value; Raise(nameof(SourceNumber)); }
    }

    /// <summary>setter 尝试次数：每次被框架调用先计数再抛错，供夹具只读展示。</summary>
    public int SetterAttempts => _setterAttempts;

    public string SetterText
    {
        get => _setterText;
        set
        {
            // 写入恒抛错：TwoWay 回写被框架吞掉且不产生绑定日志（边界用例）。
            _setterAttempts++;
            Raise(nameof(SetterAttempts));
            throw new InvalidOperationException("setter 拒绝写入");
        }
    }

    public string ValidatedText
    {
        get => _validatedText;
        set { _validatedText = value; Raise(nameof(ValidatedText)); }
    }

    public bool HasErrors => _errors.Count > 0;

    public IEnumerable GetErrors(string? propertyName)
        => propertyName is not null && _errors.TryGetValue(propertyName, out var list) ? list : [];

    public void ToggleValidation()
    {
        if (!_errors.Remove(nameof(ValidatedText))) _errors[nameof(ValidatedText)] = ["业务校验不通过"];
        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(nameof(ValidatedText)));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
