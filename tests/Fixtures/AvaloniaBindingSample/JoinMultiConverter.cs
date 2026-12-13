using System.Globalization;
using Avalonia.Data.Converters;

namespace AvaloniaBindingSample;

/// <summary>MultiBinding 组合器：把多个源值拼成一个可读文本。</summary>
public sealed class JoinMultiConverter : IMultiValueConverter
{
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        => string.Join("|", values.Where(v => v is not null));
}
