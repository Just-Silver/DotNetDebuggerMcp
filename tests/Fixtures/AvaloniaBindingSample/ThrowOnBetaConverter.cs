using System.Globalization;
using Avalonia.Data.Converters;

namespace AvaloniaBindingSample;

/// <summary>
/// 初始转换成功、源变为 Beta 后抛错的转换器：让显式 UpdateTarget 的真实框架错误路径
/// 在绑定日志作用域内留下可归属的 Warning 证据。
/// </summary>
public sealed class ThrowOnBetaConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value as string == "Beta" ? throw new InvalidOperationException("转换失败") : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value;
}
