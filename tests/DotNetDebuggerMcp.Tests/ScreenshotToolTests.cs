using System.Diagnostics;
using System.Text.RegularExpressions;
using DotNetDebuggerMcp.Tools.Debugger;
using DotNetDebuggerMcp.Tools.Screenshot;
using ModelContextProtocol.Protocol;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// screenshot 工具只保留运行时 Agent 路径后的契约测试：
/// auto 只推断 window/element，缺目标或 Agent 明确失败，不提供屏幕/桌面截图；
/// 每个失败都有结果行；窗口标题必须对实际渲染窗口负责且多个同名窗口拒绝；
/// frameId 只使用同一份快照，名称查找不走旧快照；显式落盘失败不得退回内联图片。
/// [Collection("AppServices")]：与其它宿主工具测试串行，避免静态 seam 与子进程截图互相干扰。
/// </summary>
[Collection("AppServices")]
public sealed class ScreenshotToolTests
{
    [Fact]
    public async Task ElementIndexWithoutFrameIsRejectedBeforeTargetDiscovery()
    {
        var result = await ScreenshotTool.Screenshot(mode: "element", processId: int.MaxValue,
            element: "0", timeoutSeconds: 0, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("必须同时传", result.Text());
        Assert.Contains("结果: Rejected", result.Text());
        Assert.Null(ImageOf(result));
    }

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static string WpfSampleExe => Path.Combine(
        Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!, "WpfBindingSample", "WpfBindingSample.exe");

    private static ImageContentBlock? ImageOf(CallToolResult result)
        => result.Content.OfType<ImageContentBlock>().FirstOrDefault();

    private static string TempPng()
        => Path.Combine(Path.GetTempPath(), $"screenshot-agent-final-{Guid.NewGuid():N}.png");

    // ===== 参数面与失败结果行（不接触桌面）=====

    [Fact]
    public async Task AutoMode_WithoutTarget_FailsInsteadOfScreenCapture()
    {
        var result = await ScreenshotTool.Screenshot(cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError != true, result.Text());
        Assert.Contains("未指定截图目标", result.Text());
        Assert.Contains("不提供屏幕/桌面截图路径", result.Text());
        Assert.Contains("结果: NotExecuted", result.Text());
        Assert.Null(ImageOf(result));
    }

    [Fact]
    public async Task ExplicitScreenMode_IsRejected()
    {
        var result = await ScreenshotTool.Screenshot(mode: "screen", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError != true, result.Text());
        Assert.Contains("mode 无效", result.Text());
        Assert.Contains("auto/window/element", result.Text());
        Assert.Contains("结果: Rejected", result.Text());
        Assert.Null(ImageOf(result));
    }

    [Fact]
    public async Task WindowMode_WithElement_IsRejected()
    {
        var result = await ScreenshotTool.Screenshot(
            mode: "window", element: "colorProbe", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError != true, result.Text());
        Assert.Contains("mode=window", result.Text());
        Assert.Contains("element", result.Text());
        Assert.Contains("结果: Rejected", result.Text());
        Assert.Null(ImageOf(result));
    }

    [Fact]
    public async Task ElementMode_WithoutElement_IsRejected()
    {
        var result = await ScreenshotTool.Screenshot(
            mode: "element", processId: 1234, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError != true, result.Text());
        Assert.Contains("需提供 element", result.Text());
        Assert.Contains("结果: Rejected", result.Text());
        Assert.Null(ImageOf(result));
    }

    [Fact]
    public async Task MissingAgent_FailsWithoutDesktopFallback()
    {
        const int deadPid = 4185100;
        var result = await ScreenshotTool.Screenshot(
            processId: deadPid, timeoutSeconds: 0, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError != true, result.Text());
        Assert.Contains("未发现可用 Agent，无法确认是否已注入", result.Text());
        Assert.Contains("仅支持已注入", result.Text());
        Assert.Contains("不提供屏幕/桌面截图路径", result.Text());
        Assert.Contains("结果: NotExecuted", result.Text());
        Assert.Null(ImageOf(result));
    }

    [Fact]
    public async Task ExplicitMissingInstance_ReportsUnknownInjectionAndNotExecuted()
    {
        var result = await ScreenshotTool.Screenshot(
            instance: $"missing-{Guid.NewGuid():N}",
            timeoutSeconds: 0,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError != true, result.Text());
        Assert.Contains("未发现可用 Agent，无法确认是否已注入", result.Text());
        Assert.Contains("本次未向 Agent 发送任何请求", result.Text());
        Assert.Contains("结果: NotExecuted", result.Text());
        Assert.Null(ImageOf(result));
    }

    [Fact]
    public void ResolveMode_OnlyInfersWindowOrElement()
    {
        Assert.Equal("element", ScreenshotTool.ResolveMode("auto", "colorProbe", 0, "", ""));
        Assert.Equal("window", ScreenshotTool.ResolveMode("auto", "", 42, "", ""));
        Assert.Equal("window", ScreenshotTool.ResolveMode("auto", "", 0, "标题", ""));
        Assert.Equal("window", ScreenshotTool.ResolveMode("auto", "", 0, "", "instance-id"));
        Assert.Equal("", ScreenshotTool.ResolveMode("auto", "", 0, "", ""));

        // 显式 mode 原样返回，由工具入口统一校验。
        Assert.Equal("screen", ScreenshotTool.ResolveMode("screen", "", 0, "", ""));
        Assert.Equal("element", ScreenshotTool.ResolveMode("element", "", 42, "", ""));
    }

    [Theory]
    [InlineData("WPF 失焦提交探针", "失焦", true)]
    [InlineData("WPF 失焦提交探针", "探针", true)]
    [InlineData("WPF 失焦提交探针", "别的窗口", false)]
    [InlineData("", "任意", false)]
    public void TitleMatches_RequiresActualWindowTitle(string actual, string requested, bool expected)
        => Assert.Equal(expected, ScreenshotTool.TitleMatches(actual, requested));

    // ===== 窗口候选选择 =====

    [Fact]
    public void SelectWindowRoot_DuplicateTitles_AreRejectedNotFirst()
    {
        var roots = new AgentRoot[]
        {
            new(1, "window", "Window", "同名窗口", false),
            new(2, "window", "Window", "同名窗口", true),
        };

        var selected = ScreenshotTool.SelectWindowRoot(roots, "同名窗口", out var error);

        Assert.Null(selected);
        Assert.Contains("有 2 个窗口标题匹配", error);
        Assert.Contains("不会自行取第一个", error);
    }

    [Fact]
    public void SelectWindowRoot_ExactTitleWinsOverSubstring()
    {
        var roots = new AgentRoot[]
        {
            new(1, "window", "Window", "报告 - 主窗口", false),
            new(2, "window", "Window", "报告", false),
        };

        var selected = ScreenshotTool.SelectWindowRoot(roots, "报告", out var error);

        Assert.Equal("", error);
        Assert.Equal(2, selected!.NodeId);
    }

    [Fact]
    public void SelectWindowRoot_NoMatchOrNonWindowRoot_IsRejected()
    {
        var onlyPopup = new AgentRoot[] { new(9, "root", "Popup", null, true) };
        Assert.Null(ScreenshotTool.SelectWindowRoot(onlyPopup, "任意", out var noRoot));
        Assert.Contains("未报告任何窗口根", noRoot);

        var windows = new AgentRoot[] { new(1, "window", "Window", "甲", false) };
        Assert.Null(ScreenshotTool.SelectWindowRoot(windows, "乙", out var noMatch));
        Assert.Contains("不会改截其他窗口", noMatch);
    }

    // ===== 元素定位：真实 TopLevel 与截断判定 =====

    [Fact]
    public void SelectElementFromFind_UsesNodeTopLevelInsteadOfFirstWindowTitle()
    {
        var find = new AgentFindResult(
            10, "甲", 2, false,
            [
                Node(100, topLevelId: 10, "colorProbe"),
                Node(200, topLevelId: 20, "colorProbe"),
            ],
            [
                new AgentRoot(10, "window", "Window", "甲", false),
                new AgentRoot(20, "window", "Window", "乙", false),
            ]);

        var selected = ScreenshotTool.SelectElementFromFind(find, "colorProbe", "乙");
        Assert.Equal(200, selected.Id);

        var noTitle = Assert.Throws<AgentException>(() => ScreenshotTool.SelectElementFromFind(find, "colorProbe", null));
        Assert.Contains("匹配到 2 个", noTitle.Message);
    }

    [Fact]
    public void SelectElementFromFind_Truncated_IsRejected()
    {
        var find = new AgentFindResult(
            1, "窗口", 2, true,
            [Node(1, topLevelId: 1, "x")],
            [new AgentRoot(1, "window", "Window", "窗口", false)]);

        var ex = Assert.Throws<AgentException>(() => ScreenshotTool.SelectElementFromFind(find, "x", null));
        Assert.Contains("被截断", ex.Message);
    }

    // ===== 真实 Agent 截图 =====

    [Fact]
    public async Task WindowTitleMismatch_DoesNotCaptureAnotherWindow()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        using var app = Launch(WpfSampleExe);
        try
        {
            await WaitForAgentAsync(app.Id);
            var result = await ScreenshotTool.Screenshot(
                processId: app.Id,
                windowTitle: "绝不存在的窗口标题-6d2f",
                timeoutSeconds: 0,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.IsError != true, result.Text());
            Assert.Contains("不会改截其他窗口", result.Text());
            Assert.Contains("结果: Rejected", result.Text());
            Assert.Null(ImageOf(result));
        }
        finally { Kill(app); }
    }

