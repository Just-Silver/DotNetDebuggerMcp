using System.Reflection;

namespace SharpSight.Agent.Core;

/// <summary>
/// 应用异常的统一读取边界：类型始终保留，消息只在 Message getter 确认为框架
/// <see cref="Exception"/> 实现时读取。应用覆写的 Message getter 属于业务代码，
/// 读取它等于隐式执行应用 getter，可能产生副作用，因此一律只报类型。
/// 读取到的消息有界截断，避免超长文本撑爆协议响应。
/// </summary>
public static class AgentExceptionText
{
    /// <summary>回传消息的最大字符数；超出时截断并追加省略号。</summary>
    public const int MaxMessageChars = 512;

    /// <summary>
    /// 读取异常消息；getter 被覆写、读取失败或消息为空时返回 null。
    /// 反射只用于确认属性声明位置，不会触发 getter。
    /// </summary>
    public static string? TryReadMessage(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!UsesFrameworkMessage(exception.GetType())) return null;
        string? message;
        try { message = exception.Message; }
        catch (Exception) { return null; }
        if (string.IsNullOrWhiteSpace(message)) return null;
        return message.Length <= MaxMessageChars ? message : message[..MaxMessageChars] + "…";
    }

    /// <summary>统一文本：<c>类型</c>，可读取时追加 <c>: 有界消息</c>。</summary>
    public static string Format(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var type = exception.GetType().Name;
        return TryReadMessage(exception) is { } message ? $"{type}: {message}" : type;
    }

    private static bool UsesFrameworkMessage(Type type)
    {
        try
        {
            // GetProperty 返回最派生实现；只有声明在 Exception 上才是框架 getter。
            var getter = type.GetProperty(nameof(Exception.Message),
                BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
            return getter?.DeclaringType == typeof(Exception);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
