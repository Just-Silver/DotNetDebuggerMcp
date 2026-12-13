using DotNetDebuggerMcp.Services;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 停点上下文文档缓存用例：同文件命中复用、同路径文件重建后旧文档失配回源、失败文档不入缓存。
/// 缓存键必须带文件版本证据（指纹），否则重建后的同路径模块会命中陈旧文档（断点行坐标错位）。
/// </summary>
public class DebugDocumentCacheTests
{
    private const string MembersType = TestDataPaths.SamplesNamespace + ".Members";

    [Fact]
    public void 文件未变_二次获取命中同一文档实例()
    {
        var cache = new DebugDocumentCache();

        var first = cache.GetOrLoad(TestDataPaths.TestSamplesDll, MembersType);
        var second = cache.GetOrLoad(TestDataPaths.TestSamplesDll, MembersType);

        Assert.True(first.IsSuccess);
        Assert.Same(first, second); // 命中缓存，不重复反编译
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void 文件版本变化_重新回源不复用旧文档()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "DotNetDebuggerMcp.DocCache." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var modulePath = Path.Combine(tempDir, Path.GetFileName(TestDataPaths.TestSamplesDll));
        File.Copy(TestDataPaths.TestSamplesDll, modulePath);
        try
        {
            var cache = new DebugDocumentCache();
            var before = cache.GetOrLoad(modulePath, MembersType);
            Assert.True(before.IsSuccess);

            // 同路径文件重建：路径不变、版本证据变化，旧文档必须失配
            File.SetLastWriteTimeUtc(modulePath, DateTime.UtcNow.AddMinutes(1));
            var after = cache.GetOrLoad(modulePath, MembersType);

            Assert.True(after.IsSuccess);
            Assert.NotSame(before, after);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void 反编译失败_不入缓存()
    {
        var cache = new DebugDocumentCache();

        var doc = cache.GetOrLoad(TestDataPaths.TestSamplesDll, "No.Such.Type");

        Assert.NotNull(doc.Error);
        Assert.Equal(0, cache.Count); // 失败文档不占缓存，后续仍回源重试
    }
}