    [Fact]
    public async Task FrameId_RejectsWindowTitleNotInSnapshot_AndKeepsFrameOnSuccess()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        using var app = Launch(WpfSampleExe);
        var path = TempPng();
        try
        {
            await WaitForAgentAsync(app.Id);
            var find = await UiTools.UiFind(
                process: app.Id.ToString(),
                limit: 300,
                cancellationToken: TestContext.Current.CancellationToken);
            var frame = FrameOf(find);

            var mismatch = await ScreenshotTool.Screenshot(
                mode: "window",
                processId: app.Id,
                frameId: frame,
                windowTitle: "绝不匹配的窗口标题-final",
                timeoutSeconds: 0,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Contains("frameId 快照的窗口标题", mismatch.Text());
            Assert.Contains("不会改截其他窗口", mismatch.Text());
            Assert.Contains("结果: Rejected", mismatch.Text());
            Assert.Null(ImageOf(mismatch));

            var ok = await ScreenshotTool.Screenshot(
                mode: "window",
                processId: app.Id,
                frameId: frame,
                windowTitle: "WPF 失焦提交探针",
                filePath: path,
                timeoutSeconds: 0,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(ok.IsError != true, ok.Text());
            Assert.Contains($"帧:     {frame}", ok.Text());
            Assert.True(File.Exists(path), ok.Text());
        }
        finally
        {
            Kill(app);
            try { File.Delete(path); } catch { /* 忽略 */ }
        }
    }

    [Fact]
    public async Task ExplicitFilePathWriteFailure_FailsWithoutInlineImage()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        using var app = Launch(WpfSampleExe);
        var directory = Path.Combine(Path.GetTempPath(), $"screenshot-agent-final-dir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await WaitForAgentAsync(app.Id);
            // 把目录当文件写：显式落盘失败必须失败，不能悄悄退回内联图片。
            var result = await ScreenshotTool.Screenshot(
                processId: app.Id,
                filePath: directory,
                timeoutSeconds: 30,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.IsError != true, result.Text());
            Assert.Contains("落盘失败", result.Text());
            Assert.Contains("结果: Failed", result.Text());
            Assert.Null(ImageOf(result));
        }
        finally
        {
            Kill(app);
            try { Directory.Delete(directory, true); } catch { /* 忽略 */ }
        }
    }

