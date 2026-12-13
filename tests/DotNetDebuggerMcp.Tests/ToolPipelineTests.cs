using DotNetDebuggerMcp.Caching;
using DotNetDebuggerMcp.Formatting;
using DotNetDebugger.Decompiler.Metadata;
using DotNetDebuggerMcp.Pipeline;
using DotNetDebuggerMcp.Services;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 共享执行管道用例：缓存命中/并发单飞/lines 分页/合并/超时语义。多数用例经 <see cref="AppServices.ConfigureForTest"/>
/// 注入小缓存走真实进程内反编译（tests/TestData 下测试程序集）；依赖可观测回源次数或制造失败的用例（并发单飞、合并失败、超时） 直接以本地 ToolPipeline +
/// 反编译探针验证，不依赖真实反编译。与 CheckToolTests 同属 AppServices collection，串行执行避免静态状态竞态。
/// </summary>
[Collection("AppServices")]
public class ToolPipelineTests
{
    private const string TypeMembers = TestDataPaths.SamplesNamespace + ".Members";
    private const string TypeProps = TestDataPaths.SamplesNamespace + ".Props";
    private const string TypeBigClass = TestDataPaths.SamplesNamespace + ".BigClass";
    private const string TypeNoSuch = "No.Such.Type";

    private static readonly string SamplesDll = TestDataPaths.TestSamplesDll;

