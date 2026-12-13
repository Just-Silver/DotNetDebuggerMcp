using System.Globalization;
using System.Text;

namespace SharpSight.Agent.Core;

/// <summary>
/// 运行时日志的模板与参数处理：捕获阶段把框架参数收敛为有界的类型化标量（绝不调用任意 ToString/Getter、
/// 不保留对象引用），展示阶段按 .NET 原生复合格式从原始模板合成文本。
/// 模板被重写为位置参数后交给 <see cref="string.Format(IFormatProvider, string, object?[])"/>，
/// 因此 F2/X/P0 等格式说明、对齐与 <c>{{</c>/<c>}}</c> 转义都按原模板生效；仅标量由 .NET 格式化，
/// 实际 null、不可观察对象与缺失参数分别以 <c>null</c>、原占位符表达，截断由
/// <see cref="AgentRuntimeLogArgument.Truncated"/> 准确标记（展示时以省略号收尾）。
/// 无参数的模板视为已合成消息，原样保留（不解释花括号转义），与框架 sink 的既有语义一致。
/// </summary>
public static class AgentRuntimeLogText
{
    /// <summary>单个字符串/标量参数的原始文本上限；超出即截断并标记。</summary>
    internal const int MaxArgumentChars = 256;

    /// <summary>
    /// 捕获一个模板参数：null、BCL 标量、不可观察对象三态。只读取参数自身的类型与标量值，
    /// 字符串按上限截断（保留原始控制字符，展示阶段再净化），对象仅保留类型元数据。
    /// </summary>
    public static AgentRuntimeLogArgument Capture(object? value)
    {
        if (value is null) return new(AgentDiagnosticLabels.Null);
        string? text = value switch
        {
            string str => str,
            char character => character.ToString(),
            bool flag => flag ? "true" : "false",
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
            TimeSpan duration => duration.ToString("c", CultureInfo.InvariantCulture),
            Enum enumeration => enumeration.ToString(),
            _ => null,
        };
        var type = TypeNameOf(value);
        if (text is null) return new(AgentDiagnosticLabels.Object, type);
        return text.Length <= MaxArgumentChars
            ? new(AgentDiagnosticLabels.Scalar, type, text)
            : new(AgentDiagnosticLabels.Scalar, type, text[..SafeCut(text, MaxArgumentChars)], true);
    }

    /// <summary>
    /// 从原始模板与捕获参数合成展示文本：有参数时按原生复合格式渲染（非法模板回退原文），
    /// 无参数时原文保留；结果按 <see cref="AgentRuntimeLogProtocol.MaxTextChars"/> 有界并净化控制字符。
    /// </summary>
    public static string Format(
        string? template, IReadOnlyList<AgentRuntimeLogArgument>? arguments, bool templateTruncated = false)
    {
        if (string.IsNullOrEmpty(template)) return string.Empty;
        if (arguments is null || arguments.Count == 0) return Complete(template, templateTruncated);
        try { return Complete(Composite(template, arguments), templateTruncated); }
        catch (FormatException) { return Complete(template, templateTruncated); }
        catch (ArgumentOutOfRangeException) { return Complete(template, templateTruncated); }
    }

    /// <summary>不切断代理对的安全截断位置（保留前 <paramref name="limit"/> 个 UTF-16 单元以内的完整字符）。</summary>
    internal static int SafeCut(string text, int limit)
        => limit > 0 && limit <= text.Length && char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;

    /// <summary>
    /// 把具名/位置占位符统一重写为位置参数，再交给 .NET 原生 <see cref="string.Format(IFormatProvider, string, object?[])"/>：
    /// 格式说明与对齐原样保留（只作用于标量），转义与未配对花括号按原文保留。
    /// </summary>
    private static string Composite(string template, IReadOnlyList<AgentRuntimeLogArgument> arguments)
    {
        var rewritten = new StringBuilder(template.Length + 16);
        var slots = new List<object?>();
        var position = 0;
        var nextNamed = 0;
        while (position < template.Length)
        {
            var current = template[position];
            if (current == '{')
            {
                if (position + 1 < template.Length && template[position + 1] == '{')
                {
                    rewritten.Append("{{");
                    position += 2;
                    continue;
                }
                var close = template.IndexOf('}', position + 1);
                if (close < 0)
                {
                    // 未配对左花括号：按字面量输出后继续扫描其余文本。
                    rewritten.Append("{{");
                    position++;
                    continue;
                }
                var content = template[(position + 1)..close];
                var (head, alignment, spec) = SplitPlaceholder(content);
                var width = NormalizeAlignment(alignment);
                var format = NormalizeSpec(spec);
                var slot = int.TryParse(head, NumberStyles.None, CultureInfo.InvariantCulture, out var indexed)
                    ? indexed
                    : nextNamed++;
                var argument = slot >= 0 && slot < arguments.Count ? arguments[slot] : null;
                rewritten.Append('{').Append(slots.Count);
                if (width is not null) rewritten.Append(',').Append(width);
                // 格式说明只对标量生效：占位符（对象/缺失参数）不参与格式化。
                if (format is not null && argument?.Kind == AgentDiagnosticLabels.Scalar)
                    rewritten.Append(':').Append(format);
                rewritten.Append('}');
                slots.Add(Materialize(argument, head, format));
                position = close + 1;
                continue;
            }
            if (current == '}')
            {
                // 成对或未配对的右花括号都按字面量输出（防止原生格式化把它当语法）。
                rewritten.Append("}}");
                position += position + 1 < template.Length && template[position + 1] == '}' ? 2 : 1;
                continue;
            }
            rewritten.Append(current);
            position++;
        }
        return string.Format(CultureInfo.InvariantCulture, rewritten.ToString(), slots.ToArray());
    }

