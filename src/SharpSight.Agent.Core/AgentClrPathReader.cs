using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace SharpSight.Agent.Core;

public static class AgentClrPathReader
{
    private static readonly Regex Token = new(
        """\G(?:(?<dot>\.)?(?<member>[\p{L}_][\p{L}\p{Nd}_]*)|\[\s*(?:(?<integer>-?[0-9]+)|"(?<key>[^"\\\r\n]*)")\s*\])""",
        RegexOptions.CultureInvariant);

    public static AgentClrPathEvidence Read(object? root, string path)
        => ReadWithLeaf(root, path).Evidence;

    /// <summary>与 Read 相同的语法与保护；额外返回成功读取时的叶子对象与其段标签（供身份登记），失败时两者为 null。</summary>
    public static AgentClrPathOutcome ReadWithLeaf(object? root, string path)
    {
        if (!TryParse(path, out var segments, out var offset))
            return Outcome(new("UnsupportedPath", null, null, AgentDiagnosticValues.Unknown,
                $"无法继续解析，字符位置 {offset + 1}。支持公共实例属性、整数索引和双引号字符串键。"));

        var current = root;
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (current is null) return Outcome(Failure("NullOwner", i, segment));
            try
            {
                var read = segment.IsIndexer ? ReadIndex(current, segment.Operand) : ReadMember(current, (string)segment.Operand);
                if (read.Failure is not null) return Outcome(Failure(read.Failure, i, segment));
                current = read.Value;
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                var cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
                var reason = segment.IsIndexer ? cause switch
                {
                    ArgumentOutOfRangeException or IndexOutOfRangeException => "IndexOutOfRange",
                    KeyNotFoundException => "KeyNotFound",
                    _ => "GetterFailed",
                } : "GetterFailed";
                return Outcome(Failure(reason, i, segment, cause.GetType().Name));
            }
        }

        var leaf = segments[^1];
        return new AgentClrPathOutcome(
            new("Read", null, null, AgentDiagnosticValues.Capture(leaf.Display, current)),
            current, leaf.Display);
    }

    private static AgentClrPathOutcome Outcome(AgentClrPathEvidence evidence)
        => new(evidence, null, null);

    private static bool TryParse(string path, out List<Segment> segments, out int offset)
    {
        segments = [];
        offset = 0;
        if (string.IsNullOrEmpty(path) || path.Length > AgentProtocol.MaxDiagnosticPathChars) return false;
        while (offset < path.Length && segments.Count < 16)
        {
            var token = Token.Match(path, offset);
            if (!token.Success) return false;
            if (token.Groups["member"] is { Success: true } member)
            {
                if (token.Groups["dot"].Success != (offset != 0)) return false;
                segments.Add(new(false, member.Value));
            }
            else if (token.Groups["integer"] is { Success: true } integer)
            {
                if (!int.TryParse(integer.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                    return false;
                segments.Add(new(true, value));
            }
            else segments.Add(new(true, token.Groups["key"].Value));
            offset += token.Length;
        }
        return offset == path.Length;
    }

    private static (object? Value, string? Failure) ReadMember(object owner, string name)
    {
        var property = owner.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        return property is { GetMethod.IsPublic: true } && property.GetIndexParameters().Length == 0
            ? (property.GetValue(owner), null)
            : (null, "MemberNotFound");
    }

    private static (object? Value, string? Failure) ReadIndex(object owner, object key)
    {
        if (owner is Array array && key is int arrayIndex)
        {
            if (array.Rank != 1) return (null, "UnsupportedIndexer");
            return arrayIndex < array.GetLowerBound(0) || arrayIndex > array.GetUpperBound(0)
                ? (null, "IndexOutOfRange") : (array.GetValue(arrayIndex), null);
        }
        if (owner is IList list && key is int index)
            return index < 0 || index >= list.Count ? (null, "IndexOutOfRange") : (list[index], null);
        if (owner is IDictionary dictionary)
            return dictionary.Contains(key) ? (dictionary[key], null) : (null, "KeyNotFound");

        var candidates = owner.GetType().GetDefaultMembers().OfType<PropertyInfo>()
            .Where(p => p.GetMethod is { IsPublic: true, IsStatic: false }
                && p.GetIndexParameters() is [{ ParameterType: var type }] && type == key.GetType()).Take(2).ToArray();
        return candidates is [var property] ? (property.GetValue(owner, [key]), null) : (null, "UnsupportedIndexer");
    }

    private static AgentClrPathEvidence Failure(string state, int index, Segment segment, string? detail = null)
        => new(state, index + 1, AgentDiagnosticValues.Describe(null, segment.Display), AgentDiagnosticValues.Unknown, detail);

    private readonly record struct Segment(bool IsIndexer, object Operand)
    {
        public string Display => IsIndexer ? "[index]" : (string)Operand;
    }
}

/// <summary>路径读取结果：证据；成功时附叶子对象与其段标签（供身份登记），失败时两者为 null。</summary>
public sealed record AgentClrPathOutcome(AgentClrPathEvidence Evidence, object? Leaf, string? LeafLabel);