    [Fact]
    public async Task 首次调用_回源并返回格式化结果()
    {
        Init();
        try
        {
            var result = await ExecuteTypeAsync(TypeMembers);

            Assert.StartsWith("程序集: ", result.Text); // 头部信息块在前
            Assert.Contains($"目标:   类型 {TypeMembers}", result.Text);
            Assert.Contains("class Members", result.Text); // 进程内真实反编译产物
            Assert.Contains("1\t", result.Text); // 源码带行号
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 二次调用_命中缓存不再回源()
    {
        Init();
        try
        {
            var key = KeyForType(TypeBigClass);
            Assert.Null(AppServices.Cache.Get(key)); // 首调前无缓存

            var first = await ExecuteTypeAsync(TypeBigClass);
            Assert.NotNull(AppServices.Cache.Get(key)); // 首调已写缓存
            Assert.True(AppServices.Cache.Get(key)!.Count > 200); // 缓存内是全量行，供后续 lines 切片复用
            Assert.DoesNotContain("缓存:", first.Text); // 首调回源不标注缓存

            var second = await ExecuteTypeAsync(TypeBigClass);
            Assert.StartsWith("程序集: ", second.Text); // 缓存命中同样带头部上下文
            Assert.Contains("缓存:   命中（重复查询成本低）", second.Text); // 缓存命中标注缓存
            Assert.Equal(FirstBody(first.Text), FirstBody(second.Text)); // 正文一致（仅头部缓存标注行不同）
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 超时结果_不入缓存且后续可重试()
    {
        // 反编译探针经门闩阻塞模拟慢反编译：零超时必超时且后台不残留真实反编译（只等待门闩，随后放行即结束）
        var gate = new ManualResetEventSlim(initialState: true);
        var cache = new DecompileCache();
        var probe = new Func<ToolCommand, CancellationToken, string>((_, _) =>
        {
            gate.Wait();
            return "public class TimedOut { }";
        });
        var pipeline = new ToolPipeline(cache, probe);
        var command = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "TimedOut"));
        var key = cache.BuildKey(command.Assembly, command.Signature);

        gate.Reset(); // 阻塞探针：首调（零超时）必超时
        try
        {
            var miss = await pipeline.ExecuteAsync(command, "", TimeSpan.Zero, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains("反编译失败", miss.Text); // 零超时 → 超时提示转错误
            Assert.Null(cache.Get(key)); // 超时不写缓存
        }
        finally
        {
            gate.Set(); // 放行后台探针，避免残留阻塞线程
        }

        var hit = await pipeline.ExecuteAsync(command, "", TimeSpan.FromSeconds(60), cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain("反编译失败", hit.Text); // 重试成功
        Assert.NotNull(cache.Get(key));

        var cached = await pipeline.ExecuteAsync(command, "", TimeSpan.Zero, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(hit.Text, cached.Text); // 命中缓存，不再受零超时影响
    }

    [Fact]
    public async Task 不同类型_各自独立回源()
    {
        Init();
        try
        {
            await ExecuteTypeAsync(TypeMembers);
            await ExecuteTypeAsync(TypeProps);

            Assert.NotNull(AppServices.Cache.Get(KeyForType(TypeMembers)));
            Assert.NotNull(AppServices.Cache.Get(KeyForType(TypeProps)));
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 默认返回超预算_超出提示截断()
    {
        Init();
        try
        {
            var result = await ExecuteTypeAsync(TypeBigClass);

            Assert.Contains("已截断", result.Text);
            Assert.Contains("可用 lines", result.Text);
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 指定lines_按行号切片()
    {
        Init();
        try
        {
            var result = await ExecuteTypeAsync(TypeBigClass, lines: "400-500");

            Assert.Contains("\n400\t", result.Text); // 切片从请求起始行号标注（头部信息块后）
            Assert.Contains($"目标:   类型 {TypeBigClass}", result.Text); // 头部信息块仍前置
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 未找到类型_返回提示不抛异常()
    {
        Init();
        try
        {
            var result = await ExecuteTypeAsync(TypeNoSuch);

            Assert.Contains($"未找到类型 {TypeNoSuch}", result.Text);
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 未找到类型_错误提示不入缓存且后续可重试()
    {
        Init();
        try
        {
            var key = KeyForType(TypeNoSuch);
            Assert.Null(AppServices.Cache.Get(key));

            var first = await ExecuteTypeAsync(TypeNoSuch);
            Assert.Contains($"未找到类型 {TypeNoSuch}", first.Text); // 错误提示（非反编译结果，走错误转提示路径）
            Assert.Null(AppServices.Cache.Get(key)); // 错误提示不入缓存

            var second = await ExecuteTypeAsync(TypeNoSuch);
            Assert.Equal(first.Text, second.Text); // 同 key 再次回源结果一致（非从缓存读出）
            Assert.Null(AppServices.Cache.Get(key)); // 仍未入缓存，后续可重试
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 空程序集路径_返回提示不抛异常()
    {
        Init();
        try
        {
            // 绕过工具层校验直接调 pipeline，空路径触发 BuildKey 的 Path.GetFullPath 抛异常
            var command = new ToolCommand("", new DecompileRequest(DecompileKind.Type, "X"));
            var result = await AppServices.Pipeline.ExecuteAsync(command, "", cancellationToken: TestContext.Current.CancellationToken);

            Assert.Contains("反编译失败", result.Text);
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 并发同key_仅回源一次且结果一致()
    {
        // 计数探针：并发单飞回归护栏——同 key 并发者只允许触发一次回源，否则 CallCount 断言失败
        int callCount = 0;
        var cache = new DecompileCache();
        var probe = new Func<ToolCommand, CancellationToken, string>((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            return "public class Concurrent { public void M() { } }";
        });
        var pipeline = new ToolPipeline(cache, probe);
        var command = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "Concurrent"));

        var tasks = Enumerable.Range(0, 8).Select(_ => pipeline.ExecuteAsync(command, "")).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(results[0].Text, r.Text)); // 并发者结果一致
        Assert.Equal(1, callCount); // 并发单飞：同 key 仅回源一次（8 并发者各回源一次会让本断言失败）
        Assert.NotNull(cache.Get(cache.BuildKey(command.Assembly, command.Signature))); // 回源结果已写缓存
    }

    [Fact]
    public async Task ExecuteMergedAsync_多条成员命令_分隔行计入行号且结果一致()
    {
        Init();
        try
        {
            var (found, matches, _) = MemberResolver.FindMembers(SamplesDll, TypeBigClass, "BigHelper");
            Assert.True(found);
            var commands = matches
                .Select(m => new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Member, m.Token))
                {
                    MemberName = m.Name,
                    MemberToken = m.Token,
                })
                .ToArray();
            Assert.NotEmpty(commands);

            var result = await AppServices.Pipeline.ExecuteMergedAsync(commands, "", cancellationToken: TestContext.Current.CancellationToken);

            Assert.StartsWith("1\t#MEMBER {\"name\":\"BigHelper\"", result.Text); // JSON 分隔行计入行号且为首行
            Assert.Contains("#MEMBER {\"name\":\"BigHelper2\"", result.Text);
            Assert.Contains("BigHelper", result.Text);
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task ExecuteMergedAsync_任一命令失败_整体返回错误且不输出部分结果()
    {
        // 探针按目标名区分成功/失败命令：验证合并执行任一命令失败即整体返回错误、丢弃已成功的部分结果
        var cache = new DecompileCache();
        var probe = new Func<ToolCommand, CancellationToken, string>((cmd, _) =>
            cmd.Request.Target == "Bad" ? "未找到类型 Bad" : $"public class {cmd.Request.Target} {{ }}");
        var pipeline = new ToolPipeline(cache, probe);
        var ok = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "Ok")) { DisplayName = "Ok" };
        var bad = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "Bad")) { DisplayName = "Bad" };

        var result = await pipeline.ExecuteMergedAsync(new[] { ok, bad }, "", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("反编译失败", result.Text); // 任一命令失败即整体返回错误提示
        Assert.Contains("未找到类型 Bad", result.Text);
        Assert.DoesNotContain("=== Ok ===", result.Text); // 已成功的部分不输出（合并列表整体丢弃）
        Assert.DoesNotContain("public class Ok", result.Text);
        Assert.Null(cache.Get(cache.BuildKey(bad.Assembly, bad.Signature))); // 失败命令的错误提示不入缓存，可重试
    }

    [Fact]
    public async Task ExecuteMergedAsync_再次调用_各命令均命中缓存()
    {
        Init();
        try
        {
            var (_, matches, _) = MemberResolver.FindMembers(SamplesDll, TypeBigClass, "BigHelper");
            var commands = matches
                .Select(m => new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Member, m.Token)))
                .ToArray();

            var context = new FormatContext(SamplesDll, "成员");
            var first = await AppServices.Pipeline.ExecuteMergedAsync(commands, "", cancellationToken: TestContext.Current.CancellationToken, context: context);
            Assert.DoesNotContain("缓存:", first.Text); // 首调各命令均回源，不标注缓存

            var second = await AppServices.Pipeline.ExecuteMergedAsync(commands, "", cancellationToken: TestContext.Current.CancellationToken, context: context);
            Assert.Contains("缓存:   命中（重复查询成本低）", second.Text); // 各命令均命中缓存 → 标注缓存
            Assert.Equal(FirstBody(first.Text), FirstBody(second.Text)); // 正文一致（仅头部缓存标注行不同）
            foreach (var cmd in commands)
            {
                Assert.NotNull(AppServices.Cache.Get(AppServices.Cache.BuildKey(SamplesDll, cmd.Signature)));
            }
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task 同一成员不同子串查询_共享缓存()
    {
        Init();
        try
        {
            var (_, viaFull, _) = MemberResolver.FindMembers(SamplesDll, TypeBigClass, "BigHelper");
            var (_, viaPart, _) = MemberResolver.FindMembers(SamplesDll, TypeBigClass, "BigHe");
            var full = viaFull.First(m => m.Name == "BigHelper");
            var part = viaPart.First(m => m.Name == "BigHelper");
            Assert.Equal(full.Token, part.Token); // 同一成员 token 相同

            var cmdFull = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Member, full.Token));
            var cmdPart = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Member, part.Token));
            Assert.Equal(cmdFull.Signature, cmdPart.Signature); // 签名相同 → 共享缓存 key（原语义保留）

            var r1 = await AppServices.Pipeline.ExecuteAsync(cmdFull, "", cancellationToken: TestContext.Current.CancellationToken);
            var r2 = await AppServices.Pipeline.ExecuteAsync(cmdPart, "", cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(r1.Text, r2.Text);
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public async Task WholeModule_反编译整个程序集()
    {
        Init();
        try
        {
            var command = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.WholeModule, ""));
            var context = new FormatContext(SamplesDll, "整个程序集");
            var result = await AppServices.Pipeline.ExecuteAsync(command, "", cancellationToken: TestContext.Current.CancellationToken, context: context);

            Assert.Contains("using System", result.Text); // 整模块反编译产物（using 头）
            Assert.Contains("已截断", result.Text); // 652 个类型远超默认输出预算
            Assert.DoesNotContain("反编译失败", result.Text);
        }
        finally
        {
            AppServices.ResetForTest();
        }
    }

    [Fact]
    public void ToolCommand_签名由Kind与Target派生()
    {
        var type = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "A"));
        var member = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Member, "0x06000005"));
        var il = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Il, "0x06000005"));
        var whole = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.WholeModule, ""));

        Assert.Equal("type\u001FA", type.Signature);
        Assert.Equal("member\u001F0x06000005", member.Signature);
        Assert.Equal("il\u001F0x06000005", il.Signature);
        Assert.Equal("whole-module", whole.Signature);
        Assert.Equal(SamplesDll, type.Assembly);
        Assert.Equal(DecompileKind.Member, member.Request.Kind);
        Assert.Equal(DecompileKind.Il, il.Request.Kind);
    }