    [Fact]
    public async Task AgentWindowByPid_RendersActualWindowToPngFile()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        using var app = Launch(WpfSampleExe);
        var path = TempPng();
        try
        {
            await WaitForAgentAsync(app.Id);
            var result = await ScreenshotTool.Screenshot(
                processId: app.Id,
                filePath: path,
                timeoutSeconds: 30,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.IsError != true, result.Text());
            Assert.Contains("目标:   窗口 ", result.Text());
            Assert.Contains($"pid={app.Id}", result.Text());
            Assert.Contains("运行时 Agent", result.Text());
            Assert.Contains("不保证外部合成完整性", result.Text());
            Assert.Single(result.Content);                          // 落盘模式不附 image 块
            Assert.True(File.Exists(path), result.Text());
            Assert.True(File.ReadAllBytes(path).AsSpan(0, 8).SequenceEqual(PngMagic));
        }
        finally
        {
            Kill(app);
            try { File.Delete(path); } catch { /* 忽略 */ }
        }
    }

    [Fact]
    public async Task AgentElementByName_RendersRealRedPixels()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        using var app = Launch(WpfSampleExe);
        var path = TempPng();
        try
        {
            await WaitForAgentAsync(app.Id);
            var result = await ScreenshotTool.Screenshot(
                mode: "element",
                processId: app.Id,
                element: "colorProbe",
                filePath: path,
                timeoutSeconds: 30,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.IsError != true, result.Text());
            Assert.Contains("目标:   元素 ", result.Text());
            Assert.Contains("运行时 Agent", result.Text());
            Assert.True(File.Exists(path), result.Text());
            AssertPngHasRedCenter(path);
        }
        finally
        {
            Kill(app);
            try { File.Delete(path); } catch { /* 忽略 */ }
        }
    }

    [Fact]
    public async Task ElementName_WithoutFrameId_DoesLiveFindDespiteFilteredSnapshot()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        using var app = Launch(WpfSampleExe);
        var path = TempPng();
        try
        {
            await WaitForAgentAsync(app.Id);
            // 先用过滤条件留下一个不完整的快照；无 frameId 的名称截图不得复用它。
            var filtered = await UiTools.UiFind(
                process: app.Id.ToString(),
                text: "password",
                limit: 50,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.DoesNotContain("colorProbe", filtered);

            var result = await ScreenshotTool.Screenshot(
                mode: "element",
                processId: app.Id,
                element: "colorProbe",
                filePath: path,
                timeoutSeconds: 10,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.IsError != true, result.Text());
            Assert.Contains("目标:   元素 ", result.Text());
            Assert.DoesNotContain("帧:     ", result.Text());        // 实时查找不使用旧快照，不输出帧
            Assert.True(File.Exists(path), result.Text());
            AssertPngHasRedCenter(path);
        }
        finally
        {
            Kill(app);
            try { File.Delete(path); } catch { /* 忽略 */ }
        }
    }

    [Fact]
    public async Task ExplicitInstance_PidMismatch_IsRejected()
    {
        Assert.True(File.Exists(WpfSampleExe), "WpfBindingSample.exe 不存在，请先运行 generate-testdata.ps1");
        using var app = Launch(WpfSampleExe);
        try
        {
            var instanceId = await WaitForAgentAsync(app.Id);
            var result = await ScreenshotTool.Screenshot(
                processId: app.Id + 1,
                instance: instanceId,
                timeoutSeconds: 0,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.IsError != true, result.Text());
            Assert.Contains("不一致", result.Text());
            Assert.Contains("结果: NotExecuted", result.Text());
            Assert.Null(ImageOf(result));
        }
        finally { Kill(app); }
    }

    // ===== 帮助 =====

    private static AgentNode Node(int id, int topLevelId, string name)
        => new(id, "Border", null, name, null, null, null,
            true, true, false, false, null, null, null, null,
            ParentId: null, Depth: 0, RootId: topLevelId, TopLevelId: topLevelId);

    private static int FrameOf(string findText)
    {
        var match = Regex.Match(findText, @"frameId=(\d+)");
        Assert.True(match.Success, $"ui_find 结果缺少 frameId：{findText}");
        return int.Parse(match.Groups[1].Value);
    }

    private static async Task<string> WaitForAgentAsync(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var instance = AgentDiscovery.Enumerate().FirstOrDefault(i => i.Pid == pid);
            if (instance is not null)
            {
                try
                {
                    // 发现文件只说明已注册；再用一次无副作用 find 确认命名管道与窗口已就绪。
                    var find = await AgentClient.InvokeAsync<AgentFindResult>(
                        instance, AgentProtocol.MethodFind,
                        new AgentFindRequest(null, null, null, null, 1, 0, null),
                        timeoutSeconds: 5, TestContext.Current.CancellationToken);
                    if (find.WindowNodeId != 0) return instance.InstanceId;
                }
                catch (AgentException) { /* 管道尚未就绪，继续等 */ }
            }
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"pid={pid} 的运行时 Agent 在 60s 内未就绪。");
        return "";
    }

    private static Process Launch(string exe)
    {
        var process = Process.Start(new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        // 子进程输出必须持续排空，否则会把应用卡在日志写入上。
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static void Kill(Process process)
    {
        // 只结束本次启动的进程树：同名夹具可能被并行测试/使用者同时运行，不能按进程名全量清理。
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* 已退出忽略 */ }
    }

    private static void AssertPngHasRedCenter(string path)
    {
        using var bitmap = new System.Drawing.Bitmap(path);
        var color = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        Assert.True(color.R > 180 && color.G < 120 && color.B < 120,
            $"{Path.GetFileName(path)} 中心像素不是红色：A={color.A} R={color.R} G={color.G} B={color.B}");
    }
}
