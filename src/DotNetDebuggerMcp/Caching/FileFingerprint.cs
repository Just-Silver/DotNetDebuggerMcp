namespace DotNetDebuggerMcp.Caching;

/// <summary>
/// 文件版本证据指纹（最后修改时间 + 大小）：同路径文件重建后指纹变化，缓存键随之失配、回源取新版本。
/// 只读文件元数据、不打开 PE 解码程序集，避免为缓存键付出额外读取成本。
/// </summary>
internal static class FileFingerprint
{
    /// <summary>
    /// 计算文件指纹；文件不存在/不可读时返回空串（调用方退化为仅凭路径区分版本）。
    /// </summary>
    /// <param name="absPath">文件绝对路径。</param>
    /// <returns>指纹字符串。</returns>
    public static string Of(string absPath)
    {
        try
        {
            var fi = new FileInfo(absPath);
            if (!fi.Exists) return "";
            return $"{fi.LastWriteTimeUtc.Ticks}:{fi.Length}";
        }
        catch
        {
            return "";
        }
    }
}
