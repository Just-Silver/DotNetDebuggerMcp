using System.Globalization;

namespace SharpSight.Agent.Core;

public static class AgentDiagnosticValues
{
    private const int MaxLength = 512;
    private const int MaxExaminedLength = 8192;

    public static AgentDiagnosticValue Unknown { get; } = new(AgentDiagnosticLabels.Unknown);

    public static string? Describe(string? label, string? text)
    {
        if (text is null) return null;
        if (text.Length > MaxExaminedLength) return "[已省略:文本过长]";
        return text.Length <= MaxLength ? text : Truncate(text);
    }

    public static AgentDiagnosticValue Capture(string label, object? value)
    {
        if (value is null) return new(AgentDiagnosticLabels.Null);

        var type = value.GetType();
        var typeName = Describe(null, type.FullName);
        var text = value switch
        {
            string str => str,
            char ch => ch.ToString(),
            bool flag => flag ? "true" : "false",
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
            TimeSpan duration => duration.ToString("c", CultureInfo.InvariantCulture),
            Enum enumeration => enumeration.ToString(),
            _ => null,
        };
        if (text is null) return new(AgentDiagnosticLabels.Object, typeName);
        if (text.Length > MaxExaminedLength) return new(AgentDiagnosticLabels.Omitted, typeName);
        return text.Length <= MaxLength
            ? new(AgentDiagnosticLabels.Scalar, typeName, text)
            : new(AgentDiagnosticLabels.Truncated, typeName, Truncate(text));
    }

    private static string Truncate(string text)
        => text[..(char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength)] + "…";
}

public static class AgentDiagnosticLabels
{
    public const string Unknown = "Unknown";
    public const string Null = "Null";
    public const string Object = "Object";
    public const string Scalar = "Scalar";
    public const string Omitted = "Omitted";
    public const string Truncated = "Truncated";
    public const string DataContext = "DataContext";
}
