namespace DotNetDebuggerMcp.Pagination;

internal static class CursorPage
{
    public static (T[] Items, long? NextAfterId) Read<T>(IEnumerable<T> ordered, int limit, Func<T, long> id)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var items = ordered.Take(limit + 1).ToArray();
        if (items.Length <= limit) return (items, null);
        var next = id(items[limit - 1]);
        Array.Resize(ref items, limit);
        return (items, next);
    }
}
