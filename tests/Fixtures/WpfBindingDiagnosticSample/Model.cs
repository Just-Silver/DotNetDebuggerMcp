using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace WpfBindingDiagnosticSample;

public sealed class Model : INotifyPropertyChanged, IDataErrorInfo, INotifyDataErrorInfo
{
    private string _name = "Alice";
    private string _watchValue = "watch-0";
    private int _apiKeyReads;

    public string Name
    {
        get => _name;
        set
        {
            if (value == "throw") throw new InvalidOperationException("source setter failed");
            _name = value;
            PropertyChanged?.Invoke(this, new(nameof(Name)));
            ErrorsChanged?.Invoke(this, new(nameof(Name)));
        }
    }

    /// <summary>不通知的写入：用于验证 direction=target 的强制刷新。</summary>
    public void SetNameSilently(string value) => _name = value;

    public string WatchValue
    {
        get => _watchValue;
        set
        {
            if (_watchValue == value) return;
            _watchValue = value;
            PropertyChanged?.Invoke(this, new(nameof(WatchValue)));
        }
    }

    /// <summary>敏感名 getter：readSourceValue 不得执行它，PasswordReads 用于留证。</summary>
    public string Password
    {
        get
        {
            PasswordReads++;
            PropertyChanged?.Invoke(this, new(nameof(PasswordReads)));
            return "s3cret-value-must-not-leak";
        }
    }

    /// <summary>敏感名路径、内容普通的参数来源：只能凭路径判定脱敏，内容判定抓不到。</summary>
    public string ApiKey
    {
        get
        {
            _apiKeyReads++;
            return "plain-api-key-not-a-token";
        }
    }

    public int ApiKeyReads => _apiKeyReads;

    public int PasswordReads { get; private set; }

    /// <summary>getter 抛异常：诊断只报类型，不得把消息写进输出。</summary>
    public string Boom => throw new InvalidOperationException("inner-secret-message");

    public Item Profile { get; } = new("nested name");
    public Item[] Rows { get; } = [new("row zero")];

    public SecretSection Section { get; } = new(new SecretToken("key-1"));
    public string? Optional => null;
    public string Error => "";
    public string this[string columnName] => columnName == nameof(Name) && Name == "data-error" ? "data error" : "";
    public bool HasErrors => Name == "notify";

    public IEnumerable GetErrors(string? propertyName)
        => HasErrors && propertyName == nameof(Name) ? new[] { "first notify error", "second notify error" } : Array.Empty<string>();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;
}

public sealed record Item(string Name);

public sealed record SecretSection(SecretToken Token);
public sealed record SecretToken(string Key);

public sealed class BlockedNameRule : ValidationRule
{
    public override ValidationResult Validate(object value, CultureInfo cultureInfo)
        => value as string == "blocked" ? new ValidationResult(false, "blocked by rule") : ValidationResult.ValidResult;
}

public sealed class TestConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => $"{parameter}:{value}";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => (value as string) switch
        {
            "converter-invalid" => DependencyProperty.UnsetValue,
            "converter-throws" => throw new InvalidOperationException("converter failed"),
            _ => value,
        };
}

public sealed class CoercedBorder : Border
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(int), typeof(CoercedBorder), new FrameworkPropertyMetadata(0, null, (_, value) => Math.Min(10, (int)value)));

    public int Value
    {
        get => (int)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }
}
