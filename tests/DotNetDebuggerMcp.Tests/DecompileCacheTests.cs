using DotNetDebuggerMcp.Caching;
using System.Reflection;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

public class DecompileCacheTests
{
    [Fact]
    public void 超限结果不入缓存且不挤走其他查询的结果()
    {
        using var cache = new DecompileCache(maxBytes: 8);
        var file = typeof(DecompileCacheTests).Assembly.Location;
        var small = cache.BuildKey(file, "small");
        var large = cache.BuildKey(file, "large");
        Assert.True(cache.TryPutCurrent(small, Lines("1234567")));
        Assert.False(cache.TryPutCurrent(large, Lines("12345678")));
        Assert.Null(cache.Get(large));
        Assert.Equal("1234567", Assert.Single(cache.Get(small)!));
        cache.Put(small, Lines("12345678"));
        Assert.Null(cache.Get(small));
        Assert.Equal(0, cache.GetStats().TotalBytes);
    }

    [Fact]
    public async Task 同长度文件替换并保留修改时间后不能命中或回写旧结果()
    {
        using var cache = new DecompileCache();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "a.dll");
            var replacement = path + ".new";
            await File.WriteAllTextAsync(path, "v1", TestContext.Current.CancellationToken);
            var key = cache.BuildKey(path, "sig");
            Assert.True(cache.TryPutCurrent(key, Lines("old")));
            await File.WriteAllTextAsync(replacement, "v2", TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
            File.Move(replacement, path, overwrite: true);
            Assert.Null(cache.Get(cache.BuildKey(path, "sig")));
            Assert.False(cache.TryPutCurrent(key, Lines("stale")));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Put后Get_命中并返回相同行()
    {
        var cache = new DecompileCache();
        var key = new CacheKey(@"C:\a.dll", "fp1", "sig");
        var lines = Lines("a", "b");
        cache.Put(key, lines);
        Assert.Same(lines, cache.Get(key));
    }

    [Fact]
    public void 未Put的key_Get返回null()
    {
        var cache = new DecompileCache();
        Assert.Null(cache.Get(new CacheKey(@"C:\a.dll", "fp1", "sig")));
    }

    [Fact]
    public void 内存超限_驱逐最久未访问条目()
    {
        var cache = new DecompileCache(maxBytes: 12);
        var keyA = new CacheKey(@"C:\a.dll", "fp1", "sigA");
        var keyB = new CacheKey(@"C:\a.dll", "fp1", "sigB");
        var keyC = new CacheKey(@"C:\a.dll", "fp1", "sigC");

        cache.Put(keyA, Lines("aaaaa"));
        cache.Put(keyB, Lines("bbbbb"));
        cache.Get(keyA);
        cache.Put(keyC, Lines("ccccc"));

        Assert.NotNull(cache.Get(keyA));
        Assert.Null(cache.Get(keyB));
        Assert.NotNull(cache.Get(keyC));
    }

    [Fact]
    public void 程序集更新指纹变化_同路径同签名旧条目被清理()
    {
        var cache = new DecompileCache();
        var oldKey = new CacheKey(@"C:\a.dll", "old-fp", "sig");
        var newKey = new CacheKey(@"C:\a.dll", "new-fp", "sig");

        cache.Put(oldKey, Lines("old"));
        cache.Put(newKey, Lines("new"));

        Assert.Null(cache.Get(oldKey));
        Assert.NotNull(cache.Get(newKey));
    }

    [Fact]
    public void 不同路径相同签名_互不清理()
    {
        var cache = new DecompileCache();
        var key1 = new CacheKey(@"C:\a.dll", "fp", "sig");
        var key2 = new CacheKey(@"C:\b.dll", "fp", "sig");

        cache.Put(key1, Lines("a"));
        cache.Put(key2, Lines("b"));

        Assert.NotNull(cache.Get(key1));
        Assert.NotNull(cache.Get(key2));
    }

    [Fact]
    public void BuildKey_路径绝对化并包含指纹与签名()
    {
        var cache = new DecompileCache();
        var key = cache.BuildKey(Assembly.GetExecutingAssembly().Location, "sig");
        var full = Path.GetFullPath(Assembly.GetExecutingAssembly().Location).ToLowerInvariant();
        Assert.Equal(full, key.AssemblyPath);
        Assert.Equal("sig", key.Signature);
        Assert.NotEqual("", key.Fingerprint);
    }

    [Fact]
    public void BuildKey_Windows路径大小写_归一为同一缓存键()
    {
        var cache = new DecompileCache();
        var upper = cache.BuildKey(@"C:\Path\A.dll", "sig");
        var lower = cache.BuildKey(@"c:\path\a.dll", "sig");

        Assert.Equal(upper.AssemblyPath, lower.AssemblyPath);
        Assert.Equal(upper, lower);
    }

    [Fact]
    public void 并发GetPut_不抛异常且结果完整()
    {
        var cache = new DecompileCache();
        var lines = Lines(Enumerable.Range(1, 50).Select(i => $"line{i}").ToArray());
        var key = new CacheKey(@"C:\a.dll", "fp", "sig");

        Parallel.For(0, 200, i => cache.Put(key, lines));
        Parallel.For(0, 200, i =>
        {
            var result = cache.Get(key);
            Assert.NotNull(result);
            Assert.Equal(50, result!.Count);
        });
    }

    [Fact]
    public void 并发Put不同key_不抛异常()
    {
        var cache = new DecompileCache();
        var lines = Lines("x");

        Parallel.For(0, 200, i =>
        {
            var key = new CacheKey(@"C:\a.dll", "fp", $"sig{i}");
            cache.Put(key, lines);
            cache.Get(key);
        });
    }

    [Fact]
    public void GetStats_返回条目数总占用与明细()
    {
        var cache = new DecompileCache(maxBytes: 1024);
        var keyA = new CacheKey(@"C:\a.dll", "fp", "sigA");
        var keyB = new CacheKey(@"C:\b.dll", "fp", "sigB");
        cache.Put(keyA, Lines("aaaaaaaaaa")); // 10 B
        cache.Put(keyB, Lines("bbbb"));       // 4 B

        var stats = cache.GetStats();

        Assert.Equal(2, stats.EntryCount);
        Assert.Equal(16, stats.TotalBytes); // CountBytes = 每行内容长度 + 1：11 + 5
        Assert.Equal(1024, stats.MaxBytes);
        Assert.Equal(2, stats.Entries.Count);
        var a = stats.Entries.Single(e => e.Signature == "sigA");
        Assert.Equal(@"C:\a.dll", a.AssemblyPath);
        Assert.Equal(11, a.Bytes);
        Assert.Equal(1, a.LineCount);
        Assert.Equal(0, a.Hits);
    }

    [Fact]
    public void Get_命中与未命中累计_供命中率计算()
    {
        var cache = new DecompileCache();
        var key = new CacheKey(@"C:\a.dll", "fp", "sig");
        cache.Put(key, Lines("x"));

        Assert.Null(cache.Get(new CacheKey(@"C:\a.dll", "fp", "other"))); // 未命中
        cache.Get(key); // 命中
        cache.Get(key); // 命中

        var stats = cache.GetStats();
        Assert.Equal(2, stats.HitCount);
        Assert.Equal(1, stats.MissCount);
    }

    [Fact]
    public void Get_命中_条目Hits递增()
    {
        var cache = new DecompileCache();
        var key = new CacheKey(@"C:\a.dll", "fp", "sig");
        cache.Put(key, Lines("x"));
        cache.Get(key);
        cache.Get(key);

        var entry = cache.GetStats().Entries.Single();
        Assert.Equal(2, entry.Hits);
    }

    [Fact]
    public void 驱逐后_GetStats反映当前条目与占用()
    {
        var cache = new DecompileCache(maxBytes: 8); // 两条 5B 合计超限，驱逐最久未访问的一条
        var keyA = new CacheKey(@"C:\a.dll", "fp", "sigA");
        var keyB = new CacheKey(@"C:\a.dll", "fp", "sigB");
        cache.Put(keyA, Lines("aaaaa"));
        cache.Put(keyB, Lines("bbbbb"));

        var stats = cache.GetStats();

        Assert.Equal(1, stats.EntryCount); // 超限驱逐后仅剩一条
        Assert.Equal(6, stats.TotalBytes); // "bbbbb" → 5 + 1
    }

    [Fact]
    public void 回源期间文件版本变化_不写入旧版本键()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DotNetDebuggerMcp.Cache." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "a.dll");
        File.WriteAllText(file, "v1");
        try
        {
            var cache = new DecompileCache();
            var staleKey = cache.BuildKey(file, "sig");

            // 回源期间同路径文件被替换：旧版本键不得写回新内容
            File.WriteAllText(file, "version-2");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));

            Assert.False(cache.TryPutCurrent(staleKey, Lines("old")));
            Assert.Null(cache.Get(staleKey));

            var freshKey = cache.BuildKey(file, "sig");
            Assert.NotEqual(staleKey, freshKey);
            Assert.True(cache.TryPutCurrent(freshKey, Lines("new")));
            Assert.NotNull(cache.Get(freshKey));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 指纹不可取_跳过缓存()
    {
        var cache = new DecompileCache();
        var key = cache.BuildKey(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N") + ".dll"), "sig");
        Assert.Equal("", key.Fingerprint); // 文件不存在 → 无法区分版本

        Assert.False(cache.TryPutCurrent(key, Lines("x")));
        Assert.Null(cache.Get(key));
    }

    private static List<string> Lines(params string[] lines) => lines.ToList();
}
