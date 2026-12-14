using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace DotNetDebuggerMcp.Caching;

/// <summary>
/// 只查同一文件句柄的元数据，避免逐次哈希整个程序集。
/// </summary>
internal static class FileFingerprint
{
    /// <summary>
    /// 计算文件指纹；文件不存在或不可读时返回空串，跳过写回。
    /// </summary>
    /// <param name="absPath">文件绝对路径。</param>
    /// <returns>指纹字符串。</returns>
    public static string Of(string absPath)
    {
        try
        {
            using var file = File.OpenHandle(absPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandleEx(file, FileBasicInfo, out var info, (uint)Marshal.SizeOf<BasicInfo>()))
                return "";
            // 复制产物可保留最后写入时间，NTFS 的变更时间仍会随替换更新。
            return $"{info.LastWriteTime}:{info.ChangeTime}:{info.CreationTime}:{RandomAccess.GetLength(file)}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    private const int FileBasicInfo = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out BasicInfo info, uint size);
}