    /// <summary>拆分占位符内容：名称/索引、可选的逗号对齐、可选的冒号格式说明。</summary>
    private static (string Head, string? Alignment, string? Spec) SplitPlaceholder(string content)
    {
        var colon = content.IndexOf(':');
        var body = colon >= 0 ? content[..colon] : content;
        var spec = colon >= 0 ? content[(colon + 1)..] : null;
        var comma = body.IndexOf(',');
        return comma >= 0 ? (body[..comma], body[(comma + 1)..], spec) : (body, null, spec);
    }

    /// <summary>
    /// 对齐宽度只接受有界整数：应用模板不可信，超大宽度会让原生格式化尝试分配巨大字符串；
    /// 非法或越界时丢弃对齐（不影响占位符替换）。
    /// </summary>
    private static string? NormalizeAlignment(string? alignment)
        => int.TryParse(alignment, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var width)
            && Math.Abs((long)width) <= AgentRuntimeLogProtocol.MaxTextChars
            ? alignment
            : null;

    /// <summary>
    /// 标准数值格式的精度上限：<c>F2147483647</c> 之类的超大精度会让原生格式化尝试巨量分配，
    /// 超过百位的精度按非法格式处理（回退捕获文本）。日期/自定义数值格式不受影响。
    /// </summary>
    private static string? NormalizeSpec(string? spec)
    {
        if (string.IsNullOrEmpty(spec)) return null;
        var letters = 0;
        while (letters < spec.Length && char.IsLetter(spec[letters])) letters++;
        if (letters is 0 || letters >= spec.Length) return spec;
        var end = letters;
        while (end < spec.Length && char.IsDigit(spec[end])) end++;
        if (end == letters) return spec;
        var precision = 0;
        for (var index = letters; index < end; index++)
        {
            precision = precision * 10 + (spec[index] - '0');
            if (precision > 99) return null;
        }
        return spec;
    }

    /// <summary>槽位实参：无格式说明时用捕获的 invariant 文本，有说明时还原类型交给原生格式化；
    /// null/对象/缺失分别得到明确表达。</summary>
    private static object Materialize(AgentRuntimeLogArgument? argument, string head, string? spec)
    {
        var placeholder = "{" + head + "}";
        if (argument is null) return placeholder;                     // 模板槽位没有对应参数
        return argument.Kind switch
        {
            AgentDiagnosticLabels.Null => "null",                     // 实际 null（与缺失参数区分）
            AgentDiagnosticLabels.Object => placeholder,              // 不可观察对象：保留原占位符，绝不 ToString
            AgentDiagnosticLabels.Scalar => string.IsNullOrEmpty(spec)
                ? BoundedText(argument)
                : Rehydrate(argument),
            _ => placeholder,
        };
    }

    /// <summary>捕获文本的展示形态：截断参数以省略号收尾，其余按 invariant 文本原样输出。</summary>
    private static string BoundedText(AgentRuntimeLogArgument argument)
        => argument.Truncated ? (argument.Value ?? string.Empty) + "…" : argument.Value ?? string.Empty;

    /// <summary>按捕获时的类型元数据还原 BCL 标量，使格式说明可生效；解析失败或字符串类保持统一文本。</summary>
    private static object Rehydrate(AgentRuntimeLogArgument argument)
    {
        var text = argument.Value ?? string.Empty;
        if (argument.Truncated) return text + "…";
        try
        {
            return argument.Type switch
            {
                "System.SByte" => sbyte.Parse(text, CultureInfo.InvariantCulture),
                "System.Byte" => byte.Parse(text, CultureInfo.InvariantCulture),
                "System.Int16" => short.Parse(text, CultureInfo.InvariantCulture),
                "System.UInt16" => ushort.Parse(text, CultureInfo.InvariantCulture),
                "System.Int32" => int.Parse(text, CultureInfo.InvariantCulture),
                "System.UInt32" => uint.Parse(text, CultureInfo.InvariantCulture),
                "System.Int64" => long.Parse(text, CultureInfo.InvariantCulture),
                "System.UInt64" => ulong.Parse(text, CultureInfo.InvariantCulture),
                "System.Single" => float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                "System.Double" => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                "System.Decimal" => decimal.Parse(text, NumberStyles.Number | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture),
                "System.DateTime" => DateTime.ParseExact(text, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind),
                "System.DateTimeOffset" => DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind),
                "System.TimeSpan" => TimeSpan.ParseExact(text, "c", CultureInfo.InvariantCulture),
                _ => text,   // 字符串/字符/布尔/枚举：按捕获文本显示，不虚构格式语义
            };
        }
        catch (FormatException) { return text; }
        catch (OverflowException) { return text; }
    }

    /// <summary>展示收尾：控制字符净化（原始证据不受影响）、模板截断标记与整体长度上限。</summary>
    private static string Complete(string text, bool templateTruncated)
    {
        var builder = new StringBuilder(text.Length + 1);
        foreach (var character in text) builder.Append(char.IsControl(character) ? ' ' : character);
        if (templateTruncated) builder.Append('…');
        var cleaned = builder.ToString();
        if (cleaned.Length <= AgentRuntimeLogProtocol.MaxTextChars) return cleaned;
        return cleaned[..SafeCut(cleaned, AgentRuntimeLogProtocol.MaxTextChars - 1)] + "…";
    }

    private static string? TypeNameOf(object value)
    {
        try
        {
            var name = value.GetType().FullName;
            if (name is null) return null;
            return name.Length <= MaxArgumentChars ? name : name[..SafeCut(name, MaxArgumentChars)];
        }
        catch (Exception) { return null; }
    }
}
