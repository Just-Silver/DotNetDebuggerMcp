using System.Collections;
using System.ComponentModel;

namespace AvaloniaBindingSample;

/// <summary>嵌套对象：用于 DataContextPath 探测的嵌套段（Profile.City）。</summary>
public sealed class ProfileInfo
{
    public string City { get; set; } = "Hangzhou";
}

/// <summary>
/// 探针业务视图模型：Name 走 TwoWay/OneWay 绑定与 INotifyDataErrorInfo 验证；
/// Profile 提供嵌套段、Tags 提供整数索引段，供独立 CLR 路径探测证据使用。
/// </summary>
public sealed class SampleViewModel : INotifyPropertyChanged, INotifyDataErrorInfo
{
    private readonly Dictionary<string, List<string>> _errors = new();
    private string _name = "Alice";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public string Name
    {
        get => _name;
        set
        {
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public ProfileInfo Profile { get; } = new();

    public List<string> Tags { get; } = ["alpha", "beta"];

    public string Secret { get; set; } = "s3cret-value";

    /// <summary>敏感名属性：命令参数绑定敏感段的普通自由文本脱敏证据（内容本身不命中密钥格式）。</summary>
    public string Token { get; set; } = "ordinary-token-text";

    private string _silentName = "Alpha";

    /// <summary>不触发 PropertyChanged 的源：验证 UpdateTarget 真实重新读取源。</summary>
    public string SilentName => _silentName;

    public void ChangeSilentName() => _silentName = "Beta";

    public bool HasErrors => _errors.Count > 0;

    public IEnumerable GetErrors(string? propertyName)
        => propertyName is not null && _errors.TryGetValue(propertyName, out var list) ? list : [];

    public void ToggleNameError()
    {
        if (!_errors.Remove(nameof(Name))) _errors[nameof(Name)] = ["名称不合法"];
        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(nameof(Name)));
    }
}