    [Fact]
    public async Task 首调者取消_不影响并发等待者回源结果()
    {
        // 共享回源的所有权必须独立于单个调用者：首调者取消只放弃它自己的等待，不得把并发等待者一起打成失败
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ManualResetEventSlim();
        var cache = new DecompileCache();
        var probe = new Func<ToolCommand, CancellationToken, string>((_, _) =>
        {
            probeStarted.TrySetResult();
            gate.Wait();
            return "public class Shared { }";
        });
        var pipeline = new ToolPipeline(cache, probe);
        var command = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "Shared"));

        using var starterCts = new CancellationTokenSource();
        var starter = pipeline.ExecuteAsync(command, "", TimeSpan.FromSeconds(30), starterCts.Token);
        await probeStarted.Task; // 首调者已启动共享回源
        var waiter = pipeline.ExecuteAsync(command, "", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        starterCts.Cancel(); // 首调者取消（MCP 客户端取消调用）
        var starterResult = await starter;
        Assert.Contains("反编译失败", starterResult.Text); // 首调者自己得到超时/取消提示

        gate.Set(); // 放行共享回源
        var waiterResult = await waiter;
        Assert.DoesNotContain("反编译失败", waiterResult.Text); // 等待者不受首调者取消影响
        Assert.NotNull(cache.Get(cache.BuildKey(command.Assembly, command.Signature)));
    }

    [Fact]
    public async Task 等待者超时_以自身timeout返回提示且不影响首调者回源()
    {
        // 等待者用自己的 timeout 约束自己的等待：不会被首调者的长 timeout 拖住，也不拖垮共享回源
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ManualResetEventSlim();
        var cache = new DecompileCache();
        var probe = new Func<ToolCommand, CancellationToken, string>((_, _) =>
        {
            probeStarted.TrySetResult();
            gate.Wait();
            return "public class Shared { }";
        });
        var pipeline = new ToolPipeline(cache, probe);
        var command = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "Shared"));

        var starter = pipeline.ExecuteAsync(command, "", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await probeStarted.Task;
        var waiter = pipeline.ExecuteAsync(command, "", TimeSpan.Zero, TestContext.Current.CancellationToken);

        gate.Set(); // 放行共享回源（等待者的零超时不应依赖回源何时结束）
        var waiterResult = await waiter;
        Assert.Contains("反编译失败", waiterResult.Text);
        Assert.Contains("超时", waiterResult.Text);

        var starterResult = await starter;
        Assert.DoesNotContain("反编译失败", starterResult.Text); // 首调者仍拿到回源结果
        Assert.NotNull(cache.Get(cache.BuildKey(command.Assembly, command.Signature)));
    }

    [Fact]
    public async Task 首调短超时_不阻断后入等待者的共享回源()
    {
        // 共享回源预算独立于任一等待者：首调短超时只放弃它自己的等待，后入且预算充足的等待者仍拿到结果
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ManualResetEventSlim();
        var cache = new DecompileCache();
        var probe = new Func<ToolCommand, CancellationToken, string>((_, _) =>
        {
            probeStarted.TrySetResult();
            gate.Wait();
            return "public class Shared { }";
        });
        var pipeline = new ToolPipeline(cache, probe);
        var command = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "Shared"));

        var starter = pipeline.ExecuteAsync(command, "", TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        await probeStarted.Task; // 共享回源已启动（预算 1 秒）
        var waiter = pipeline.ExecuteAsync(command, "", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var starterResult = await starter;
        Assert.Contains("反编译失败", starterResult.Text); // 首调自己的 1 秒预算用尽

        gate.Set(); // 放行共享回源
        var waiterResult = await waiter;
        Assert.DoesNotContain("反编译失败", waiterResult.Text); // 后入等待者不被首调短超时打垮
        Assert.NotNull(cache.Get(cache.BuildKey(command.Assembly, command.Signature)));
    }

    [Fact]
    public async Task 共享回源仍在执行_后到同key请求复用同一次回源()
    {
        // 探针内的同步等待必须有界：断言提前失败时，回源线程仍会自行退出，不留下永久阻塞线程
        var probeBound = TimeSpan.FromSeconds(30);
        var awaitBound = TimeSpan.FromSeconds(10);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callCount = 0;
        using var cache = new DecompileCache();
        var probe = new Func<ToolCommand, CancellationToken, string>((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            probeStarted.TrySetResult();
            releaseProbe.Task.Wait(probeBound);
            return "public class Shared { }";
        });
        var pipeline = new ToolPipeline(cache, probe);
        var command = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, "Shared"));

        try
        {
            var starter = pipeline.ExecuteAsync(command, "", TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
            await probeStarted.Task.WaitAsync(awaitBound, TestContext.Current.CancellationToken);
            var starterResult = await starter.WaitAsync(awaitBound, TestContext.Current.CancellationToken);
            Assert.Contains("反编译失败", starterResult.Text);

            var later = pipeline.ExecuteAsync(command, "", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            releaseProbe.TrySetResult();
            var laterResult = await later.WaitAsync(awaitBound, TestContext.Current.CancellationToken);

            Assert.DoesNotContain("反编译失败", laterResult.Text);
            Assert.Equal(1, callCount); // 条目提前移除时这里会变成 2
            Assert.NotNull(cache.Get(cache.BuildKey(command.Assembly, command.Signature)));
        }
        finally
        {
            releaseProbe.TrySetResult(); // 幂等：任何失败路径都放行探针
        }
    }

    /// <summary>
    /// 以 1MB 小缓存重建 AppServices（Cache/Pipeline 同源），测试结束恢复默认。
    /// </summary>
    private static void Init()
    {
        AppServices.ConfigureForTest(new DecompileCache(1 * 1024 * 1024));
    }

    /// <summary>
    /// 类型反编译请求对应的缓存 key（用于断言缓存是否写入/命中）。
    /// </summary>
    private static CacheKey KeyForType(string typeName)
        => AppServices.Cache.BuildKey(SamplesDll, new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, typeName)).Signature);

    /// <summary>
    /// 经共享管道反编译指定类型（默认前约 8 KB），带头部信息块上下文（与工具层行为一致）。
    /// </summary>
    private static async Task<ToolPipelineResult> ExecuteTypeAsync(string typeName, string lines = "")
    {
        var command = new ToolCommand(SamplesDll, new DecompileRequest(DecompileKind.Type, typeName));
        var context = new FormatContext(SamplesDll, $"类型 {typeName}");
        return await AppServices.Pipeline.ExecuteAsync(command, lines, context: context);
    }

    /// <summary>
    /// 取格式化结果中头部信息块之后的正文字段（按 --- 分隔线切分），供比较不同头部标注（如缓存命中行）时的正文一致性。
    /// </summary>
    private static string FirstBody(string text)
    {
        var sep = text.IndexOf("\n---\n", StringComparison.Ordinal);
        return sep < 0 ? text : text[(sep + 5)..];
    }
}